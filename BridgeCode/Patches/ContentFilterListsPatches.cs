using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Modifiers;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;

// 文件职责：联机时各 peer 的 mod 集合可能不同，ContentFilterPatches 主要拦截 ModelDb/内容池 getter，
// 但 BaseLib 的自定义内容列表、ModHelper 的待加入内容字典以及 StartRunLobby 保存的 modifier 列表
// 不在那些 getter 覆盖范围内。本文件在会话可用性变化时按 peer 交集就地过滤这些列表，并在开始 run 时过滤 modifier。
// File responsibility: mod sets can differ across peers in multiplayer; ContentFilterPatches mainly intercepts ModelDb/content pool getters,
// but BaseLib's custom content lists, ModHelper's pending-content dictionary, and the modifier list stored in StartRunLobby
// are outside those getters' coverage. This file filters those lists in place by peer intersection when session availability changes, and filters modifiers when starting a run.
namespace Sts2CompatBridge.Patches;

/// <summary>
/// 维护 BaseLib/ModHelper/Modifier 等散落内容列表的跨 peer 交集过滤：保留引用快照以支持恢复，
/// 通过 Harmony transpiler/postfix 在联机开始 run 及 modifier 变更路径上剔除不兼容项。
/// EN: Maintains cross-peer intersection filtering for scattered content lists (BaseLib/ModHelper/Modifier): keeps reference snapshots for restoration,
/// and removes incompatible entries on multiplayer run-start and modifier-change paths via Harmony transpilers/postfixes.
/// </summary>
public static class ContentFilterLists
{
    // BaseLib 是可选依赖：按程序集名反射查找，未安装时整段 BaseLib 列表过滤自动跳过，不形成强依赖。
    // BaseLib is an optional dependency: found by reflection on assembly name; if not installed, the whole BaseLib list filtering section is automatically skipped, with no hard dependency.
    private const string BaseLibAssemblyName = "BaseLib";
    // BaseLib/ModHelper 的静态字段可能非公有，统一用 StaticAny 同时查找公有与非公有静态字段。
    // BaseLib/ModHelper static fields may be non-public; use StaticAny to search both public and non-public static fields uniformly.
    private const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    // 串行化初始化/可用性变化回调中的列表过滤，避免并发修改快照和 live 列表。
    // Serialize list filtering in initialization/availability-change callbacks to avoid concurrent modification of snapshots and live lists.
    private static readonly object _lock = new();
    // 用原子标志保证 EnsureInitialized 只执行一次。
    // Use an atomic flag to ensure EnsureInitialized runs only once.
    private static int _initialized;

    // 每个被过滤列表的历史条目快照（按引用）：过滤只是隐藏不允许项，后续 peer/mod 集合变化时可从这里恢复。
    // key 用 Ordinal 精确比较，避免不同列表名称大小写混淆。
    // Historical entry snapshot for each filtered list (by reference): filtering only hides disallowed entries, which can be restored from here when the peer/mod set changes later.
    // Keys use Ordinal exact comparison to avoid case confusion between different list names.
    private static readonly Dictionary<string, List<object>> _snapshots = new(StringComparer.Ordinal);

    // 缓存 StartRunLobby 私有字段 _modifiers 的反射句柄，供直接清理 lobby 保存的 modifier 列表。
    // Cache the reflection handle for StartRunLobby's private field _modifiers, for directly cleaning the modifier list stored by the lobby.
    private static readonly FieldInfo? _fLobbyModifiers = AccessTools.Field(typeof(StartRunLobby), "_modifiers");
    // 缓存 ModHelper 静态字典字段的反射句柄；字段不存在时保持 null，调用处会安全跳过。
    // Cache the reflection handle for ModHelper's static dictionary field; remains null if the field is absent, and callers safely skip it.
    private static readonly FieldInfo? _fModHelperPools = typeof(ModHelper).GetField("_moddedContentForPools", StaticAny);

    // 缓存 transpiler 要注入调用的 FilterModifiers 方法句柄，供两个 BeginRun 补丁复用。
    // Cache the FilterModifiers method handle injected by the transpiler, reused by both BeginRun patches.
    private static readonly MethodInfo? _mFilterModifiers = AccessTools.Method(typeof(ContentFilterLists), nameof(FilterModifiers));

    // 幂等初始化入口：只订阅一次会话可用性事件，并立刻应用一次现有列表过滤。
    // Idempotent initialization entry: subscribe to session availability events once, and immediately apply current list filtering once.
    public static void EnsureInitialized()
    {
        // 原子 CAS 保证重复/并发调用只执行一次初始化逻辑。
        // Atomic CAS ensures repeated/concurrent calls execute initialization logic only once.
        if (Interlocked.Exchange(ref _initialized, 1) != 0)
        {
            return;
        }
        try
        {
            // 订阅会话可用性变化：peer 数量或 mod 交集变化时重新过滤，及时恢复/隐藏条目。
            // Subscribe to session availability changes: re-filter when peer count or mod intersection changes, promptly restoring/hiding entries.
            BridgeSession.AvailabilityChanged += OnAvailabilityChanged;
        }
        catch (Exception e)
        {
            Log.Error($"[{BridgeSession.ModId}] ContentFilterLists failed to subscribe AvailabilityChanged: {e}");
        }
        // 初始化时立即同步应用一次，清掉初始化前已注册但不在当前 peer 交集内的内容。
        // Apply synchronously once at initialization to clear content registered before init but outside the current peer intersection.
        ApplyContentFilters();
    }

    // 会话可用性变化回调：重新应用过滤；异常只记警告，避免事件回调中断网络会话逻辑。
    // Session availability-change callback: re-apply filtering; log only a warning on exception to avoid interrupting network session logic from the event callback.
    private static void OnAvailabilityChanged()
    {
        try
        {
            ApplyContentFilters();
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] ContentFilterLists.ApplyContentFilters failed: {e}");
        }
    }

    // 在同一把锁内依次过滤 BaseLib 列表和 ModHelper 池内容，避免与回调或其他调用并发。
    // Filter BaseLib lists and ModHelper pool contents sequentially under the same lock to avoid concurrency with callbacks or other calls.
    private static void ApplyContentFilters()
    {
        lock (_lock)
        {
            // 先处理 BaseLib 的自定义内容静态列表（BaseLib 未安装时内部直接返回）。
            // First handle BaseLib's custom content static lists (returns internally if BaseLib is not installed).
            ApplyBaseLibLists();
            // 再处理 ModHelper 记录的“待加入各内容池”的模型类型列表。
            // Then handle the model type lists recorded by ModHelper for "pending addition to each content pool".
            ApplyModHelperPools();
        }
    }

    // ---------------- BaseLib custom content lists ----------------

    // 在已加载程序集中按简单名称查找可选的 BaseLib 程序集；任何元数据异常都吞掉并继续查找。
    // Find the optional BaseLib assembly by simple name among loaded assemblies; swallow any metadata exception and continue searching.
    private static Assembly? FindBaseLibAssembly()
    {
        try
        {
            // 遍历 AppDomain 当前已加载程序集；不主动 Load，避免因探测可选依赖引入额外副作用。
            // Iterate currently loaded AppDomain assemblies; do not actively Load, avoiding extra side effects from probing an optional dependency.
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    // 只按程序集简单名称精确匹配 BaseLib，避免依赖强名称/版本号差异。
                    // Match BaseLib only by exact simple assembly name, avoiding reliance on strong name/version differences.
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

    private static void ApplyBaseLibLists()
    {
        try
        {
            Assembly? asm = FindBaseLibAssembly();
            // BaseLib 未加载（未安装或尚未载入）时直接跳过，所有反射过滤保持零副作用。
            // Skip directly when BaseLib is not loaded (not installed or not yet loaded); all reflection filtering stays side-effect-free.
            if (asm == null)
            {
                return;
            }

            // 反射按全名解析 BaseLib 内部类型，不直接引用 BaseLib 以免编译期强依赖。
            // Resolve BaseLib internal types by full name via reflection; do not reference BaseLib directly to avoid a compile-time hard dependency.
            Type? dictType = asm.GetType("BaseLib.Patches.Content.CustomContentDictionary");
            if (dictType != null)
            {
                // 逐项过滤 BaseLib 自定义内容字典中的角色/遭遇/远古/事件/章节列表；类型不存在时跳过整块。
                // Filter the character/encounter/ancient/event/act lists in BaseLib's custom content dictionary one by one; skip the whole block if the type is absent.
                FilterStaticListField(dictType, "CustomCharacters");
                FilterStaticListField(dictType, "CustomEncounters");
                FilterStaticListField(dictType, "CustomAncients");
                FilterStaticListField(dictType, "ActCustomEvents");
                FilterStaticListField(dictType, "SharedCustomEvents");
                FilterStaticListField(dictType, "CustomActs");
            }

            // 三个 Pool 补丁类的自定义池列表字段名大小写不一致，因此分别按实际字段名反射过滤。
            // The three Pool patch classes use inconsistent casing for custom pool list field names, so reflect and filter each by its actual field name.
            FilterStaticListField(asm, "BaseLib.Patches.Content.ModelDbSharedCardPoolsPatch", "CustomSharedPools");
            FilterStaticListField(asm, "BaseLib.Patches.Content.ModelDbSharedRelicPoolsPatch", "customSharedPools");
            FilterStaticListField(asm, "BaseLib.Patches.Content.ModelDbSharedPotionPoolsPatch", "customSharedPools");
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] ContentFilterLists BaseLib list filtering failed: {e}");
        }
    }

    // 先按类型全名解析 BaseLib 内部类型再委托过滤；解析失败只记警告，兼容 BaseLib 版本变化。
    // Resolve the BaseLib internal type by full type name first, then delegate filtering; log only a warning on resolution failure to tolerate BaseLib version changes.
    private static void FilterStaticListField(Assembly asm, string typeFullName, string fieldName)
    {
        try
        {
            Type? type = asm.GetType(typeFullName);
            if (type == null)
            {
                return;
            }
            FilterStaticListField(type, fieldName);
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] ContentFilterLists: failed resolving {typeFullName}.{fieldName}: {e}");
        }
    }

    // 反射定位静态字段并读取其可变 IList，按快照就地过滤。
    // Reflectively locate the static field and read its mutable IList, filtering in place via snapshot.
    private static void FilterStaticListField(Type type, string fieldName)
    {
        try
        {
            // 字段缺失只告警不抛异常，允许 BaseLib 不同版本字段改名或移除。
            // A missing field logs a warning without throwing, allowing fields to be renamed or removed across BaseLib versions.
            FieldInfo? field = type.GetField(fieldName, StaticAny);
            if (field == null)
            {
                Log.Warn($"[{BridgeSession.ModId}] ContentFilterLists: field {type.FullName}.{fieldName} not found");
                return;
            }
            // 仅处理实现 IList 的可变列表；字段值为 null 或其他类型时直接跳过。
            // Handle only mutable lists implementing IList; skip directly if the field value is null or another type.
            if (field.GetValue(null) is not IList live)
            {
                return;
            }
            // 用“类型全名.字段名”作为快照键，确保不同容器中的同名列表互不干扰。
            // Use "type full name.field name" as the snapshot key, ensuring same-named lists in different containers do not interfere.
            string key = type.FullName + "." + fieldName;
            FilterListInPlace(key, live, IsAllowedEntry);
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] ContentFilterLists: failed filtering {type.FullName}.{fieldName}: {e}");
        }
    }

    // 按条目运行时类型判断是否位于所有 peer 的 mod 交集内；null 条目视为不允许并被清理。
    // Determine by entry runtime type whether it is within all peers' mod intersection; null entries are treated as disallowed and removed.
    private static bool IsAllowedEntry(object? entry)
    {
        if (entry == null)
        {
            return false;
        }
        return BridgeSession.IsTypeAllowed(entry.GetType());
    }

    // ---------------- ModHelper._moddedContentForPools ----------------

    // 反射读取 ModHelper._moddedContentForPools 字典，过滤每个池记录对象中 modelsToAdd 的类型列表。
    // Reflectively read the ModHelper._moddedContentForPools dictionary and filter the modelsToAdd type list in each pool record object.
    private static void ApplyModHelperPools()
    {
        try
        {
            // 字段句柄缺失或值不是字典（ModHelper/游戏版本变化）时安全跳过。
            // Safely skip if the field handle is missing or the value is not a dictionary (ModHelper/game version change).
            if (_fModHelperPools?.GetValue(null) is not IDictionary dict)
            {
                return;
            }
            // 使用非泛型 IDictionary/DictionaryEntry，兼容 ModHelper 内部可能使用的任意字典类型。
            // Use non-generic IDictionary/DictionaryEntry to be compatible with any dictionary type ModHelper may use internally.
            foreach (DictionaryEntry entry in dict)
            {
                try
                {
                    object? content = entry.Value;
                    if (content == null)
                    {
                        continue;
                    }
                    // 反射实例字段 modelsToAdd：ModHelper 用它保存待加入指定池的模型类型列表。
                    // Reflect instance field modelsToAdd: ModHelper uses it to store the model type list pending addition to the specified pool.
                    FieldInfo? modelsField = content.GetType().GetField("modelsToAdd", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    // 字段不存在或值不是 IList 时跳过该池，不影响其他池的过滤。
                    // Skip this pool if the field is absent or its value is not an IList, without affecting filtering of other pools.
                    if (modelsField?.GetValue(content) is not IList models)
                    {
                        continue;
                    }
                    // 字典 key 转字符串仅用于快照标识与日志；空 key 用占位符避免键冲突或 NullReference。
                    // Converting the dictionary key to a string is only for snapshot identity and logging; null keys use a placeholder to avoid key collisions or NullReference.
                    string poolKey = entry.Key?.ToString() ?? "<null>";
                    // modelsToAdd 中存的是 Type 对象，因此直接按类型是否被所有 peer 允许过滤。
                    // modelsToAdd stores Type objects, so filter directly by whether the type is allowed by all peers.
                    FilterListInPlace(
                        "ModHelper." + poolKey,
                        models,
                        o => o is Type t && BridgeSession.IsTypeAllowed(t));
                }
                catch (Exception e)
                {
                    Log.Warn($"[{BridgeSession.ModId}] ContentFilterLists: failed filtering ModHelper pool entry: {e}");
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] ContentFilterLists ModHelper pool filtering failed: {e}");
        }
    }

    // ---------------- shared list rewrite ----------------

    // 统一的“快照 + 就地重写”过滤：先合并 live 新增条目，再按当前允许规则重建列表内容。
    // Unified "snapshot + in-place rewrite" filter: first merge newly added live entries, then rebuild list contents by the current allow rule.
    private static void FilterListInPlace(string key, IList live, Func<object?, bool> isAllowed)
    {
        // 首次见到该列表时建立快照；之后即使条目被隐藏也会留在快照中，以便条件变化后恢复。
        // Create a snapshot when first seeing this list; entries stay in the snapshot even after being hidden, for restoration when conditions change.
        if (!_snapshots.TryGetValue(key, out List<object>? snapshot))
        {
            snapshot = new List<object>();
            _snapshots[key] = snapshot;
        }

        // 把 live 当前条目并入快照（按引用去重），支持游戏后续动态注册新内容。
        // Merge current live entries into the snapshot (deduplicated by reference), supporting later dynamic content registration by the game.
        foreach (object? item in live)
        {
            // 跳过 null 占位项，避免后续去重与过滤逻辑处理空引用。
            // Skip null placeholder entries so subsequent dedup and filtering logic does not handle null references.
            if (item == null)
            {
                continue;
            }
            // 只按引用去重，保证不同实例不会被误判为同一内容。
            // Deduplicate only by reference, ensuring distinct instances are not mistaken as the same content.
            if (!snapshot.Any(x => ReferenceEquals(x, item)))
            {
                snapshot.Add(item);
            }
        }

        // 依据当前 peer 交集从完整快照计算应保留条目，并保持原有相对顺序以维持确定性。
        // Compute entries to keep from the full snapshot based on the current peer intersection, preserving original relative order for determinism.
        var desired = new List<object>(snapshot.Count);
        foreach (object item in snapshot)
        {
            if (isAllowed(item))
            {
                desired.Add(item);
            }
        }

        // 成员与顺序都一致时不重写列表，减少分配并避免触发无关监听/迭代器。
        // If membership and order match, do not rewrite the list, reducing allocations and avoiding triggering unrelated listeners/iterators.
        if (SameMembership(live, desired))
        {
            return;
        }

        // 就地清空再重新填充，保留原 IList 引用，让持有该列表引用的游戏代码能看到更新。
        // Clear and refill in place, preserving the original IList reference so game code holding it sees the update.
        live.Clear();
        foreach (object item in desired)
        {
            live.Add(item);
        }
        // 只在列表确实发生变化时记录保留/剔除数量。
        // Log kept/pruned counts only when the list actually changed.
        Log.Info($"[{BridgeSession.ModId}] Content filter {key}: kept={desired.Count} pruned={snapshot.Count - desired.Count}");
    }

    // 按引用逐项比较 live 与期望列表是否完全一致（含顺序）；避免 Equals 误判不同模型实例。
    // Compare live and desired lists item by item by reference for exact equality (including order); avoid Equals mistaking different model instances.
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

    // ---------------- run modifier filtering ----------------

    /// <summary>
    /// Filters modifier lists for cross-peer determinism: drops deprecated modifiers and any
    /// modifier not allowed across connected peers. Singleplayer (no peers) passes through.
    /// </summary>
    // 联机时过滤 run modifier：剔除已弃用项和不在所有 peer mod 交集内的项，并保持原顺序；单机直接透传。
    // In multiplayer, filter run modifiers: drop deprecated entries and entries not in all peers' mod intersection, preserving order; pass through in singleplayer.
    public static List<ModifierModel> FilterModifiers(List<ModifierModel>? modifiers)
    {
        // 单机/无 peer 时保持原有行为：原样返回（null 时返回空列表）。
        // Preserve existing behavior in singleplayer/no peers: return as-is (return an empty list for null).
        if (BridgeSession.PeerCount == 0)
        {
            return modifiers ?? new List<ModifierModel>();
        }
        // 联机模式下 null 输入归一化为空列表，避免调用方空引用。
        // Normalize null input to an empty list in multiplayer to avoid caller null references.
        if (modifiers == null)
        {
            return new List<ModifierModel>();
        }
        // null 项、已弃用 DeprecatedModifier 以及不兼容 mod 的 modifier 一律过滤，防止联机开始 run 时不同端列表不一致。
        // Filter out null entries, deprecated DeprecatedModifier, and modifiers from incompatible mods, preventing mismatched lists across peers when starting a multiplayer run.
        return new List<ModifierModel>(modifiers.Where(m => m != null && m is not DeprecatedModifier && BridgeSession.IsModelAllowed(m)));
    }

    // 直接清理 StartRunLobby 内部已保存的 modifier 列表，覆盖消息处理/设置后残留的不兼容项。
    // Directly clean the modifier list stored in StartRunLobby, covering incompatible entries left after message handling/settings.
    public static void FilterStoredLobbyModifiers(StartRunLobby? lobby)
    {
        try
        {
            // 空 lobby 或单机模式无需处理，避免干扰正常单人设置。
            // Nothing to do for a null lobby or singleplayer, avoiding interference with normal singleplayer setup.
            if (lobby == null || BridgeSession.PeerCount == 0)
            {
                return;
            }
            // 反射访问私有字段 _modifiers；字段句柄缺失或类型变化时安全跳过。
            // Reflectively access private field _modifiers; safely skip if the field handle is missing or its type changed.
            if (_fLobbyModifiers?.GetValue(lobby) is not List<ModifierModel> list)
            {
                return;
            }
            // 记录过滤前数量，仅在实际移除条目时输出日志。
            // Record the count before filtering; log only when entries are actually removed.
            int before = list.Count;
            // 原地 RemoveAll 修改 lobby 持有的列表，后续读取该字段的代码也会看到过滤后的结果。
            // Modify the lobby-held list in place with RemoveAll, so code reading this field later also sees the filtered result.
            list.RemoveAll(m => m == null || m is DeprecatedModifier || !BridgeSession.IsModelAllowed(m));
            // 列表长度变化说明确实移除了条目，记录前后数量便于排查。
            // A length change means entries were actually removed; log before/after counts for troubleshooting.
            if (list.Count != before)
            {
                Log.Info($"[{BridgeSession.ModId}] filtered lobby modifiers: {before} -> {list.Count}");
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] ContentFilterLists.FilterStoredLobbyModifiers failed: {e}");
        }
    }

    // 通用 transpiler 辅助：在目标方法入口插入“把第 2 个参数（索引 2）替换为 FilterModifiers(原值)”的 IL。
    // Generic transpiler helper: inject IL at the target method entry to "replace the 2nd parameter (index 2) with FilterModifiers(original value)".
    private static IEnumerable<CodeInstruction> PrependFilterModifiers(IEnumerable<CodeInstruction> instructions, string context)
    {
        List<CodeInstruction> list = instructions.ToList();
        try
        {
            // 反射句柄缺失则记录错误并返回原 IL，不注入任何可能破坏方法的指令。
            // If the reflection handle is missing, log an error and return the original IL, injecting nothing that could break the method.
            if (_mFilterModifiers == null)
            {
                Log.Error($"[{BridgeSession.ModId}] {context} transpiler: FilterModifiers lookup failed; skipping");
                return list;
            }
            // 注入 Ldarg_2 → Call FilterModifiers → Starg_S 2；要求目标方法是实例方法（arg0 为 this），第 2 个参数为 List<ModifierModel>。
            // 在 BeginRun 主体逻辑读取 modifier 前先过滤，避免不兼容列表参与后续哈希/随机种子计算。
            // Inject Ldarg_2 → Call FilterModifiers → Starg_S 2; requires the target method to be an instance method (arg0 is this) with the 2nd parameter being List<ModifierModel>.
            // Filter before BeginRun body logic reads modifiers, avoiding incompatible lists affecting later hash/random-seed calculations.
            list.InsertRange(0, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_2),
                new CodeInstruction(OpCodes.Call, _mFilterModifiers),
                new CodeInstruction(OpCodes.Starg_S, (byte)2),
            });
            return list;
        }
        // 转译或 IL 重写异常时回退为原始指令序列，保证目标方法仍可正常加载运行。
        // Fall back to the original instruction sequence on transpilation or IL rewrite exception, ensuring the target method still loads and runs normally.
        catch (Exception e)
        {
            Log.Error($"[{BridgeSession.ModId}] {context} transpiler failed: {e}");
            return instructions;
        }
    }

    // Harmony transpiler 入口：在 StartRunLobby.BeginRunForAllPlayers 开头过滤其 modifiers 参数。
    // Harmony transpiler entry: filter the modifiers parameter at the start of StartRunLobby.BeginRunForAllPlayers.
    internal static IEnumerable<CodeInstruction> TranspileBeginRunForAllPlayers(IEnumerable<CodeInstruction> instructions)
    {
        return PrependFilterModifiers(instructions, "BeginRunForAllPlayers");
    }

    // Harmony transpiler 入口：在 StartRunLobby.BeginRunLocally 开头过滤其 modifiers 参数。
    // Harmony transpiler entry: filter the modifiers parameter at the start of StartRunLobby.BeginRunLocally.
    internal static IEnumerable<CodeInstruction> TranspileBeginRunLocally(IEnumerable<CodeInstruction> instructions)
    {
        return PrependFilterModifiers(instructions, "BeginRunLocally");
    }
}

// 补丁目标：StartRunLobby.BeginRunForAllPlayers；Transpiler 在方法入口注入 FilterModifiers，
// 过滤联机开始新 run 时使用的 modifier 列表，使各端参与生成的内容一致。
// Patch target: StartRunLobby.BeginRunForAllPlayers; the transpiler injects FilterModifiers at method entry
// to filter the modifier list used when starting a new multiplayer run, making content used for generation consistent across peers.
[HarmonyPatch(typeof(StartRunLobby), "BeginRunForAllPlayers")]
internal static class StartRunLobbyBeginRunForAllPlayersContentFilterPatch
{
    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        return ContentFilterLists.TranspileBeginRunForAllPlayers(instructions);
    }
}

// 补丁目标：StartRunLobby.BeginRunLocally；Transpiler 在本地开始 run 前过滤 modifier 参数，保持与联机端一致。
// Patch target: StartRunLobby.BeginRunLocally; the transpiler filters the modifier parameter before starting a local run, keeping it consistent with multiplayer peers.
[HarmonyPatch(typeof(StartRunLobby), "BeginRunLocally")]
internal static class StartRunLobbyBeginRunLocallyContentFilterPatch
{
    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        return ContentFilterLists.TranspileBeginRunLocally(instructions);
    }
}

// 补丁目标：StartRunLobby.HandleModifiersChangedMessage；Postfix 在收到 modifier 变更消息并处理后，
// 清理 lobby 内部保存的弃用/不兼容 modifier，防止远端消息把本地不允许的项重新带入。
// Patch target: StartRunLobby.HandleModifiersChangedMessage; the postfix, after receiving and handling a modifier-change message,
// cleans deprecated/incompatible modifiers stored inside the lobby, preventing remote messages from re-introducing locally disallowed entries.
[HarmonyPatch(typeof(StartRunLobby), "HandleModifiersChangedMessage")]
internal static class StartRunLobbyHandleModifiersChangedContentFilterPatch
{
    [HarmonyPostfix]
    private static void Postfix(StartRunLobby __instance)
    {
        ContentFilterLists.FilterStoredLobbyModifiers(__instance);
    }
}

// 补丁目标：StartRunLobby.SetModifiers；Postfix 在设置 modifier 后立即过滤已存列表，
// 确保界面设置与联机 peer 交集一致。
// Patch target: StartRunLobby.SetModifiers; the postfix immediately filters the stored list after setting modifiers,
// ensuring UI settings match the multiplayer peer intersection.
[HarmonyPatch(typeof(StartRunLobby), nameof(StartRunLobby.SetModifiers))]
internal static class StartRunLobbySetModifiersContentFilterPatch
{
    [HarmonyPostfix]
    private static void Postfix(StartRunLobby __instance)
    {
        ContentFilterLists.FilterStoredLobbyModifiers(__instance);
    }
}
