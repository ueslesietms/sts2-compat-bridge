using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Unlocks;

namespace Sts2CompatBridge.Patches;

// 文件职责：联机时每个 peer 的 mod 集合可能不同，如果某一端用 mod 新增的角色/卡牌/遗物/事件/遭遇等参与随机抽取，
// 各端 RNG 消耗或结果就会分叉。这里统一按“所有已连接 peer 的 mod 交集”过滤游戏内容池与集合，
// 把并非人人持有的 mod 内容剔除，从而保证随机序列与游戏流程一致。
// File responsibility: mod sets may differ per peer in multiplayer; if one side's mod-added characters/cards/relics/events/encounters participate in random draws,
// RNG consumption or results diverge across peers. This uniformly filters gameplay pools and collections by the "mod intersection of all connected peers",
// removing mod content not held by everyone, thereby keeping random sequences and game flow consistent.

/// <summary>
/// Filters mod-owned content not present on every connected peer out of gameplay pools/collections,
/// so deterministic RNG stays aligned between peers with different mod sets.
/// 联机内容过滤入口：提供通用 Filter 以及事件专用的安全包装方法。
/// EN: Multiplayer content-filter entry point: provides generic Filter and event-specific safe wrapper methods.
/// </summary>
public static class ContentFilterPatches
{
    private static int _activationLogged; // 标记是否已打印过“过滤已激活”日志，用原子操作避免并发重复输出 / Flag for whether the "filtering active" log has been printed; atomic operations prevent duplicate concurrent output

    // 首次真正触发内容过滤时只记一条日志，便于确认补丁生效且不刷屏。
    // Log once when content filtering first actually triggers, to confirm patches are active without spamming the log.
    public static void LogFirstActivation()
    {
        if (Interlocked.Exchange(ref _activationLogged, 1) == 0)
        {
            Log.Info($"[Sts2CompatBridge] content filtering active (peers={BridgeSession.PeerCount})");
        }
    }

    // 无锁快速检查，未记录过时才走原子 CAS 打印首条激活日志。
    // Lock-free fast check; only when not yet recorded take the atomic CAS path to print the first activation log.
    private static void EnsureActivationLogged()
    {
        if (Volatile.Read(ref _activationLogged) == 0)
        {
            LogFirstActivation();
        }
    }

    // 通用内容过滤：按 peer 交集判断每个 AbstractModel 是否允许出现在本端内容池中。
    // 注意这里立即 ToList() 固化结果，避免调用方迭代时底层集合变化或多次求值产生不同顺序。
    // Generic content filter: decide by peer intersection whether each AbstractModel is allowed in local content pools.
    // Note it immediately ToList()s to freeze the result, avoiding underlying collection changes during caller iteration or different orders from repeated evaluation.
    public static IEnumerable<T> Filter<T>(IEnumerable<T>? src) where T : AbstractModel
    {
        if (src == null)
        {
            return src!;
        }
        // 单机/未建立联机会话时不做任何过滤，避免影响正常单人游戏内容。
        // Do no filtering in singleplayer/when no multiplayer session is established, avoiding impact on normal singleplayer content.
        if (BridgeSession.PeerCount == 0)
        {
            return src;
        }
        EnsureActivationLogged();
        // null 元素保留原样，留给上层原有逻辑处理，避免过滤改变空值语义。
        // Keep null elements as-is for upper-layer logic, avoiding changing null semantics through filtering.
        return src.Where(m => m == null || BridgeSession.IsModelAllowed(m)).ToList();
    }

    // 事件池过滤包装：供 GenerateRooms transpiler 调用以替换 ActModel.AllEvents getter。
    // 任何异常都降级为未过滤列表或空列表，保证房间生成不会因 mod 内容元数据异常而崩溃。
    // Event pool filter wrapper: called by the GenerateRooms transpiler to replace the ActModel.AllEvents getter.
    // Any exception degrades to the unfiltered list or an empty list, ensuring room generation does not crash from mod content metadata errors.
    public static IEnumerable<EventModel> FilterEvents(ActModel act)
    {
        try
        {
            return Filter<EventModel>(act?.AllEvents);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] FilterEvents failed: {e}");
            try
            {
                // 次级兜底：属性本身可能再次抛错，因此再包一层 try。
                // Secondary fallback: the property itself may throw again, so wrap another try around it.
                return act?.AllEvents ?? Array.Empty<EventModel>();
            }
            catch
            {
                return Array.Empty<EventModel>();
            }
        }
    }

    // 共享事件池过滤包装：供 GenerateRooms transpiler 调用以替换 ModelDb.AllSharedEvents getter。
    // 同样采用异常降级策略，防止单个 mod 的事件模型访问失败中断房间生成。
    // Shared event pool filter wrapper: called by the GenerateRooms transpiler to replace the ModelDb.AllSharedEvents getter.
    // Uses the same exception-degradation strategy to prevent a single mod's event model access failure from interrupting room generation.
    public static IEnumerable<EventModel> FilterSharedEvents()
    {
        try
        {
            return Filter<EventModel>(ModelDb.AllSharedEvents);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] FilterSharedEvents failed: {e}");
            try
            {
                // 回退到原始（未过滤）列表，至少保持单机可运行。
                // Fall back to the original (unfiltered) list so at least singleplayer remains runnable.
                return ModelDb.AllSharedEvents;
            }
            catch
            {
                return Array.Empty<EventModel>();
            }
        }
    }
}

// ---------------- ModelDb static getters ----------------

// 补丁目标：ModelDb.AllCharacters getter；Postfix 过滤返回的角色列表，只保留所有 peer 的 mod 交集允许的角色。
// Patch target: ModelDb.AllCharacters getter; the postfix filters the returned character list, keeping only characters allowed by all peers' mod intersection.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllCharacters), MethodType.Getter)]
internal static class ModelDbAllCharactersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<CharacterModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllCharacters postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.AllSharedEvents getter；Postfix 过滤共享事件池，避免抽取到其他 peer 没有的 mod 事件。
// Patch target: ModelDb.AllSharedEvents getter; the postfix filters the shared event pool, avoiding drawing mod events absent on other peers.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllSharedEvents), MethodType.Getter)]
internal static class ModelDbAllSharedEventsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<EventModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllSharedEvents postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.AllSharedAncients getter；Postfix 过滤共享远古事件池，保持各端候选集合一致。
// Patch target: ModelDb.AllSharedAncients getter; the postfix filters the shared ancient event pool, keeping candidate sets consistent across peers.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllSharedAncients), MethodType.Getter)]
internal static class ModelDbAllSharedAncientsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<AncientEventModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllSharedAncients postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.AllSharedCardPools getter；Postfix 过滤共享卡池，防止 mod 卡池破坏联机一致性。
// Patch target: ModelDb.AllSharedCardPools getter; the postfix filters shared card pools, preventing mod card pools from breaking multiplayer consistency.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllSharedCardPools), MethodType.Getter)]
internal static class ModelDbAllSharedCardPoolsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<CardPoolModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllSharedCardPools postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.AllSharedRelicPools getter；Postfix 过滤共享遗物池，保持各端遗物抽取候选一致。
// Patch target: ModelDb.AllSharedRelicPools getter; the postfix filters the shared relic pool, keeping relic draw candidates consistent across peers.
[HarmonyPatch]
internal static class ModelDbAllSharedRelicPoolsPatch
{
    // 通过反射按名称定位 getter：该属性不便于用 nameof 直接引用，用 AccessTools 显式解析补丁目标。
    // Locate the getter by name via reflection: the property is inconvenient to reference directly with nameof, so resolve the patch target explicitly with AccessTools.
    public static MethodBase TargetMethod() => AccessTools.PropertyGetter(typeof(ModelDb), "AllSharedRelicPools")!;

    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<RelicPoolModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllSharedRelicPools postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.AllSharedPotionPools getter；Postfix 过滤共享药水池，避免不同端药水候选不一致。
// Patch target: ModelDb.AllSharedPotionPools getter; the postfix filters the shared potion pool, avoiding inconsistent potion candidates across peers.
[HarmonyPatch]
internal static class ModelDbAllSharedPotionPoolsPatch
{
    // 通过反射按名称定位 getter，与 AllSharedRelicPools 相同，避免直接依赖不便引用的属性符号。
    // Locate the getter by name via reflection, same as AllSharedRelicPools, avoiding direct reliance on an inconvenient property symbol.
    public static MethodBase TargetMethod() => AccessTools.PropertyGetter(typeof(ModelDb), "AllSharedPotionPools")!;

    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<PotionPoolModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllSharedPotionPools postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.Acts getter；Postfix 过滤章节列表，让各端只使用共同拥有的 act。
// Patch target: ModelDb.Acts getter; the postfix filters the act list, letting peers use only commonly owned acts.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.Acts), MethodType.Getter)]
internal static class ModelDbActsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<ActModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.Acts postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.ActsByIndex getter；Postfix 过滤按索引分组的章节桶，并丢弃被过滤空的桶以维持索引查找语义。
// Patch target: ModelDb.ActsByIndex getter; the postfix filters index-grouped act buckets and drops buckets emptied by filtering to preserve index lookup semantics.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.ActsByIndex), MethodType.Getter)]
internal static class ModelDbActsByIndexPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IReadOnlyList<IReadOnlyList<ActModel>> __result)
    {
        try
        {
            // 边界：空结果或单机模式直接跳过，避免无意义地重建列表。
            // Edge case: skip directly for null result or singleplayer, avoiding meaningless list rebuilds.
            if (__result == null || BridgeSession.PeerCount == 0)
            {
                return;
            }
            ContentFilterPatches.LogFirstActivation();
            // 重建外层列表，保留每个桶内部顺序以维持原有 RNG 抽取顺序。
            // Rebuild the outer list, preserving intra-bucket order to maintain original RNG draw order.
            var filtered = new List<IReadOnlyList<ActModel>>(__result.Count);
            foreach (IReadOnlyList<ActModel>? bucket in __result)
            {
                // 边界：跳过空桶，防止后续过滤访问到空引用。
                // Edge case: skip null buckets to prevent later filtering from accessing null references.
                if (bucket == null)
                {
                    continue;
                }
                List<ActModel> allowed = ContentFilterPatches.Filter(bucket).ToList();
                // 整桶内容都被过滤掉时不再保留该桶，避免按索引取 Act 时出现空桶。
                // Do not keep a bucket when all its contents are filtered out, avoiding empty buckets on indexed Act lookup.
                if (allowed.Count > 0)
                {
                    filtered.Add(allowed);
                }
            }
            __result = filtered;
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.ActsByIndex postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.AllCards getter；Postfix 过滤全部卡牌集合，供奖励/商店/牌池等随机选择使用。
// Patch target: ModelDb.AllCards getter; the postfix filters the full card collection used for random selection by rewards/shops/card pools.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllCards), MethodType.Getter)]
internal static class ModelDbAllCardsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<CardModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllCards postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.AllRelics getter；Postfix 过滤全部遗物集合，避免本端独有 mod 遗物进入随机池。
// Patch target: ModelDb.AllRelics getter; the postfix filters the full relic collection, preventing local-only mod relics from entering random pools.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllRelics), MethodType.Getter)]
internal static class ModelDbAllRelicsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<RelicModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllRelics postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.AllPotions getter；Postfix 过滤全部药水集合，保证各端药水随机候选一致。
// Patch target: ModelDb.AllPotions getter; the postfix filters the full potion collection, ensuring consistent potion random candidates across peers.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllPotions), MethodType.Getter)]
internal static class ModelDbAllPotionsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<PotionModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllPotions postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.AllEvents getter；Postfix 过滤全部事件集合，防止独有 mod 事件被抽到。
// Patch target: ModelDb.AllEvents getter; the postfix filters the full event collection, preventing local-only mod events from being drawn.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllEvents), MethodType.Getter)]
internal static class ModelDbAllEventsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<EventModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllEvents postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.AllEncounters getter；Postfix 过滤全部遭遇集合，保持各端战斗遭遇随机一致。
// Patch target: ModelDb.AllEncounters getter; the postfix filters the full encounter collection, keeping combat encounter randomness consistent across peers.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllEncounters), MethodType.Getter)]
internal static class ModelDbAllEncountersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<EncounterModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllEncounters postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.AllAncients getter；Postfix 过滤全部远古事件集合，避免跨 peer 候选不一致。
// Patch target: ModelDb.AllAncients getter; the postfix filters the full ancient event collection, avoiding inconsistent candidates across peers.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllAncients), MethodType.Getter)]
internal static class ModelDbAllAncientsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<AncientEventModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllAncients postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.AllCardPools getter；Postfix 过滤全部卡池，剔除仅部分 peer 安装的 mod 卡池。
// Patch target: ModelDb.AllCardPools getter; the postfix filters all card pools, removing mod card pools installed on only some peers.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllCardPools), MethodType.Getter)]
internal static class ModelDbAllCardPoolsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<CardPoolModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllCardPools postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.AllPotionPools getter；Postfix 过滤全部药水池，保持各端药水池集合一致。
// Patch target: ModelDb.AllPotionPools getter; the postfix filters all potion pools, keeping potion pool sets consistent across peers.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllPotionPools), MethodType.Getter)]
internal static class ModelDbAllPotionPoolsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<PotionPoolModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllPotionPools postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.AllRelicPools getter；Postfix 过滤全部遗物池，避免各端池子不同导致随机分叉。
// Patch target: ModelDb.AllRelicPools getter; the postfix filters all relic pools, avoiding divergence from differing pools across peers.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllRelicPools), MethodType.Getter)]
internal static class ModelDbAllRelicPoolsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<RelicPoolModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllRelicPools postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.AllCharacterCardPools getter；Postfix 过滤角色专属卡池，剔除不兼容 mod 的角色卡池。
// Patch target: ModelDb.AllCharacterCardPools getter; the postfix filters character-specific card pools, removing character card pools from incompatible mods.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllCharacterCardPools), MethodType.Getter)]
internal static class ModelDbAllCharacterCardPoolsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<CardPoolModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllCharacterCardPools postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.AllCharacterPotionPools getter；Postfix 过滤角色专属药水池，保持跨端一致。
// Patch target: ModelDb.AllCharacterPotionPools getter; the postfix filters character-specific potion pools, keeping them consistent across peers.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllCharacterPotionPools), MethodType.Getter)]
internal static class ModelDbAllCharacterPotionPoolsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<PotionPoolModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllCharacterPotionPools postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.AllCharacterRelicPools getter；Postfix 过滤角色专属遗物池，避免独有 mod 内容被抽中。
// Patch target: ModelDb.AllCharacterRelicPools getter; the postfix filters character-specific relic pools, avoiding drawing local-only mod content.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllCharacterRelicPools), MethodType.Getter)]
internal static class ModelDbAllCharacterRelicPoolsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<RelicPoolModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllCharacterRelicPools postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.CharacterRelicPools getter；Postfix 过滤当前角色遗物池，保持各端候选一致。
// Patch target: ModelDb.CharacterRelicPools getter; the postfix filters the current character's relic pool, keeping candidates consistent across peers.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.CharacterRelicPools), MethodType.Getter)]
internal static class ModelDbCharacterRelicPoolsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<RelicPoolModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.CharacterRelicPools postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.GoodModifiers getter；Postfix 过滤正面 run modifier 列表，只保留 peer 交集允许项。
// Patch target: ModelDb.GoodModifiers getter; the postfix filters the positive run modifier list, keeping only peer-intersection allowed entries.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.GoodModifiers), MethodType.Getter)]
internal static class ModelDbGoodModifiersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IReadOnlyList<ModifierModel> __result)
    {
        try
        {
            // 边界：空列表或单机模式直接返回，保留原只读列表引用与行为。
            // Filter 返回惰性序列，这里立即 ToList() 以满足 IReadOnlyList 返回类型并固化结果。
            // Edge case: return directly for null list or singleplayer, preserving the original read-only list reference and behavior.
            // Filter returns a lazy sequence; materialize with ToList() here to satisfy IReadOnlyList and freeze the result.
            if (__result == null || BridgeSession.PeerCount == 0)
            {
                return;
            }
            __result = ContentFilterPatches.Filter(__result).ToList();
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.GoodModifiers postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.BadModifiers getter；Postfix 过滤负面 run modifier 列表，只保留 peer 交集允许项。
// Patch target: ModelDb.BadModifiers getter; the postfix filters the negative run modifier list, keeping only peer-intersection allowed entries.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.BadModifiers), MethodType.Getter)]
internal static class ModelDbBadModifiersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IReadOnlyList<ModifierModel> __result)
    {
        try
        {
            // 边界：空列表或单机模式直接返回，避免替换原列表。
            // 立即物化为新 List，既满足 IReadOnlyList 类型也不修改游戏内部原集合。
            // Edge case: return directly for null list or singleplayer, avoiding replacing the original list.
            // Materialize immediately into a new List, satisfying IReadOnlyList without modifying the game's original internal collection.
            if (__result == null || BridgeSession.PeerCount == 0)
            {
                return;
            }
            __result = ContentFilterPatches.Filter(__result).ToList();
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.BadModifiers postfix failed: {e}");
        }
    }
}

// 补丁目标：ModelDb.MutuallyExclusiveModifiers getter；Postfix 过滤互斥 modifier 分组，丢弃含被禁用项的分组/成员。
// Patch target: ModelDb.MutuallyExclusiveModifiers getter; the postfix filters mutually exclusive modifier groups, dropping disallowed members/groups.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.MutuallyExclusiveModifiers), MethodType.Getter)]
internal static class ModelDbMutuallyExclusiveModifiersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IReadOnlyList<IReadOnlySet<ModifierModel>> __result)
    {
        try
        {
            if (__result == null || BridgeSession.PeerCount == 0)
            {
                return;
            }
            // 仅在确实需要处理联机过滤时记录首次激活日志。
            // 重建分组列表；每个分组内部重建 HashSet，避免改动游戏原始集合对象。
            // Log first activation only when multiplayer filtering actually needs handling.
            // Rebuild the group list; rebuild a HashSet inside each group to avoid modifying the game's original collection objects.
            ContentFilterPatches.LogFirstActivation();
            var filtered = new List<IReadOnlySet<ModifierModel>>(__result.Count);
            foreach (IReadOnlySet<ModifierModel>? set in __result)
            {
                // 边界：跳过空分组，防止后续遍历出现空引用。
                // Edge case: skip null groups to prevent null references during later traversal.
                if (set == null)
                {
                    continue;
                }
                // 逐个保留仍被所有 peer 允许的 modifier，组内成员均兼容时才保留该互斥组。
                // Keep modifiers still allowed by all peers one by one; retain this mutually exclusive group only when all members are compatible.
                var allowed = new HashSet<ModifierModel>();
                foreach (ModifierModel? m in set)
                {
                    // 保留 null 判断但不把 null 写入集合；兼容原数据中可能出现的空槽位。
                    // Keep the null check but do not add null to the set; tolerates possible null slots in original data.
                    if (m == null || BridgeSession.IsModelAllowed(m))
                    {
                        if (m != null)
                        {
                            allowed.Add(m);
                        }
                    }
                }
                // 过滤后为空的互斥组无需保留，避免生成无法满足的互斥约束。
                // Do not keep mutually exclusive groups that are empty after filtering, avoiding unsatisfiable exclusive constraints.
                if (allowed.Count > 0)
                {
                    filtered.Add(allowed);
                }
            }
            __result = filtered;
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.MutuallyExclusiveModifiers postfix failed: {e}");
        }
    }
}

// ---------------- Pool model instance getters ----------------

// 补丁目标：CardPoolModel.AllCards getter；Postfix 过滤该卡池实例内的卡牌，防止 mod 卡牌从池子被抽到。
// Patch target: CardPoolModel.AllCards getter; the postfix filters cards in this card pool instance, preventing mod cards from being drawn from the pool.
[HarmonyPatch(typeof(CardPoolModel), nameof(CardPoolModel.AllCards), MethodType.Getter)]
internal static class CardPoolModelAllCardsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<CardModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] CardPoolModel.AllCards postfix failed: {e}");
        }
    }
}

// 补丁目标：RelicPoolModel.AllRelics getter；Postfix 过滤该遗物池实例内容。
// Patch target: RelicPoolModel.AllRelics getter; the postfix filters this relic pool instance's contents.
[HarmonyPatch(typeof(RelicPoolModel), nameof(RelicPoolModel.AllRelics), MethodType.Getter)]
internal static class RelicPoolModelAllRelicsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<RelicModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] RelicPoolModel.AllRelics postfix failed: {e}");
        }
    }
}

// 补丁目标：PotionPoolModel.AllPotions getter；Postfix 过滤该药水池实例内容。
// Patch target: PotionPoolModel.AllPotions getter; the postfix filters this potion pool instance's contents.
[HarmonyPatch(typeof(PotionPoolModel), nameof(PotionPoolModel.AllPotions), MethodType.Getter)]
internal static class PotionPoolModelAllPotionsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<PotionModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] PotionPoolModel.AllPotions postfix failed: {e}");
        }
    }
}

// ---------------- ActModel instance getters ----------------

// 补丁目标：ActModel.AllEncounters getter；Postfix 过滤当前章节的全部遭遇，保持各端章节遭遇池一致。
// Patch target: ActModel.AllEncounters getter; the postfix filters all encounters of the current act, keeping act encounter pools consistent across peers.
[HarmonyPatch(typeof(ActModel), nameof(ActModel.AllEncounters), MethodType.Getter)]
internal static class ActModelAllEncountersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<EncounterModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ActModel.AllEncounters postfix failed: {e}");
        }
    }
}

// 补丁目标：ActModel.AllWeakEncounters getter；Postfix 过滤弱遭遇池，配合房间生成随机序列。
// Patch target: ActModel.AllWeakEncounters getter; the postfix filters the weak encounter pool to align with room-generation random sequences.
[HarmonyPatch(typeof(ActModel), nameof(ActModel.AllWeakEncounters), MethodType.Getter)]
internal static class ActModelAllWeakEncountersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<EncounterModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ActModel.AllWeakEncounters postfix failed: {e}");
        }
    }
}

// 补丁目标：ActModel.AllRegularEncounters getter；Postfix 过滤常规遭遇池。
// Patch target: ActModel.AllRegularEncounters getter; the postfix filters the regular encounter pool.
[HarmonyPatch(typeof(ActModel), nameof(ActModel.AllRegularEncounters), MethodType.Getter)]
internal static class ActModelAllRegularEncountersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<EncounterModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ActModel.AllRegularEncounters postfix failed: {e}");
        }
    }
}

// 补丁目标：ActModel.AllEliteEncounters getter；Postfix 过滤精英遭遇池。
// Patch target: ActModel.AllEliteEncounters getter; the postfix filters the elite encounter pool.
[HarmonyPatch(typeof(ActModel), nameof(ActModel.AllEliteEncounters), MethodType.Getter)]
internal static class ActModelAllEliteEncountersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<EncounterModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ActModel.AllEliteEncounters postfix failed: {e}");
        }
    }
}

// 补丁目标：ActModel.AllBossEncounters getter；Postfix 过滤 Boss 遭遇池，避免各端 Boss 候选不同。
// Patch target: ActModel.AllBossEncounters getter; the postfix filters the boss encounter pool, avoiding different boss candidates across peers.
[HarmonyPatch(typeof(ActModel), nameof(ActModel.AllBossEncounters), MethodType.Getter)]
internal static class ActModelAllBossEncountersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<EncounterModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ActModel.AllBossEncounters postfix failed: {e}");
        }
    }
}

// ---------------- ActModel.GenerateRooms transpiler (AllEvents) ----------------

// 补丁目标：ActModel.GenerateRooms(Rng, UnlockState, bool, bool)；Transpiler 把方法内对 AllEvents/AllSharedEvents getter 的调用
// 替换为 ContentFilterPatches 的过滤版本，防止房间生成阶段直接把独有 mod 事件放进随机候选导致 RNG 分叉。
// Patch target: ActModel.GenerateRooms(Rng, UnlockState, bool, bool); the transpiler replaces calls to the AllEvents/AllSharedEvents getters inside the method
// with ContentFilterPatches' filtered versions, preventing local-only mod events from entering random candidates during room generation and diverging RNG.
[HarmonyPatch(typeof(ActModel), nameof(ActModel.GenerateRooms), new Type[] { typeof(Rng), typeof(UnlockState), typeof(bool), typeof(bool) })]
internal static class ActModelGenerateRoomsTranspiler
{
    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        List<CodeInstruction> list = instructions.ToList();
        try
        {
            // 通过 AccessTools 反射解析原 getter 与过滤方法，用于校验 IL 操作数并判断方法签名是否仍存在。
            // Resolve original getters and filter methods via AccessTools reflection, to validate IL operands and check whether method signatures still exist.
            MethodInfo? fromEvents = AccessTools.PropertyGetter(typeof(ActModel), nameof(ActModel.AllEvents));
            MethodInfo? fromShared = AccessTools.PropertyGetter(typeof(ModelDb), nameof(ModelDb.AllSharedEvents));
            MethodInfo? toEvents = AccessTools.Method(typeof(ContentFilterPatches), nameof(ContentFilterPatches.FilterEvents));
            MethodInfo? toShared = AccessTools.Method(typeof(ContentFilterPatches), nameof(ContentFilterPatches.FilterSharedEvents));
            // 任一替换目标解析失败就原样返回 IL，宁可不打补丁也不能破坏核心房间生成逻辑。
            // Return the IL unchanged if either replacement target fails to resolve; prefer skipping the patch over breaking core room generation logic.
            if (toEvents == null || toShared == null)
            {
                Log.Error("[Sts2CompatBridge] ActModel.GenerateRooms transpiler: method lookup failed; skipping");
                return list;
            }
            // 记录替换次数并输出日志，方便在游戏更新后确认 IL 匹配是否仍然有效。
            // Count replacements and log them, making it easy to verify after a game update whether IL matching still works.
            int replacedEvents = 0;
            int replacedShared = 0;
            // 扫描全部 IL 指令，只改写对两个事件 getter 的方法调用。
            // Scan all IL instructions, rewriting only method calls to the two event getters.
            for (int i = 0; i < list.Count; i++)
            {
                CodeInstruction ins = list[i];
                // 仅处理普通调用/虚调用指令，其余指令保持原样。
                // Handle only normal/virtual call instructions; leave other instructions unchanged.
                if (ins.opcode != OpCodes.Call && ins.opcode != OpCodes.Callvirt)
                {
                    continue;
                }
                // 操作数不是方法信息的指令（如字段访问、常量等）直接跳过。
                // Skip instructions whose operand is not method info (e.g. field access, constants).
                if (ins.operand is not MethodInfo mi)
                {
                    continue;
                }
                // 按名称与声明类型匹配以兼容不同泛型/签名细节；精确 MethodInfo 仅作为辅助校验条件。
                // Match by name and declaring type to tolerate generic/signature differences; exact MethodInfo is only an auxiliary validation condition.
                if (mi.Name == "get_AllEvents" && mi.DeclaringType == typeof(ActModel) && (fromEvents == null || mi == fromEvents || mi.DeclaringType == fromEvents.DeclaringType))
                {
                    // 改为静态调用 FilterEvents(ActModel)：原实例 getter 的 this 位于栈顶，正好作为静态方法的首个参数。
                    // Change to a static call FilterEvents(ActModel): the original instance getter's this is on top of the stack, exactly the first argument of the static method.
                    ins.opcode = OpCodes.Call;
                    ins.operand = toEvents;
                    replacedEvents++;
                }
                // 匹配 ModelDb.AllSharedEvents getter 的调用，同样按名称与声明类型容错匹配。
                // Match calls to the ModelDb.AllSharedEvents getter, likewise tolerantly matched by name and declaring type.
                else if (mi.Name == "get_AllSharedEvents" && mi.DeclaringType == typeof(ModelDb) && (fromShared == null || mi == fromShared || mi.DeclaringType == fromShared.DeclaringType))
                {
                    // 改为调用无参静态方法 FilterSharedEvents()，栈布局与原静态 getter 调用等价。
                    // Change to calling the parameterless static method FilterSharedEvents(); the stack layout is equivalent to the original static getter call.
                    ins.opcode = OpCodes.Call;
                    ins.operand = toShared;
                    replacedShared++;
                }
            }
            Log.Info($"[Sts2CompatBridge] ActModel.GenerateRooms transpiler: replaced AllEvents={replacedEvents}, AllSharedEvents={replacedShared}");
        }
        // 转译发生异常时捕获并返回当前 IL 列表，避免异常向上冒泡导致补丁加载失败。
        // Catch exceptions during transpilation and return the current IL list, avoiding bubbling exceptions that would make the patch fail to load.
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ActModel.GenerateRooms transpiler failed: {e}");
        }
        return list;
    }
}

// ---------------- UnlockState getters ----------------

// 补丁目标：UnlockState.Characters getter；Postfix 过滤解锁状态返回的角色集合，避免可选角色跨端不一致。
// Patch target: UnlockState.Characters getter; the postfix filters the character set returned by the unlock state, avoiding inconsistent selectable characters across peers.
[HarmonyPatch(typeof(UnlockState), nameof(UnlockState.Characters), MethodType.Getter)]
internal static class UnlockStateCharactersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<CharacterModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] UnlockState.Characters postfix failed: {e}");
        }
    }
}

// 补丁目标：UnlockState.SharedAncients getter；Postfix 过滤解锁状态返回的共享远古事件集合。
// Patch target: UnlockState.SharedAncients getter; the postfix filters the shared ancient event set returned by the unlock state.
[HarmonyPatch(typeof(UnlockState), nameof(UnlockState.SharedAncients), MethodType.Getter)]
internal static class UnlockStateSharedAncientsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<AncientEventModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] UnlockState.SharedAncients postfix failed: {e}");
        }
    }
}

// ---------------- RestSiteOption.Generate ----------------

// 补丁目标：RestSiteOption.Generate；Postfix 过滤休息点选项列表，只保留类型位于所有 peer mod 交集内的选项。
// Patch target: RestSiteOption.Generate; the postfix filters the rest site option list, keeping only options whose types are in all peers' mod intersection.
[HarmonyPatch(typeof(RestSiteOption), nameof(RestSiteOption.Generate))]
internal static class RestSiteOptionGeneratePatch
{
    [HarmonyPostfix]
    private static void Postfix(ref List<RestSiteOption> __result)
    {
        try
        {
            // 边界：空结果或单机模式直接跳过，不重建选项列表。
            // Edge case: skip directly for null result or singleplayer; do not rebuild the option list.
            if (__result == null || BridgeSession.PeerCount == 0)
            {
                return;
            }
            // 先快速扫描是否真的需要剔除，避免在无需改动时重建列表影响原行为与性能。
            // First quickly scan whether removal is actually needed, avoiding rebuilding the list and affecting behavior/performance when unchanged.
            bool anyRemoved = false;
            foreach (RestSiteOption? opt in __result)
            {
                // 休息点选项按实际运行时类型判断是否被所有 peer 支持。
                // Determine whether a rest site option is supported by all peers by its actual runtime type.
                if (opt != null && !BridgeSession.IsTypeAllowed(opt.GetType()))
                {
                    anyRemoved = true;
                    break;
                }
            }
            // 没有需要剔除的项时直接返回，保留原列表引用。
            // Return directly when nothing needs removal, preserving the original list reference.
            if (!anyRemoved)
            {
                return;
            }
            ContentFilterPatches.LogFirstActivation();
            // 重建新列表并保持剩余选项原有顺序，确保各端休息点选项随机结果一致。
            // Rebuild a new list preserving the original order of remaining options, ensuring consistent rest site option random results across peers.
            var filtered = new List<RestSiteOption>(__result.Count);
            foreach (RestSiteOption? opt in __result)
            {
                // null 项原样保留，非空项仅保留 peer 交集允许的类型。
                // Keep null entries as-is; for non-null entries keep only types allowed by the peer intersection.
                if (opt == null || BridgeSession.IsTypeAllowed(opt.GetType()))
                {
                    filtered.Add(opt!);
                }
            }
            __result = filtered;
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] RestSiteOption.Generate postfix failed: {e}");
        }
    }
}
