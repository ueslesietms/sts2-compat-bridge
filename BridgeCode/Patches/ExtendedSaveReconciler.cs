using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2CompatBridge.Patches;

/// <summary>
/// Reconciles BaseLib's extended-save handler registrations across peers by reflection only.
/// BaseLib writes/reads every registered entry in order, so a mod-set mismatch misaligns the
/// wire packet. We advertise our entry-id set and prune RegisteredSaves to the cross-peer intersection.
///
/// 中文：负责 BaseLib 扩展存档条目的跨端交集协调，全程只用反射（BaseLib 是可选依赖）。
/// BaseLib 的 ExtendedSaveHandlers<TData, TSerializable> 会按静态列表 RegisteredSaves 的
/// 注册顺序逐个写入/读取存档条目；两端 mod 集不同时，条目数量与顺序对不上，存档包就会错位。
/// 做法：本端把每个扩展存档条目的 id 集合（按处理器类型名 + 条目 Id 组合成 key）通过
/// BridgeSession.ExtSaveEntriesProvider 广播出去，拿到跨端交集后由 ExtSaveEntriesApplier
/// 调用 ApplyAllowed，把各处理器的 RegisteredSaves 裁剪到只保留交集内的条目。原始注册项
/// 保存在快照里，对端集合变化时可以恢复，不会永久丢失条目。
/// EN: responsible for cross-peer intersection reconciliation of BaseLib extended-save entries, using reflection only (BaseLib is an optional dependency).
/// BaseLib's ExtendedSaveHandlers<TData, TSerializable> writes/reads save entries one by one in the registration order of the static list RegisteredSaves;
/// when the two sides' mod sets differ, entry counts and order mismatch and the save packet gets misaligned.
/// Approach: this side broadcasts each extended-save entry id set (key composed of handler type name + entry Id) through
/// BridgeSession.ExtSaveEntriesProvider; after obtaining the cross-peer intersection, ExtSaveEntriesApplier
/// calls ApplyAllowed to prune each handler's RegisteredSaves down to entries within the intersection. Original registrations
/// are kept in snapshots, so they can be restored when the peer set changes, without permanently losing entries.
/// </summary>
public static class ExtendedSaveReconciler
{
    // BaseLib 程序集与扩展存档处理器泛型类型的名字（均为运行时反射用）。
    // Names of the BaseLib assembly and the extended-save handler generic type (both used for runtime reflection).
    private const string BaseLibAssemblyName = "BaseLib";
    private const string HandlerTypeName = "ExtendedSaveHandlers`2";
    private const string HandlerFullName = "BaseLib.Patches.Saves.ExtendedSaveHandlers`2";

    // BaseLib 支持的所有扩展存档处理器泛型实例（数据模型类型, 其可序列化类型）。
    // 每个二元组对应一个 ExtendedSaveHandlers<Data, Serializable> 闭合类型；
    // 协调 key 用 Data.Name 区分不同处理器，条目 id 在同处理器内唯一。
    // All extended-save handler generic instantiations supported by BaseLib (data model type, its serializable type).
    // Each pair corresponds to a closed ExtendedSaveHandlers<Data, Serializable> type;
    // the reconciliation key uses Data.Name to distinguish handlers, and entry ids are unique within a handler.
    private static readonly (Type Data, Type Serializable)[] Pairs =
    {
        (typeof(CardModel), typeof(SerializableCard)),
        (typeof(RelicModel), typeof(SerializableRelic)),
        (typeof(PotionModel), typeof(SerializablePotion)),
        (typeof(EnchantmentModel), typeof(SerializableEnchantment)),
        (typeof(Player), typeof(SerializablePlayer)),
        (typeof(Reward), typeof(SerializableReward)),
        (typeof(IRunState), typeof(SerializableRun)),
    };

    // 串行化 CollectEntries / ApplyAllowed / 快照初始化的锁；_initialized 防止重复注册回调。
    // Lock serializing CollectEntries / ApplyAllowed / snapshot initialization; _initialized prevents duplicate callback registration.
    private static readonly object _lock = new();
    private static bool _initialized;

    // 单个扩展存档处理器的缓存状态：key（Data 类型名）、RegisteredSaves 静态属性句柄，
    // 以及首次观察到的注册项快照和对应的组合 key 列表（SnapshotKeys 与 Snapshot 下标一一对应）。
    // 快照只初始化一次，作为过滤和恢复的"原始全集"。
    // Cached state of a single extended-save handler: key (Data type name), RegisteredSaves static property handle,
    // plus the snapshot of registrations first observed and the matching composed key list (SnapshotKeys corresponds one-to-one by index with Snapshot).
    // The snapshot is initialized only once and serves as the "original full set" for filtering and restoration.
    private sealed class HandlerState
    {
        public required string Key;
        public required PropertyInfo RegisteredSavesProperty;
        public List<object>? Snapshot;
        public List<string>? SnapshotKeys;
    }

    // _handlers 缓存反射解析出的处理器状态；_snapshots 记录各处理器对外发布的原始 key 列表。
    // _handlers caches handler states resolved via reflection; _snapshots records the original key lists published by each handler.
    private static Dictionary<string, HandlerState>? _handlers;
    private static Dictionary<string, List<string>>? _snapshots;

    // 初始化入口：把收集/应用回调注册到 BridgeSession（幂等，加锁+标志位保护）。
    // 之后联机握手/对端变化时，BridgeSession 会调 CollectEntries 拿本端条目集，
    // 再把交集交给 ApplyAllowed 裁剪 RegisteredSaves。
    // Initialization entry point: register the collect/apply callbacks with BridgeSession (idempotent, protected by lock + flag).
    // Afterwards, on handshake/peer changes, BridgeSession calls CollectEntries to get this side's entry set,
    // then passes the intersection to ApplyAllowed to prune RegisteredSaves.
    public static void EnsureInitialized()
    {
        lock (_lock)
        {
            if (_initialized)
            {
                return;
            }
            _initialized = true;
            BridgeSession.ExtSaveEntriesProvider = CollectEntries;
            BridgeSession.ExtSaveEntriesApplier = ApplyAllowed;
        }
        Log.Info($"[{BridgeSession.ModId}] ExtendedSaveReconciler initialized");
    }

    // 收集本端所有扩展存档处理器的条目 key（Union），加锁后委托给 CollectEntriesLocked。
    // Collect all extended-save handler entry keys on this side (union), delegating to CollectEntriesLocked under lock.
    public static List<string> CollectEntries()
    {
        lock (_lock)
        {
            return CollectEntriesLocked();
        }
    }

    // 遍历所有已解析处理器，取其快照 key 列表并合并。
    // 排序用 Ordinal 保证输出顺序稳定（跨端比较/哈希时不会因枚举顺序不同而抖动）。
    // 任何异常只记 Warn 并返回已收集到的部分，避免阻断握手机制。
    // Iterate over all resolved handlers, take their snapshot key lists and merge them.
    // Sort with Ordinal to keep output order stable (cross-peer comparison/hashing won't vary with enumeration order).
    // Any exception only logs Warn and returns the part collected so far, avoiding blocking the handshake mechanism.
    private static List<string> CollectEntriesLocked()
    {
        var keys = new List<string>();
        try
        {
            var states = ResolveHandlersLocked();
            if (states == null)
            {
                return keys;
            }
            foreach (var state in states.Values)
            {
                var live = GetLiveList(state);
                if (live == null)
                {
                    continue;
                }
                // 先确保快照已建立；首次调用时 live 还是完整注册列表，正好拍下全集。
                // First ensure the snapshot exists; on the first call live is still the full registration list, capturing the complete set.
                EnsureSnapshotLocked(state, live);
                var snapshot = state.Snapshot;
                var snapshotKeys = state.SnapshotKeys;
                if (snapshot == null || snapshotKeys == null)
                {
                    continue;
                }
                keys.AddRange(snapshotKeys);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[{BridgeSession.ModId}] ExtendedSaveReconciler.CollectEntries failed: {ex.Message}");
        }
        keys.Sort(StringComparer.Ordinal);
        return keys;
    }

    // 根据跨端允许的 key 集合裁剪所有处理器的 RegisteredSaves。
    // allowed 为 null 时按空集处理（全部剪掉，保持两端严格一致）；
    // 重建前先做 SameMembership 判断，成员没变就不动 live 列表，避免无谓改写。
    // 单个处理器重建失败只记日志跳过，不影响其他处理器。
    // Prune every handler's RegisteredSaves according to the cross-peer allowed key set.
    // When allowed is null, treat it as an empty set (prune everything, keeping both sides strictly consistent);
    // before rebuilding, check SameMembership; if membership is unchanged, leave the live list alone to avoid needless rewrites.
    // If rebuilding one handler fails, just log and skip it, without affecting other handlers.
    public static void ApplyAllowed(HashSet<string> allowed)
    {
        if (allowed == null)
        {
            allowed = new HashSet<string>();
        }
        lock (_lock)
        {
            try
            {
                var states = ResolveHandlersLocked();
                if (states == null)
                {
                    return;
                }
                foreach (var state in states.Values)
                {
                    var live = GetLiveList(state);
                    if (live == null)
                    {
                        continue;
                    }
                    EnsureSnapshotLocked(state, live);
                    var snapshot = state.Snapshot;
                    var snapshotKeys = state.SnapshotKeys;
                    if (snapshot == null || snapshotKeys == null)
                    {
                        continue;
                    }

                    // 从快照（而非 live）按原顺序挑出允许项，这样之前被剪掉、现在交集里又出现的项能恢复。
                    // 循环同时受两个列表长度约束，防止快照下标越界。
                    // Pick allowed items from the snapshot (not live) in original order, so items previously pruned that reappear in the intersection can be restored.
                    // The loop is bounded by both list lengths to prevent snapshot index out-of-range.
                    var desired = new List<object>(snapshot.Count);
                    var prunedIds = new List<string>();
                    for (int i = 0; i < snapshot.Count && i < snapshotKeys.Count; i++)
                    {
                        string key = snapshotKeys[i];
                        string id = GetId(snapshot[i]) ?? "";
                        if (allowed.Contains(key))
                        {
                            desired.Add(snapshot[i]);
                        }
                        else
                        {
                            prunedIds.Add(id);
                        }
                    }

                    // 顺序和引用都一致则无需改动（BaseLib 按列表顺序读写条目，顺序必须稳定）。
                    // No change needed if both order and references match (BaseLib reads/writes entries in list order, so order must stay stable).
                    if (SameMembership(live, desired))
                    {
                        continue;
                    }

                    // 原地重建 BaseLib 的静态列表，替换内容但不换 IList 实例。
                    // Rebuild BaseLib's static list in place, replacing contents without swapping the IList instance.
                    try
                    {
                        live.Clear();
                        foreach (var item in desired)
                        {
                            live.Add(item);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"[{BridgeSession.ModId}] ExtendedSaveReconciler failed to rebuild {state.Key}: {ex.Message}");
                        continue;
                    }

                    Log.Info($"[{BridgeSession.ModId}] ExtSave reconcile {state.Key}: kept={desired.Count} pruned={prunedIds.Count} prunedIds=[{string.Join(",", prunedIds)}]");
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"[{BridgeSession.ModId}] ExtendedSaveReconciler.ApplyAllowed failed: {ex.Message}");
            }
        }
    }

    // 按顺序逐项引用比较，判断 live 列表是否已经是 desired 的状态。
    // Compare item by item in order by reference to check whether the live list already matches desired.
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

    // 首次观察到某处理器时对其 RegisteredSaves 拍快照（只拍一次，之后不再更新）。
    // 跳过 null 项和取不到字符串 Id 的项——没有 Id 就无法生成跨端 key、也无法协调，
    // 不放进快照也就不参与后续过滤/恢复。按 live 原始顺序记录对象与组合 key。
    // Snapshot a handler's RegisteredSaves the first time it is observed (only once, not updated afterward).
    // Skip null items and items whose string Id cannot be obtained — without an Id no cross-peer key can be generated and reconciliation is impossible,
    // so leaving them out of the snapshot excludes them from later filtering/restoration. Objects and composed keys are recorded in live's original order.
    private static void EnsureSnapshotLocked(HandlerState state, IList live)
    {
        _snapshots ??= new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (state.Snapshot != null && state.SnapshotKeys != null)
        {
            return;
        }
        // live 为空时也记录空快照并返回：注意此时 state.Snapshot 仍为 null，
        // 下次调用还会再尝试（因为 mod 可能在稍后才注册条目）。
        // When live is empty, record an empty snapshot and return: note state.Snapshot remains null here,
        // so the next call will still retry (a mod may register entries later).
        if (live.Count == 0)
        {
            _snapshots[state.Key] = new List<string>();
            return;
        }
        var snap = new List<object>(live.Count);
        var snapKeys = new List<string>(live.Count);
        foreach (var item in live)
        {
            if (item == null)
            {
                continue;
            }
            string? id = GetId(item);
            if (id == null)
            {
                continue;
            }
            snap.Add(item);
            snapKeys.Add(ComposeKey(state.Key, id));
        }
        state.Snapshot = snap;
        state.SnapshotKeys = snapKeys;
        _snapshots[state.Key] = new List<string>(snapKeys);
    }

    // 反射解析 BaseLib 的 ExtendedSaveHandlers`2 泛型定义，再按 Pairs 逐个闭合泛型、
    // 取 public static 属性 RegisteredSaves 的 PropertyInfo，构造 HandlerState 字典并缓存。
    // BaseLib 不存在或处理器类型找不到时返回 null（调用方据此直接返回，不报错）。
    // 某个二元组解析失败只记 Warn 跳过，其余处理器照常工作。
    // Reflectively resolve BaseLib's ExtendedSaveHandlers`2 generic definition, then close each pair from Pairs,
    // get the PropertyInfo of the public static property RegisteredSaves, and build/cache the HandlerState dictionary.
    // Returns null when BaseLib is absent or the handler type cannot be found (callers return immediately without error).
    // If resolving one pair fails, just log Warn and skip it; other handlers continue working.
    private static Dictionary<string, HandlerState>? ResolveHandlersLocked()
    {
        if (_handlers != null)
        {
            return _handlers;
        }
        Assembly? baseLibAsm = FindBaseLibAssembly();
        if (baseLibAsm == null)
        {
            return null;
        }
        Type? handlerDef = FindHandlerType(baseLibAsm);
        if (handlerDef == null)
        {
            return null;
        }
        var result = new Dictionary<string, HandlerState>(StringComparer.Ordinal);
        foreach (var (dataType, serializableType) in Pairs)
        {
            if (dataType == null || serializableType == null)
            {
                continue;
            }
            try
            {
                // 防御性检查：必须仍是开放泛型定义，且序列化类型是引用类型（泛型约束通常要求 class）。
                // Defensive check: must still be an open generic definition, and the serializable type must be a reference type (generic constraints usually require class).
                if (!handlerDef.IsGenericTypeDefinition)
                {
                    continue;
                }
                if (!serializableType.IsClass)
                {
                    continue;
                }
                Type closed = handlerDef.MakeGenericType(dataType, serializableType);
                PropertyInfo? prop = closed.GetProperty("RegisteredSaves", BindingFlags.Public | BindingFlags.Static);
                if (prop == null)
                {
                    Log.Warn($"[{BridgeSession.ModId}] ExtendedSaveReconciler: RegisteredSaves missing on {closed.Name}");
                    continue;
                }
                string key = dataType.Name;
                result[key] = new HandlerState
                {
                    Key = key,
                    RegisteredSavesProperty = prop,
                };
            }
            catch (Exception ex)
            {
                Log.Warn($"[{BridgeSession.ModId}] ExtendedSaveReconciler: failed for {dataType.Name}: {ex.Message}");
            }
        }
        _handlers = result;
        return result;
    }

    // 在 AppDomain 已加载程序集里按简单名查找 BaseLib；动态程序集/反射加载异常都跳过。
    // 返回 null 表示 BaseLib 未安装或未加载，调用方按"功能不可用"处理。
    // Search BaseLib by simple name among assemblies loaded in the AppDomain; skip dynamic assemblies/reflection load errors.
    // Returning null means BaseLib is not installed or not loaded; callers treat it as "feature unavailable".
    private static Assembly? FindBaseLibAssembly()
    {
        Assembly[] assemblies;
        try
        {
            assemblies = AppDomain.CurrentDomain.GetAssemblies();
        }
        catch (Exception)
        {
            return null;
        }
        foreach (var asm in assemblies)
        {
            try
            {
                if (asm == null)
                {
                    continue;
                }
                if (asm.GetName().Name == BaseLibAssemblyName)
                {
                    return asm;
                }
            }
            catch (ReflectionTypeLoadException)
            {
                continue;
            }
            catch (Exception)
            {
                continue;
            }
        }
        return null;
    }

    // 先按完整类型名 BaseLib.Patches.Saves.ExtendedSaveHandlers`2 直接取；
    // 取不到再扫描程序集全部类型按简单名匹配，兼顾 BaseLib 命名空间变化。
    // GetTypes 遇到部分类型加载失败会抛 ReflectionTypeLoadException，此时从 ex.Types 里继续找。
    // First fetch directly by full type name BaseLib.Patches.Saves.ExtendedSaveHandlers`2;
    // if unavailable, scan all assembly types by simple name, covering BaseLib namespace changes.
    // GetTypes throws ReflectionTypeLoadException when some types fail to load; in that case continue searching ex.Types.
    private static Type? FindHandlerType(Assembly baseLibAsm)
    {
        try
        {
            Type? t = baseLibAsm.GetType(HandlerFullName);
            if (t != null)
            {
                return t;
            }
        }
        catch (Exception)
        {
            // fall through to scan
        }
        try
        {
            foreach (var t in baseLibAsm.GetTypes())
            {
                if (t.Name == HandlerTypeName)
                {
                    return t;
                }
            }
        }
        catch (ReflectionTypeLoadException ex)
        {
            if (ex.Types != null)
            {
                foreach (var t in ex.Types)
                {
                    if (t != null && t.Name == HandlerTypeName)
                    {
                        return t;
                    }
                }
            }
        }
        catch (Exception)
        {
            // ignore
        }
        return null;
    }

    // 反射读处理器静态属性 RegisteredSaves 的当前值，要求实现 IList 才能原地增删；
    // 读取失败或类型不符返回 null，调用方跳过该处理器。
    // Reflectively read the handler's static property RegisteredSaves; it must implement IList for in-place add/remove;
    // return null on read failure or type mismatch; callers skip that handler.
    private static IList? GetLiveList(HandlerState state)
    {
        try
        {
            return state.RegisteredSavesProperty.GetValue(null) as IList;
        }
        catch (Exception ex)
        {
            Log.Warn($"[{BridgeSession.ModId}] ExtendedSaveReconciler: cannot read RegisteredSaves for {state.Key}: {ex.Message}");
            return null;
        }
    }

    // 反射取注册条目对象的 public 实例属性 Id（字符串）。取不到或异常返回 null，
    // 快照阶段会跳过这类无法协调的条目。
    // Reflectively get the registration item's public instance property Id (string). Return null if unavailable or on error;
    // the snapshot phase skips such unreconcilable items.
    private static string? GetId(object? item)
    {
        if (item == null)
        {
            return null;
        }
        try
        {
            PropertyInfo? prop = item.GetType().GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);
            if (prop == null)
            {
                return null;
            }
            return prop.GetValue(item) as string;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // 组合 key 格式 "处理器Key|条目Id"：不同处理器可能有同名 Id，必须带处理器前缀防冲突；
    // 统一字符串便于在 BridgeSession 中做集合交集与网络传输。
    // Composed key format "handlerKey|entryId": different handlers may have same-named Ids, so a handler prefix is required to prevent collisions;
    // a uniform string makes set intersection and network transfer easy in BridgeSession.
    private static string ComposeKey(string handlerKey, string id) => handlerKey + "|" + id;
}
