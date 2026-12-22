using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;

namespace Sts2CompatBridge.Patches;

// 解决的问题：游戏用 MessageTypes / ActionTypes 的 NetTypeCache 按「类型注册顺序」给网络消息和行动
// 分配整数 type id，并在通信时只传这个 id。原版顺序只统计游戏本体及 vanilla 子类型列表，加入 mod 后
// 两端（或不同 mod 集合两端）的类型表不一致，id 会错位导致消息解析成错误类型。
// 本文件在 Initialize 之后重建这两张表：把 base / bridge / 双方都允许的其他 mod 类型按确定性顺序
// 排序重新编号（base -> bridge -> 按 mod id 排序的 otherAllowed），并在对端可用 mod 集合变化时重刷，
// 保证联机两端对同一类型的 id 一致。
// Problem solved: the game uses MessageTypes / ActionTypes NetTypeCache to assign integer type ids to network
// messages and actions based on type registration order, and only transmits this id. The vanilla order only
// counts game base types and the vanilla subtype list; with mods, type tables differ between peers (or between
// different mod sets), ids shift, and messages get parsed as the wrong type. This file rebuilds both tables
// after Initialize: deterministically sorts and renumbers base / bridge / other mods allowed on both sides
// (base -> bridge -> otherAllowed sorted by mod id), and refreshes when the peer's allowed mod set changes,
// ensuring both ends of a multiplayer session agree on the id for a given type.
internal static class TypeCacheRebuilder
{
    // 游戏本体程序集与桥接 mod 程序集，用于把类型分组并保证分组顺序稳定（引用相等即可）。
    // Base game assembly and bridge mod assembly, used to group types and keep group order stable (reference equality suffices).
    private static readonly Assembly BaseAssembly = typeof(MessageTypes).Assembly;
    private static readonly Assembly BridgeAssembly = typeof(BridgeSession).Assembly;
    // 重建会改静态缓存；串行化避免消息类型与行动类型重建/并发触发时互相踩踏。
    // Rebuilds mutate static caches; serialize them to avoid message-type and action-type rebuilds clobbering each other under concurrency.
    private static readonly object RebuildLock = new();

    // 重建 MessageTypes 的静态 NetTypeCache<INetMessage>：
    // 合并 vanilla 子类型列表 INetMessageSubtypes.All 与各 mod 中实现 INetMessage 的类型，再统一重排。
    // Rebuild the static NetTypeCache<INetMessage> of MessageTypes:
    // merge the vanilla subtype list INetMessageSubtypes.All with INetMessage-implementing types from mods, then reorder uniformly.
    internal static void RebuildMessageTypes()
    {
        lock (RebuildLock)
        {
            try
            {
                // 反射拿私有静态字段 _cache（类型为 NetTypeCache<INetMessage>）。
                // Reflect the private static field _cache (of type NetTypeCache<INetMessage>).
                FieldInfo? field = typeof(MessageTypes).GetField("_cache", BindingFlags.Static | BindingFlags.NonPublic);
                if (field == null)
                {
                    Log.Error($"[{BridgeSession.ModId}] MessageTypes._cache field not found");
                    return;
                }
                object? cache = field.GetValue(null);
                var types = new List<Type>();
                types.AddRange(INetMessageSubtypes.All);
                types.AddRange(ReflectionHelper.GetSubtypesInMods<INetMessage>());
                RebuildInner<INetMessage>(cache, field, types, logManifestId: true);
            }
            catch (Exception e)
            {
                Log.Error($"[{BridgeSession.ModId}] MessageTypes rebuild failed: {e}");
            }
        }
    }

    // 重建 ActionTypes 的静态 NetTypeCache<INetAction>，流程与消息类型对称。
    // Rebuild the static NetTypeCache<INetAction> of ActionTypes, with a flow symmetric to message types.
    internal static void RebuildActionTypes()
    {
        lock (RebuildLock)
        {
            try
            {
                FieldInfo? field = typeof(ActionTypes).GetField("_cache", BindingFlags.Static | BindingFlags.NonPublic);
                if (field == null)
                {
                    Log.Error($"[{BridgeSession.ModId}] ActionTypes._cache field not found");
                    return;
                }
                object? cache = field.GetValue(null);
                var types = new List<Type>();
                types.AddRange(INetActionSubtypes.All);
                types.AddRange(ReflectionHelper.GetSubtypesInMods<INetAction>());
                RebuildInner<INetAction>(cache, field, types, logManifestId: false);
            }
            catch (Exception e)
            {
                Log.Error($"[{BridgeSession.ModId}] ActionTypes rebuild failed: {e}");
            }
        }
    }

    // 通用重建逻辑：对 TBase（INetMessage 或 INetAction）收集候选类型，过滤/去重/排序后
    // 反射写入 NetTypeCache<TBase> 的 _idToType(List<Type>) 与 _typeToId(Dictionary<Type,int>)。
    // Generic rebuild logic: collect candidate types for TBase (INetMessage or INetAction), filter/deduplicate/sort, then
    // reflectively write NetTypeCache<TBase>'s _idToType (List<Type>) and _typeToId (Dictionary<Type,int>).
    private static void RebuildInner<TBase>(object? cache, FieldInfo cacheField, IEnumerable<Type> types, bool logManifestId) where TBase : class
    {
        Type cacheType = typeof(NetTypeCache<TBase>);
        // 两个私有实例字段：按 id 索引的类型数组、按类型反查 id 的字典。
        // Two private instance fields: a list of types indexed by id, and a dictionary mapping type back to id.
        FieldInfo? idToTypeField = cacheType.GetField("_idToType", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo? typeToIdField = cacheType.GetField("_typeToId", BindingFlags.Instance | BindingFlags.NonPublic);
        if (idToTypeField == null || typeToIdField == null)
        {
            Log.Error($"[{BridgeSession.ModId}] NetTypeCache<{typeof(TBase).Name}> fields not found; skipping rebuild");
            return;
        }

        // 原始候选集合去重；具体类型才纳入（抽象类/接口不能实例化，不应占 id）。
        // Deduplicate the raw candidate set; include only concrete types (abstract classes/interfaces cannot be instantiated and should not take an id).
        var all = new List<Type>();
        var seen = new HashSet<Type>();

        void AddType(Type? t)
        {
            if (t == null || t.IsAbstract || t.IsInterface)
            {
                return;
            }
            if (!ReflectionHelper.InheritsOrImplements(t, typeof(TBase)))
            {
                return;
            }
            if (seen.Add(t))
            {
                all.Add(t);
            }
        }

        foreach (Type t in types)
        {
            AddType(t);
        }
        // 额外扫描桥接程序集自身，确保 BridgeManifestMessage 等本 mod 类型一定进表（即使 vanilla 子类型扫描没覆盖）。
        // Additionally scan the bridge assembly itself to ensure this mod's types such as BridgeManifestMessage are included (even if the vanilla subtype scan misses them).
        try
        {
            foreach (Type t in BridgeAssembly.GetTypes())
            {
                AddType(t);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] failed to scan bridge assembly types for {typeof(TBase).Name}: {e}");
        }

        // 分组 1：游戏本体类型。按 Name + FullName 序数排序，确定性优于反射返回顺序。
        // Group 1: base game types. Sorted ordinally by Name + FullName, which is more deterministic than reflection order.
        List<Type> baseTypes = all
            .Where(t => t.Assembly == BaseAssembly)
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ThenBy(t => t.FullName ?? string.Empty, StringComparer.Ordinal)
            .ToList();
        // 分组 2：桥接 mod 类型，同样确定性排序，排在 base 之后。
        // Group 2: bridge mod types, similarly deterministically sorted and placed after base.
        List<Type> bridgeTypes = all
            .Where(t => t.Assembly == BridgeAssembly)
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ThenBy(t => t.FullName ?? string.Empty, StringComparer.Ordinal)
            .ToList();
        // Other mod types: only include types whose owning mod is allowed on every connected peer.
        // Ordering by (mod id, type FullName) is deterministic across peers.
        // 关键点：只保留所有已连接对端都有的 mod 的类型（IsModAllowed），否则本地多出的 mod 会让后续 id 偏移；
        // 归属 mod id 为空（未知程序集）时以 "" 处理并按空串参与排序。
        // Key point: keep only types from mods present on every connected peer (IsModAllowed), otherwise an extra local mod shifts later ids;
        // when the owning mod id is null/empty (unknown assembly), treat it as "" and sort using the empty string.
        List<Type> otherTypes = all
            .Where(t => t.Assembly != BaseAssembly && t.Assembly != BridgeAssembly)
            .Select(t => (t, mod: BridgeSession.GetOwningModId(t.Assembly) ?? string.Empty))
            .Where(x => BridgeSession.IsModAllowed(x.mod))
            .OrderBy(x => x.mod, StringComparer.Ordinal)
            .ThenBy(x => x.t.FullName ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(x => x.t.Name, StringComparer.Ordinal)
            .Select(x => x.t)
            .ToList();

        // 最终编号顺序固定为 base -> bridge -> otherAllowed，与两端约定的顺序一致。
        // Final numbering order is fixed as base -> bridge -> otherAllowed, matching the order agreed by both sides.
        var ordered = new List<Type>(baseTypes.Count + bridgeTypes.Count + otherTypes.Count);
        ordered.AddRange(baseTypes);
        ordered.AddRange(bridgeTypes);
        ordered.AddRange(otherTypes);

        object? target = cache;
        // 若 Initialize 尚未建缓存（cache 为 null），构造一个空缓存并写回静态字段，后续统一填充。
        // If Initialize has not built the cache yet (cache is null), construct an empty cache and write it back to the static field, then fill it uniformly.
        if (target == null)
        {
            Log.Warn($"[{BridgeSession.ModId}] NetTypeCache<{typeof(TBase).Name}> was null; constructing a fresh cache");
            try
            {
                target = new NetTypeCache<TBase>(new List<Type>());
                cacheField.SetValue(null, target);
            }
            catch (Exception e)
            {
                Log.Error($"[{BridgeSession.ModId}] failed to construct NetTypeCache<{typeof(TBase).Name}>: {e}");
                return;
            }
        }

        // Build new containers and try to swap the field references first (reader-safe); fall back to in-place mutation.
        // 先构造全新 List/Dictionary，再整体替换字段引用：避免 Clear 后 Add 的中间空窗被其他线程读到半截表。
        // Construct fresh List/Dictionary first, then replace the field references as a whole: avoids other threads reading a half-built table between Clear and Add.
        var newList = new List<Type>(ordered);
        var newDict = new Dictionary<Type, int>(ordered.Count);
        // id 从 0 连续递增，与游戏原版 NetTypeCache 的约定一致。
        // ids increment consecutively from 0, matching the game's vanilla NetTypeCache convention.
        for (int i = 0; i < ordered.Count; i++)
        {
            newDict[ordered[i]] = i;
        }
        bool swapped = false;
        try
        {
            idToTypeField.SetValue(target, newList);
            typeToIdField.SetValue(target, newDict);
            swapped = true;
        }
        catch
        {
            // 字段为 readonly/无法反射替换时走原地修改兜底。
            // Fall back to in-place mutation when fields are readonly or cannot be replaced via reflection.
            swapped = false;
        }
        Log.Info($"[{BridgeSession.ModId}] NetTypeCache<{typeof(TBase).Name}> rebuild path: {(swapped ? "field-swap" : "in-place")}");
        if (!swapped)
        {
            if (idToTypeField.GetValue(target) is List<Type> idToType && typeToIdField.GetValue(target) is Dictionary<Type, int> typeToId)
            {
                idToType.Clear();
                idToType.AddRange(ordered);
                typeToId.Clear();
                for (int i = 0; i < ordered.Count; i++)
                {
                    typeToId[ordered[i]] = i;
                }
            }
            else
            {
                Log.Error($"[{BridgeSession.ModId}] NetTypeCache<{typeof(TBase).Name}> fields were unusable; skipping rebuild");
                return;
            }
        }

        // 消息类型重建时额外打印 BridgeManifestMessage 的新 id，便于核对两端清单消息 id 是否一致。
        // When rebuilding message types, additionally log BridgeManifestMessage's new id to verify both sides agree on the manifest message id.
        if (logManifestId)
        {
            string manifestId = newDict.TryGetValue(typeof(BridgeManifestMessage), out int mid) ? mid.ToString() : "<missing>";
            Log.Info($"[{BridgeSession.ModId}] MessageTypes rebuilt: base={baseTypes.Count}, bridge={bridgeTypes.Count}, otherAllowed={otherTypes.Count}, total={ordered.Count}, BridgeManifestMessage id={manifestId}");
        }
        else
        {
            Log.Info($"[{BridgeSession.ModId}] ActionTypes rebuilt: base={baseTypes.Count}, bridge={bridgeTypes.Count}, otherAllowed={otherTypes.Count}, total={ordered.Count}");
        }
    }
}

// 监听 BridgeSession 的对端可用 mod 变化事件：对端集合一变，允许的 mod 集合及类型顺序就变了，
// 必须立刻重刷消息与行动类型表。Hook 幂等，只订阅一次。
// Listen to BridgeSession's peer available-mod change event: whenever the peer set changes, the allowed mod set and type order change,
// so the message and action type tables must be rebuilt immediately. Hook is idempotent and subscribes only once.
internal static class MessageTypeRebuilder
{
    private static bool _hooked;

    public static void Hook()
    {
        if (_hooked)
        {
            return;
        }
        _hooked = true;
        BridgeSession.AvailabilityChanged += OnAvailabilityChanged;
    }

    private static void OnAvailabilityChanged()
    {
        try
        {
            Log.Info($"[{BridgeSession.ModId}] peers changed; rebuilding message/action type tables for allowed mods");
            TypeCacheRebuilder.RebuildMessageTypes();
            TypeCacheRebuilder.RebuildActionTypes();
        }
        catch (Exception e)
        {
            Log.Error($"[{BridgeSession.ModId}] dynamic type table rebuild failed: {e}");
        }
    }
}

// 挂钩 MessageTypes.Initialize() 的 postfix：原版初始化完类型表后，立即订阅对端变化并重排消息表。
// Postfix hooking MessageTypes.Initialize(): after the vanilla type table is initialized, immediately subscribe to peer changes and reorder the message table.
[HarmonyPatch(typeof(MessageTypes), nameof(MessageTypes.Initialize))]
public static class MessageTypesInitializePatch
{
    [HarmonyPostfix]
    public static void Postfix()
    {
        MessageTypeRebuilder.Hook();
        // Safe point: ModManager finished loading and ModelDb/ModeId caches are initialized.
        // 此时 ModManager 已加载完所有 mod 且 ModelDb 缓存就绪，适合初始化内容过滤补丁。
        // At this point ModManager has loaded all mods and the ModelDb cache is ready, making it suitable to initialize content-filter patches.
        Sts2CompatBridge.Patches.ContentFilterGapPatches.EnsureInitialized();
        TypeCacheRebuilder.RebuildMessageTypes();
    }
}

// 挂钩 ActionTypes.Initialize() 的 postfix：与消息类型相同，初始化完立即重排行动类型表。
// Postfix hooking ActionTypes.Initialize(): same as message types, reorder the action type table immediately after initialization.
[HarmonyPatch(typeof(ActionTypes), nameof(ActionTypes.Initialize))]
public static class ActionTypesInitializePatch
{
    [HarmonyPostfix]
    public static void Postfix()
    {
        MessageTypeRebuilder.Hook();
        TypeCacheRebuilder.RebuildActionTypes();
    }
}
