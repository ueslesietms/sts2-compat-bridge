using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Modifiers;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Odds;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Unlocks;

namespace Sts2CompatBridge.Patches;

/// <summary>
/// Closes remaining cross-peer content filtering gaps:
///  - RunState modifier lists (re-added by other mods' prefixes / loaded runs)
///  - ModelDb.AllPowers / ModelDb.Monsters / ActModel.GetUnlockedAncients
///  - BaseLib ModelDbPatches modifier list postfixes
///  - ModHelper per-mod hook subscribers
///
/// 中文：内容过滤的收尾补丁集合。前面的过滤只覆盖了常规入口，这里补齐其余遗漏点：
///  1. 联机对局创建/读档时 RunState 的 modifier 列表（可能被其他 mod 的 prefix
///     重新塞回，或从存档恢复后没经过过滤）；
///  2. ModelDb.AllPowers / ModelDb.Monsters 这类之前漏掉的 getter；
///  3. 各 ActModel（含 BaseLib 自定义幕）的 GetUnlockedAncients；
///  4. BaseLib ModelDbPatches 的 Good/Bad/MutuallyExclusiveModifiers postfix；
///  5. ModHelper 里按 mod 注册的 run/combat hook 订阅者——单边 mod 的 hook
///     不能在对端触发，要按委托声明类型剪掉。
/// 总目标：不让本端独有 mod 内容流入联机数据，同时缺 BaseLib / 反射失败时
/// 尽量 fail-open，不把游戏弄崩。
/// EN: Final round of content-filtering patches. Earlier filters only covered regular entry points; this fills remaining gaps:
///  1. RunState modifier list when creating/loading a multiplayer run (may be re-added by other mods' prefixes,
///     or restored from a save without being filtered);
///  2. Previously missed getters such as ModelDb.AllPowers / ModelDb.Monsters;
///  3. GetUnlockedAncients on every ActModel (including BaseLib custom acts);
///  4. BaseLib ModelDbPatches Good/Bad/MutuallyExclusiveModifiers postfixes;
///  5. Per-mod run/combat hook subscribers in ModHelper — one-sided mod hooks must not fire on the peer,
///     so prune them by delegate declaring type.
/// Overall goal: prevent local-only mod content from leaking into multiplayer data while staying
/// fail-open where possible when BaseLib is missing / reflection fails, rather than crashing the game.
/// </summary>
public static class ContentFilterGapPatches
{
    // 一次性初始化闸门：用 Interlocked.Exchange 保证多次调用（重复初始化/重载）只执行一次。
    // One-time initialization gate: Interlocked.Exchange ensures repeated calls (re-init/reload) execute only once.
    private static int _initialized;
    // 独立 Harmony 实例（id 带 .gaps 后缀），专用于给运行时反射到的 BaseLib/子类方法打补丁。
    // Separate Harmony instance (id suffixed with .gaps), dedicated to patching BaseLib/subclass methods discovered via runtime reflection.
    private static Harmony? _manualHarmony;

    // 预缓存 transpiler 要注入调用的目标方法句柄；找不到时为 null，转译时安全跳过。
    // Pre-cache the target method handle that the transpiler injects a call to; null if not found, in which case transpilation safely skips.
    private static readonly MethodInfo? _mFilterModifiersReadOnly =
        AccessTools.Method(typeof(ContentFilterGapPatches), nameof(FilterModifiersReadOnly));

    /// <summary>
    /// Manual runtime patching for BaseLib / per-subclass ActModel methods + hook subscriber filtering.
    /// Must be called once from MainFile.Initialize (after or before PatchAll; both are fine).
    ///
    /// 中文：初始化入口。依次挂 AvailabilityChanged 回调、做一次 hook 订阅者过滤、
    /// 建独立 Harmony 实例，再用反射给"编译期拿不到具体类型"的目标运行时打补丁。
    /// 每一步单独 try/catch，某一步失败不影响后续步骤。
    /// EN: Initialization entry point. In order: subscribe AvailabilityChanged callback, run hook subscriber filtering once,
    /// create a separate Harmony instance, then use reflection to patch targets whose concrete types are unavailable at compile time.
    /// Each step has its own try/catch so a failure in one step does not affect subsequent steps.
    /// </summary>
    public static void EnsureInitialized()
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0)
        {
            return;
        }
        // 联机可用状态变化（有对端加入/离开）时重新应用 hook 过滤。
        // Re-apply hook filtering when multiplayer availability changes (a peer joins/leaves).
        try
        {
            BridgeSession.AvailabilityChanged += OnAvailabilityChanged;
        }
        catch (Exception e)
        {
            Log.Error($"[{BridgeSession.ModId}] ContentFilterGapPatches failed to subscribe AvailabilityChanged: {e}");
        }
        // 先做一次订阅者过滤：此时各 mod 可能已经注册过 hook，需要立即剪掉单边订阅者。
        // Run subscriber filtering once first: mods may have already registered hooks at this point, so one-sided subscribers need pruning immediately.
        try
        {
            ModHelperHookSubscriberFilter.Apply();
        }
        catch (Exception e)
        {
            Log.Error($"[{BridgeSession.ModId}] ContentFilterGapPatches initial hook filtering failed: {e}");
        }
        // 建独立 Harmony 实例；创建失败就直接返回（后面所有运行时补丁都依赖它）。
        // Create a separate Harmony instance; return immediately if creation fails (all subsequent runtime patches depend on it).
        try
        {
            _manualHarmony = new Harmony(BridgeSession.ModId + ".gaps");
        }
        catch (Exception e)
        {
            Log.Error($"[{BridgeSession.ModId}] ContentFilterGapPatches failed to create Harmony instance: {e}");
            return;
        }
        // 给游戏内/BaseLib/各 mod 的 ActModel 子类补 GetUnlockedAncients postfix。
        // Add a GetUnlockedAncients postfix to ActModel subclasses in the base game / BaseLib / mods.
        try
        {
            ContentFilterGapRuntimePatches.PatchActGetUnlockedAncients(_manualHarmony);
        }
        catch (Exception e)
        {
            Log.Error($"[{BridgeSession.ModId}] ContentFilterGapPatches GetUnlockedAncients patching failed: {e}");
        }
        // BaseLib 存在时，给它自己的 ModelDbPatches modifier 列表方法补过滤。
        // When BaseLib is present, add filtering to its own ModelDbPatches modifier list methods.
        try
        {
            ContentFilterGapRuntimePatches.PatchBaseLibModelDbPatches(_manualHarmony);
        }
        catch (Exception e)
        {
            Log.Error($"[{BridgeSession.ModId}] ContentFilterGapPatches BaseLib ModelDbPatches patching failed: {e}");
        }
    }

    // 联机状态变化回调：对端加入/离开会改变"允许模型集合"，需要重新扫一遍 hook 订阅者。
    // Multiplayer state-change callback: a peer joining/leaving changes the "allowed model set", so hook subscribers must be re-scanned.
    private static void OnAvailabilityChanged()
    {
        try
        {
            ModHelperHookSubscriberFilter.Apply();
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] ContentFilterGapPatches.OnAvailabilityChanged failed: {e}");
        }
    }

    // ---------------- modifiers (RunState new/loaded run) ----------------

    /// <summary>
    /// Filters a modifier list by cross-peer allowance. Null / no peers passes through unchanged.
    ///
    /// 中文：按跨端允许集合过滤 modifier 列表。输入为 null 或没有对端时原样返回
    /// （单机/无联机时不做任何改动）；null 项和已废弃的 DeprecatedModifier 直接剔除，
    /// 其余用 BridgeSession.IsModelAllowed 判断。任何异常都回退返回原始列表（fail-open）。
    /// EN: Filters a modifier list by the cross-peer allow set. Returns unchanged when input is null or there are no peers
    /// (no changes in singleplayer / without a multiplayer session); null entries and deprecated DeprecatedModifier are removed directly,
    /// the rest are checked with BridgeSession.IsModelAllowed. Any exception falls back to returning the original list (fail-open).
    /// </summary>
    public static IReadOnlyList<ModifierModel> FilterModifiersReadOnly(IReadOnlyList<ModifierModel>? modifiers)
    {
        try
        {
            if (modifiers == null || BridgeSession.PeerCount == 0)
            {
                return modifiers!;
            }
            ContentFilterPatches.LogFirstActivation();
            var result = new List<ModifierModel>(modifiers.Count);
            foreach (ModifierModel? m in modifiers)
            {
                if (m == null || m is DeprecatedModifier)
                {
                    continue;
                }
                if (!BridgeSession.IsModelAllowed(m))
                {
                    continue;
                }
                result.Add(m);
            }
            return result;
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] FilterModifiersReadOnly failed: {e}");
            return modifiers!;
        }
    }

    // 通用 transpiler 片段：在目标方法体最前面注入
    //   ldarg.2 → call FilterModifiersReadOnly → starg.s 2
    // 即用过滤后的列表覆盖第 3 个参数（modifiers 列表）。
    // 放在方法体开头（所有 prefix 之后）执行，才能兜住其他 mod 在 prefix 里往列表里追加的
    // 本端独有 modifier，以及读档恢复出来的旧列表。
    // Generic transpiler snippet: inject at the very start of the target method body
    //   ldarg.2 → call FilterModifiersReadOnly → starg.s 2
    // i.e. overwrite the 3rd parameter (modifiers list) with the filtered list.
    // It must run at the method body start (after all prefixes) to catch local-only modifiers that other mods'
    // prefixes append to the list, as well as old lists restored from saves.
    private static IEnumerable<CodeInstruction> PrependFilterModifiers(IEnumerable<CodeInstruction> instructions, string context)
    {
        List<CodeInstruction> list = instructions.ToList();
        try
        {
            if (_mFilterModifiersReadOnly == null)
            {
                Log.Error($"[{BridgeSession.ModId}] {context} transpiler: FilterModifiersReadOnly lookup failed; skipping");
                return list;
            }
            // 在指令序列开头插入三段 IL：ldarg_2 取第 3 个参数（IReadOnlyList<ModifierModel>），
            // 调过滤方法，再用 starg.s 2 写回该参数槽。starg.s 的操作数类型是 byte 索引。
            // Insert three IL instructions at the start of the sequence: ldarg_2 loads the 3rd parameter (IReadOnlyList<ModifierModel>),
            // call the filter method, then write the result back to that parameter slot with starg.s 2. starg.s takes a byte index operand.
            list.InsertRange(0, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_2),
                new CodeInstruction(OpCodes.Call, _mFilterModifiersReadOnly),
                new CodeInstruction(OpCodes.Starg_S, (byte)2),
            });
            return list;
        }
        catch (Exception e)
        {
            // 转译异常时返回原始指令序列（不注入），避免留下半截 IL 导致游戏方法崩溃。
            // On transpilation exception return the original instruction sequence (no injection), avoiding partial IL that would crash the game method.
            Log.Error($"[{BridgeSession.ModId}] {context} transpiler failed: {e}");
            return instructions;
        }
    }

    // 下面两个内部包装只是把上下文名传给通用注入器，方便日志区分是哪个入口的转译。
    // The two internal wrappers below just pass a context name to the generic injector so logs identify which entry point was transpiled.
    internal static IEnumerable<CodeInstruction> TranspileCreateForNewRun(IEnumerable<CodeInstruction> instructions)
    {
        return PrependFilterModifiers(instructions, "RunState.CreateForNewRun");
    }

    // 读档/共享对局路径同理注入 modifier 过滤。
    // Likewise inject modifier filtering into the load/shared-run path.
    internal static IEnumerable<CodeInstruction> TranspileCreateShared(IEnumerable<CodeInstruction> instructions)
    {
        return PrependFilterModifiers(instructions, "RunState.CreateShared");
    }
}

// ---------------- RunState.CreateForNewRun / CreateShared modifier filtering ----------------

// 目标游戏方法：RunState.CreateForNewRun(players, acts, modifiers, gameMode, bool, int, string)。
// 用完整参数类型列表锁定这个重载（同名重载不止一个，只写方法名会匹配失败/歧义）。
// 打 transpiler：在方法体开头把 modifiers 参数换成过滤后的跨端交集版本。
// Target game method: RunState.CreateForNewRun(players, acts, modifiers, gameMode, bool, int, string).
// Use the full parameter type list to pin this overload (there are multiple overloads with the same name; method name alone fails/ambiguous).
// Apply a transpiler: at the method body start replace the modifiers parameter with the filtered cross-peer intersection version.
[HarmonyPatch(typeof(RunState), nameof(RunState.CreateForNewRun), new Type[]
{
    typeof(IReadOnlyList<Player>),
    typeof(IReadOnlyList<ActModel>),
    typeof(IReadOnlyList<ModifierModel>),
    typeof(GameMode),
    typeof(bool),
    typeof(int),
    typeof(string)
})]
internal static class RunStateCreateForNewRunContentFilterGapPatch
{
    // 转译入口：委托给通用注入器，日志上下文标记为 RunState.CreateForNewRun。
    // Transpiler entry: delegates to the generic injector, with log context tagged as RunState.CreateForNewRun.
    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        return ContentFilterGapPatches.TranspileCreateForNewRun(instructions);
    }
}

// 目标游戏方法：RunState.CreateShared(players, acts, modifiers, gameMode, bool, int,
// RunRngSet, RunOddsSet, RelicGrabBag, int)。这是读档/共享对局路径，非 public 所以用字符串名
// + 完整参数类型列表定位重载；同样用 transpiler 在方法体开头过滤 modifiers。
// Target game method: RunState.CreateShared(players, acts, modifiers, gameMode, bool, int,
// RunRngSet, RunOddsSet, RelicGrabBag, int). This is the load/shared-run path; it is non-public, so use a string name
// + full parameter type list to locate the overload; likewise use a transpiler to filter modifiers at the method body start.
[HarmonyPatch(typeof(RunState), "CreateShared", new Type[]
{
    typeof(IReadOnlyList<Player>),
    typeof(IReadOnlyList<ActModel>),
    typeof(IReadOnlyList<ModifierModel>),
    typeof(GameMode),
    typeof(bool),
    typeof(int),
    typeof(RunRngSet),
    typeof(RunOddsSet),
    typeof(RelicGrabBag),
    typeof(int)
})]
internal static class RunStateCreateSharedContentFilterGapPatch
{
    // 转译入口：委托给通用注入器，日志上下文标记为 RunState.CreateShared。
    // Transpiler entry: delegates to the generic injector, with log context tagged as RunState.CreateShared.
    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        return ContentFilterGapPatches.TranspileCreateShared(instructions);
    }
}

// ---------------- ModelDb missing getters ----------------

// 目标：ModelDb.AllPowers 属性 getter。之前已有的过滤没覆盖这个 getter，
// 这里补 postfix 直接替换 __result 为过滤后的序列（按 ref 写回）。
// Target: ModelDb.AllPowers property getter. Existing filtering did not cover this getter,
// so add a postfix that directly replaces __result with the filtered sequence (written back by ref).
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllPowers), MethodType.Getter)]
internal static class ModelDbAllPowersContentFilterGapPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<PowerModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllPowers postfix failed: {e}");
        }
    }
}

// 目标：ModelDb.Monsters 属性 getter。同样用 postfix 过滤返回的怪物集合，
// 防止本端独有怪物模型进入对端可见的模型列表。
// Target: ModelDb.Monsters property getter. Likewise filter the returned monster collection with a postfix,
// preventing local-only monster models from entering peer-visible model lists.
[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.Monsters), MethodType.Getter)]
internal static class ModelDbMonstersContentFilterGapPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<MonsterModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.Monsters postfix failed: {e}");
        }
    }
}

// ---------------- ActModel.SetSharedAncientSubset defense-in-depth ----------------

// 目标：ActModel.SetSharedAncientSubset(List<AncientEventModel>)。
// 纵深防御：调用方可能传入未经过滤的共享古代事件列表（例如其他 mod 或读档路径），
// prefix 用 ref 参数就地替换成只含跨端允许项的列表。
// Target: ActModel.SetSharedAncientSubset(List<AncientEventModel>).
// Defense in depth: callers may pass an unfiltered shared ancient event list (e.g. other mods or the load path),
// so the prefix replaces the ref parameter in place with a list containing only cross-peer allowed entries.
[HarmonyPatch(typeof(ActModel), nameof(ActModel.SetSharedAncientSubset))]
internal static class ActModelSetSharedAncientSubsetContentFilterGapPatch
{
    [HarmonyPrefix]
    private static void Prefix(ref List<AncientEventModel> sharedAncientSubset)
    {
        try
        {
            // 无列表或无对端时直接放行（单机场景不改数据）。
            // Pass directly when there is no list or no peers (singleplayer does not modify data).
            if (sharedAncientSubset == null || BridgeSession.PeerCount == 0)
            {
                return;
            }
            // 先整体判断：全都允许就不重建列表，避免无意义的分配。
            // Check first as a whole: if all entries are allowed, do not rebuild the list, avoiding needless allocations.
            if (sharedAncientSubset.All(a => a == null || BridgeSession.IsModelAllowed(a)))
            {
                return;
            }
            ContentFilterPatches.LogFirstActivation();
            sharedAncientSubset = sharedAncientSubset
                .Where(a => a == null || BridgeSession.IsModelAllowed(a))
                .ToList();
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ActModel.SetSharedAncientSubset prefix failed: {e}");
        }
    }
}

// ---------------- runtime patching helpers ----------------

// 运行时补丁工具：Attr 补丁只能写死编译期可见的类型，而 ActModel 子类分布在游戏本体、
// BaseLib 和各 mod 里，无法用 [HarmonyPatch] 静态标注，只能在运行时反射枚举后手工 Patch。
// Runtime patch helpers: attribute patches can only hardcode types visible at compile time, while ActModel subclasses live in the base game,
// BaseLib, and mods; they cannot be statically annotated with [HarmonyPatch], so enumerate them via runtime reflection and Patch manually.
public static class ContentFilterGapRuntimePatches
{
    private const string BaseLibAssemblyName = "BaseLib";
    private const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    // 给所有 ActModel 子类的 GetUnlockedAncients(UnlockState) 实装补 postfix。
    // 类型来源有三路，互相兜底：
    //   1. ReflectionHelper.GetSubtypes<ActModel>()：游戏本体子类；
    //   2. ReflectionHelper.GetSubtypesInMods<ActModel>()：各 mod 的子类；
    //   3. ModelDb.AllAbstractModelSubtypes：ModelDb 自己登记的模型子类。
    // 任一路反射失败都只记日志，不影响其余来源。
    // Add a postfix to GetUnlockedAncients(UnlockState) implementations on all ActModel subclasses.
    // Types come from three sources that back each other up:
    //   1. ReflectionHelper.GetSubtypes<ActModel>(): base game subclasses;
    //   2. ReflectionHelper.GetSubtypesInMods<ActModel>(): mod subclasses;
    //   3. ModelDb.AllAbstractModelSubtypes: model subclasses registered by ModelDb itself.
    // If any source fails reflection, only log it; the other sources are unaffected.
    internal static void PatchActGetUnlockedAncients(Harmony harmony)
    {
        var types = new HashSet<Type>();
        try
        {
            foreach (Type t in ReflectionHelper.GetSubtypes<ActModel>())
            {
                types.Add(t);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] ContentFilterGapPatches: GetSubtypes<ActModel> failed: {e}");
        }
        try
        {
            foreach (Type t in ReflectionHelper.GetSubtypesInMods<ActModel>())
            {
                types.Add(t);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] ContentFilterGapPatches: GetSubtypesInMods<ActModel> failed: {e}");
        }
        try
        {
            foreach (Type t in ModelDb.AllAbstractModelSubtypes)
            {
                // 第三路来自 ModelDb 的类型表，可能是抽象类/接口/无关类型，逐个筛成具体 ActModel 子类。
                // The third source is ModelDb's type table; entries may be abstract/interface/unrelated types, so filter each down to concrete ActModel subclasses.
                try
                {
                    if (t != null && !t.IsAbstract && !t.IsInterface && typeof(ActModel).IsAssignableFrom(t))
                    {
                        types.Add(t);
                    }
                }
                catch
                {
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] ContentFilterGapPatches: ModelDb.AllAbstractModelSubtypes scan failed: {e}");
        }

        MethodInfo? postfix = AccessTools.Method(typeof(ContentFilterGapRuntimePatches), nameof(GetUnlockedAncientsPostfix));
        if (postfix == null)
        {
            Log.Error($"[{BridgeSession.ModId}] ContentFilterGapPatches: GetUnlockedAncientsPostfix lookup failed");
            return;
        }
        var patched = new HashSet<MethodInfo>();
        int ok = 0;
        int failed = 0;
        foreach (Type type in types)
        {
            try
            {
                // 只补该子类自己 override 声明的方法（DeclaringType == type）：继承来的基类实现
                // 会在基类那条被补到，这里跳过避免重复给同一方法叠多个 postfix。
                // patched 集合做去重；抽象方法没有方法体也不能补。
                // Only patch the method declared by this subclass itself (DeclaringType == type): inherited base implementations
                // will be patched under their base type, so skip them here to avoid stacking multiple postfixes on the same method.
                // The patched set deduplicates; abstract methods have no body and cannot be patched.
                MethodInfo? mi = AccessTools.Method(type, "GetUnlockedAncients", new Type[] { typeof(UnlockState) });
                if (mi == null || mi.IsAbstract || mi.DeclaringType != type || !patched.Add(mi))
                {
                    continue;
                }
                harmony.Patch(mi, postfix: new HarmonyMethod(postfix));
                ok++;
            }
            catch (Exception e)
            {
                failed++;
                Log.Warn($"[{BridgeSession.ModId}] ContentFilterGapPatches: failed patching {type.FullName}.GetUnlockedAncients: {e}");
            }
        }
        // BaseLib custom acts inherit GetUnlockedAncients from abstract CustomActModel;
        // patch that declared virtual implementation too.
        // 中文：BaseLib 的自定义幕子类通常不 override，而是直接继承 CustomActModel 的虚实现，
        // 所以还要反射找到 BaseLib 程序集里的这个声明方法单独补一次；BaseLib 不存在时忽略。
        // EN: BaseLib custom act subclasses usually do not override; they inherit CustomActModel's virtual implementation directly,
        // so also reflect to find this declaring method in the BaseLib assembly and patch it separately; ignore if BaseLib is absent.
        try
        {
            Assembly? baseLib = FindBaseLibAssembly();
            Type? customActType = baseLib?.GetType("BaseLib.Abstracts.CustomActModel");
            if (customActType != null)
            {
                MethodInfo? cmi = AccessTools.DeclaredMethod(customActType, "GetUnlockedAncients", new Type[] { typeof(UnlockState) });
                if (cmi != null && !cmi.IsAbstract && patched.Add(cmi))
                {
                    harmony.Patch(cmi, postfix: new HarmonyMethod(postfix));
                    ok++;
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] ContentFilterGapPatches: patching BaseLib CustomActModel.GetUnlockedAncients failed: {e}");
        }
        Log.Info($"[{BridgeSession.ModId}] ContentFilterGapPatches: patched GetUnlockedAncients on {ok} method(s), {failed} failed");
    }

    // 运行时补的 postfix：统一按跨端允许集合过滤古代事件返回值；异常时保留原结果。
    // Runtime-added postfix: filter the returned ancient events uniformly by the cross-peer allow set; keep the original result on exception.
    private static void GetUnlockedAncientsPostfix(ref IEnumerable<AncientEventModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter<AncientEventModel>(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ActModel.GetUnlockedAncients postfix failed: {e}");
        }
    }

    // 按简单程序集名在已加载程序集里找 BaseLib；BaseLib 是可选依赖，找不到返回 null，
    // 各调用方据此跳过而非报错。遍历时对单个程序集取名字失败做容错。
    // Find BaseLib among loaded assemblies by simple assembly name; BaseLib is an optional dependency, return null if not found,
    // and callers skip rather than error. Tolerate failures when getting the name of a single assembly during enumeration.
    internal static Assembly? FindBaseLibAssembly()
    {
        try
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    if (asm != null && asm.GetName().Name == BaseLibAssemblyName)
                    {
                        return asm;
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        return null;
    }

    // BaseLib 可选：找到 BaseLib.Abstracts.ModelDbPatches 后，给它三个返回 modifier 列表的
    // 静态方法补 postfix（BaseLib 自己维护的 Good/Bad/MutuallyExclusive 列表也要按跨端允许集合过滤）。
    // BaseLib optional: after finding BaseLib.Abstracts.ModelDbPatches, add postfixes to its three static methods
    // returning modifier lists (BaseLib's own Good/Bad/MutuallyExclusive lists must also be filtered by the cross-peer allow set).
    internal static void PatchBaseLibModelDbPatches(Harmony harmony)
    {
        Assembly? asm = FindBaseLibAssembly();
        if (asm == null)
        {
            return;
        }
        Type? type = asm.GetType("BaseLib.Abstracts.ModelDbPatches");
        if (type == null)
        {
            return;
        }

        TryPatchBaseLibPostfix(harmony, type, "GoodModifiers", nameof(BaseLibGoodModifiersPostfix));
        TryPatchBaseLibPostfix(harmony, type, "BadModifiers", nameof(BaseLibBadModifiersPostfix));
        TryPatchBaseLibPostfix(harmony, type, "MutuallyExclusiveModifiers", nameof(BaseLibMutuallyExclusiveModifiersPostfix));
    }

    // 反射找 BaseLib 里的静态方法（含非 public）并按名字匹配，再查自己的 postfix 方法打补丁。
    // 这些都只在运行时存在，所以用字符串方法名 + AccessTools 反射，找不到只记日志不抛异常。
    // Reflectively find a static method in BaseLib (including non-public) matching by name, then look up our own postfix method and patch.
    // These only exist at runtime, so use a string method name + AccessTools reflection; if not found, log only without throwing.
    private static void TryPatchBaseLibPostfix(Harmony harmony, Type baseLibPatchesType, string methodName, string ourPostfixName)
    {
        try
        {
            MethodInfo? target = null;
            foreach (MethodInfo m in baseLibPatchesType.GetMethods(StaticAny))
            {
                if (m.Name == methodName)
                {
                    target = m;
                    break;
                }
            }
            if (target == null)
            {
                Log.Warn($"[{BridgeSession.ModId}] ContentFilterGapPatches: BaseLib.ModelDbPatches.{methodName} not found");
                return;
            }
            MethodInfo? postfix = AccessTools.Method(typeof(ContentFilterGapRuntimePatches), ourPostfixName);
            if (postfix == null)
            {
                Log.Error($"[{BridgeSession.ModId}] ContentFilterGapPatches: postfix {ourPostfixName} lookup failed");
                return;
            }
            harmony.Patch(target, postfix: new HarmonyMethod(postfix));
            Log.Info($"[{BridgeSession.ModId}] ContentFilterGapPatches: patched BaseLib.ModelDbPatches.{methodName}");
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] ContentFilterGapPatches: failed patching BaseLib.ModelDbPatches.{methodName}: {e}");
        }
    }

    // 以下两个 postfix 对应 BaseLib.ModelDbPatches.GoodModifiers / BadModifiers：
    // 用统一列表过滤逻辑替换返回值（无对端或无变化时原样返回）。
    // The two postfixes below correspond to BaseLib.ModelDbPatches.GoodModifiers / BadModifiers:
    // replace the return value via the shared list filter logic (return unchanged when no peers or no change).
    private static void BaseLibGoodModifiersPostfix(ref IReadOnlyList<ModifierModel> __result)
    {
        try
        {
            __result = FilterModifierList(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] BaseLib.GoodModifiers postfix failed: {e}");
        }
    }

    private static void BaseLibBadModifiersPostfix(ref IReadOnlyList<ModifierModel> __result)
    {
        try
        {
            __result = FilterModifierList(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] BaseLib.BadModifiers postfix failed: {e}");
        }
    }

    // 对应 BaseLib.ModelDbPatches.MutuallyExclusiveModifiers：返回的是"互斥 modifier 分组"
    // 集合的列表。先只读扫描一遍判断是否有需要剔除的项，通常没变化时零分配直接返回；
    // 确实有剔除时重建每个分组：只保留跨端允许项，分组被剔空则整组丢弃。
    // Corresponds to BaseLib.ModelDbPatches.MutuallyExclusiveModifiers: returns a list of "mutually exclusive modifier group"
    // sets. First do a read-only scan to see whether anything needs removal; usually unchanged so return with zero allocation;
    // if removal is needed, rebuild each group: keep only cross-peer allowed entries, discard a group if emptied.
    private static void BaseLibMutuallyExclusiveModifiersPostfix(ref IReadOnlyList<IReadOnlySet<ModifierModel>> __result)
    {
        try
        {
            if (__result == null || BridgeSession.PeerCount == 0)
            {
                return;
            }
            // 第一遍只检测：发现 null 分组或任一不允许的 modifier 就标记需要重建。
            // （null 分组也视为需重建，重建时会被丢弃。）
            // First pass only detects: set rebuild-needed if a null group or any disallowed modifier is found.
            // (A null group also counts as needing rebuild and is dropped during rebuild.)
            bool anyRemoved = false;
            foreach (IReadOnlySet<ModifierModel>? set in __result)
            {
                if (set == null)
                {
                    anyRemoved = true;
                    break;
                }
                foreach (ModifierModel? m in set)
                {
                    if (m != null && !BridgeSession.IsModelAllowed(m))
                    {
                        anyRemoved = true;
                        break;
                    }
                }
                if (anyRemoved)
                {
                    break;
                }
            }
            if (!anyRemoved)
            {
                return;
            }
            ContentFilterPatches.LogFirstActivation();
            // 第二遍重建：逐组过滤，保留组内顺序不保证（HashSet），空组不加入结果。
            // Second pass rebuilds: filter group by group; intra-group order is not guaranteed (HashSet); empty groups are omitted.
            var filtered = new List<IReadOnlySet<ModifierModel>>(__result.Count);
            foreach (IReadOnlySet<ModifierModel>? set in __result)
            {
                if (set == null)
                {
                    continue;
                }
                var allowed = new HashSet<ModifierModel>();
                foreach (ModifierModel? m in set)
                {
                    if (m != null && BridgeSession.IsModelAllowed(m))
                    {
                        allowed.Add(m);
                    }
                }
                if (allowed.Count > 0)
                {
                    filtered.Add(allowed);
                }
            }
            __result = filtered;
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] BaseLib.MutuallyExclusiveModifiers postfix failed: {e}");
        }
    }

    // modifier 列表过滤辅助：无对端/null 直接返回；先检测是否真有不允许项，
    // 没有就不重建列表（避免无谓分配和改变原有列表实例），有才过滤生成新列表。
    // Modifier list filter helper: return directly when no peers/null; first check whether any disallowed entries exist,
    // if none do not rebuild (avoid needless allocation and changing original list instance), otherwise filter into a new list.
    private static IReadOnlyList<ModifierModel> FilterModifierList(IReadOnlyList<ModifierModel>? result)
    {
        if (result == null || BridgeSession.PeerCount == 0)
        {
            return result!;
        }
        bool anyRemoved = false;
        foreach (ModifierModel? m in result)
        {
            if (m != null && !BridgeSession.IsModelAllowed(m))
            {
                anyRemoved = true;
                break;
            }
        }
        if (!anyRemoved)
        {
            return result;
        }
        ContentFilterPatches.LogFirstActivation();
        return result.Where(m => m == null || BridgeSession.IsModelAllowed(m)).ToList();
    }
}

// ---------------- ModHelper one-sided hook subscribers ----------------

// ModHelper 的 hook 订阅者过滤器。BaseLib 的 ModHelper 用私有静态列表
// `_runHookSubscribers` / `_combatHookSubscribers` 保存各 mod 注册的 hook 订阅者，
// 遍历时会全部回调。联机时如果只有本端装了某个 mod，它的 hook 在对端并不存在，
// 继续触发会让两端状态分叉，所以要在遍历前把"声明类型不在跨端允许集合里"的订阅者剪掉。
// 实现要点：用快照记住历史上见过的全部订阅者（过滤后 live 列表会变短，之后可能又需要
// 按新对端集合恢复），再与 live 列表比对，只有成员变化时才原地重建 live（保持列表实例不变）。
// Hook subscriber filter for ModHelper. BaseLib's ModHelper keeps per-mod hook subscribers in private static lists
// `_runHookSubscribers` / `_combatHookSubscribers`, and invokes all of them during iteration.
// In multiplayer, if only the local side has a mod, its hooks do not exist on the peer, and continuing
// to fire them would desync the two sides, so before iteration prune subscribers whose "declaring type is not in the cross-peer allow set".
// Implementation notes: use snapshots to remember all subscribers ever seen (the live list shrinks after filtering and may later need
// restoring for a new peer set), then compare with the live list and rebuild live in place only when membership changes (keeping the list instance unchanged).
internal static class ModHelperHookSubscriberFilter
{
    // 反射标志：BaseLib 这些成员都是私有的，必须带 NonPublic 才能取到。
    // Reflection flags: these BaseLib members are private, so NonPublic is required to retrieve them.
    private const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    // 全局锁：Apply 可能被游戏主线程遍历和联机回调并发触发，保护快照与 live 列表改写。
    // Global lock: Apply may be triggered concurrently by main-thread iteration and multiplayer callbacks; protects snapshot and live-list rewrites.
    private static readonly object _lock = new();
    // 快照字典（key = "run"/"combat"）：保存见过的所有订阅者对象引用，作为过滤与恢复的基准。
    // Snapshot dictionary (key = "run"/"combat"): stores references to all subscriber objects ever seen, as the baseline for filtering and restoration.
    private static readonly Dictionary<string, List<object>> _snapshots = new(StringComparer.Ordinal);

    // 反射拿 ModHelper 的两个私有静态订阅者列表字段；BaseLib 版本变化导致字段改名时为 null，
    // 后续 FilterField 会安全跳过（fail-open，不崩游戏）。
    // Reflect the two private static subscriber list fields of ModHelper; null if a BaseLib version change renames them,
    // and FilterField safely skips them (fail-open, no game crash).
    private static readonly FieldInfo? _fRunHookSubscribers =
        typeof(ModHelper).GetField("_runHookSubscribers", StaticAny);
    private static readonly FieldInfo? _fCombatHookSubscribers =
        typeof(ModHelper).GetField("_combatHookSubscribers", StaticAny);

    // 在锁内依次过滤 run / combat 两个 hook 订阅者列表。
    // Filter the run / combat hook subscriber lists in order while holding the lock.
    internal static void Apply()
    {
        lock (_lock)
        {
            FilterField("run", _fRunHookSubscribers);
            FilterField("combat", _fCombatHookSubscribers);
        }
    }

    // 过滤单个订阅者列表字段。流程：
    //  1. 把 live 里新出现的对象按引用并入快照（快照只增不减，用于跨对端变化恢复）；
    //  2. 基于快照计算 desired = 允许的订阅者（按声明类型过滤）；
    //  3. 与 live 做按序引用比较，完全一致就跳过（避免无谓改写触发副作用）；
    //  4. 不一致则原地 Clear + Add 重建，不替换 BaseLib 持有的列表实例。
    // Filter a single subscriber list field. Steps:
    //  1. Merge newly seen objects from live into the snapshot by reference (snapshot only grows, used to restore across peer changes);
    //  2. Compute desired = allowed subscribers from the snapshot (filter by declaring type);
    //  3. Compare with live by reference in order; skip if identical (avoid needless rewrites causing side effects);
    //  4. If different, rebuild in place with Clear + Add, without replacing the list instance held by BaseLib.
    private static void FilterField(string key, FieldInfo? field)
    {
        try
        {
            if (field == null)
            {
                return;
            }
            if (field.GetValue(null) is not IList live)
            {
                return;
            }
            // 规则：快照保存"原始全集"，过滤总是从快照推导，这样对端集合扩大时可以恢复被剪掉的项。
            // Rule: the snapshot keeps the "original full set", and filtering always derives from the snapshot, so pruned entries can be restored when the peer set expands.
            if (!_snapshots.TryGetValue(key, out List<object>? snapshot))
            {
                snapshot = new List<object>();
                _snapshots[key] = snapshot;
            }
            // 把 live 中尚未记录的对象按引用并入快照；按引用比较防止值相等的不同订阅者被误判为同一个。
            // Merge objects in live not yet recorded into the snapshot by reference; reference comparison prevents distinct subscribers with equal values from being mistaken as the same.
            foreach (object? item in live)
            {
                if (item == null)
                {
                    continue;
                }
                if (!snapshot.Any(x => ReferenceEquals(x, item)))
                {
                    snapshot.Add(item);
                }
            }

            var desired = new List<object>(snapshot.Count);
            int pruned = 0;
            foreach (object item in snapshot)
            {
                if (IsAllowedSubscriber(item))
                {
                    desired.Add(item);
                }
                else
                {
                    pruned++;
                }
            }
            // 成员与顺序都一致就不动 live，避免每帧遍历都改写列表。
            // If membership and order match, leave live untouched to avoid rewriting the list every frame iteration.
            if (SameMembership(live, desired))
            {
                return;
            }
            // 原地重建：BaseLib 可能缓存了该 IList 引用，因此只改内容不换实例。
            // Rebuild in place: BaseLib may cache this IList reference, so change contents only, not the instance.
            live.Clear();
            foreach (object item in desired)
            {
                live.Add(item);
            }
            Log.Info($"[{BridgeSession.ModId}] ModHelper {key} hook subscribers: kept={desired.Count} pruned={pruned}");
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] ModHelper {key} hook subscriber filtering failed: {e}");
        }
    }

    // 判断订阅者是否来自跨端允许的 mod：BaseLib 的订阅者包装对象里有私有字段 del（Delegate），
    // 反射取到委托后看其 Method.DeclaringType 是否被 BridgeSession.IsTypeAllowed 允许。
    // 若包装结构不符合预期（字段/委托取不到）或反射抛异常，一律返回 true（fail-open，宁可漏剪也不误杀）。
    // Decide whether a subscriber comes from a cross-peer allowed mod: BaseLib's subscriber wrapper has private field del (Delegate);
    // after reflecting the delegate, check whether its Method.DeclaringType is allowed by BridgeSession.IsTypeAllowed.
    // If the wrapper shape is unexpected (field/delegate unavailable) or reflection throws, always return true (fail-open: prefer missing a prune over a false positive).
    private static bool IsAllowedSubscriber(object item)
    {
        try
        {
            FieldInfo? delField = item.GetType().GetField("del", InstanceAny);
            if (delField == null)
            {
                return true;
            }
            Delegate? d = delField.GetValue(item) as Delegate;
            if (d == null)
            {
                return true;
            }
            return BridgeSession.IsTypeAllowed(d.Method?.DeclaringType);
        }
        catch
        {
            return true;
        }
    }

    // 按顺序逐项比较引用是否一致（hook 回调顺序可能有语义，顺序不同也要重写）。
    // Compare references item by item in order (hook callback order may be semantically meaningful; rewrite if order differs).
    private static bool SameMembership(IList live, List<object> desired)
    {
        if (live.Count != desired.Count)
        {
            return false;
        }
        for (int i = 0; i < desired.Count; i++)
        {
            if (!ReferenceEquals(live[i], desired[i]))
            {
                return false;
            }
        }
        return true;
    }
}

// 目标：ModHelper.IterateAllRunStateSubscribers。BaseLib 在每次遍历 run hook 订阅者前
// 先走这个 prefix，让最新注册的订阅者也被过滤；无对端时直接跳过以节省开销。
// 不依赖 EnsureInitialized 的时机，按需懒过滤。
// Target: ModHelper.IterateAllRunStateSubscribers. BaseLib goes through this prefix before each iteration of run hook subscribers,
// so newly registered subscribers are also filtered; skip directly when no peers to save overhead.
// Independent of EnsureInitialized timing; lazy filtering on demand.
[HarmonyPatch(typeof(ModHelper), nameof(ModHelper.IterateAllRunStateSubscribers))]
internal static class ModHelperRunSubscribersContentFilterGapPatch
{
    [HarmonyPrefix]
    private static void Prefix()
    {
        try
        {
            if (BridgeSession.PeerCount == 0)
            {
                return;
            }
            ModHelperHookSubscriberFilter.Apply();
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModHelper.IterateAllRunStateSubscribers prefix failed: {e}");
        }
    }
}

// 目标：ModHelper.IterateAllCombatStateSubscribers。同理，在遍历 combat hook 订阅者前
// 懒触发一次过滤，无对端时直接返回。
// Target: ModHelper.IterateAllCombatStateSubscribers. Likewise, lazily trigger filtering before iterating combat hook subscribers;
// return directly when no peers.
[HarmonyPatch(typeof(ModHelper), nameof(ModHelper.IterateAllCombatStateSubscribers))]
internal static class ModHelperCombatSubscribersContentFilterGapPatch
{
    [HarmonyPrefix]
    private static void Prefix()
    {
        try
        {
            if (BridgeSession.PeerCount == 0)
            {
                return;
            }
            ModHelperHookSubscriberFilter.Apply();
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModHelper.IterateAllCombatStateSubscribers prefix failed: {e}");
        }
    }
}
