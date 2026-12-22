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
internal static class TypeCacheRebuilder
{
    // 游戏本体程序集与桥接 mod 程序集，用于把类型分组并保证分组顺序稳定（引用相等即可）。
    private static readonly Assembly BaseAssembly = typeof(MessageTypes).Assembly;
    private static readonly Assembly BridgeAssembly = typeof(BridgeSession).Assembly;
    // 重建会改静态缓存；串行化避免消息类型与行动类型重建/并发触发时互相踩踏。
    private static readonly object RebuildLock = new();

    // 重建 MessageTypes 的静态 NetTypeCache<INetMessage>：
    // 合并 vanilla 子类型列表 INetMessageSubtypes.All 与各 mod 中实现 INetMessage 的类型，再统一重排。
    internal static void RebuildMessageTypes()
    {
        lock (RebuildLock)
        {
            try
            {
                // 反射拿私有静态字段 _cache（类型为 NetTypeCache<INetMessage>）。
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
    private static void RebuildInner<TBase>(object? cache, FieldInfo cacheField, IEnumerable<Type> types, bool logManifestId) where TBase : class
    {
        Type cacheType = typeof(NetTypeCache<TBase>);
        // 两个私有实例字段：按 id 索引的类型数组、按类型反查 id 的字典。
        FieldInfo? idToTypeField = cacheType.GetField("_idToType", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo? typeToIdField = cacheType.GetField("_typeToId", BindingFlags.Instance | BindingFlags.NonPublic);
        if (idToTypeField == null || typeToIdField == null)
        {
            Log.Error($"[{BridgeSession.ModId}] NetTypeCache<{typeof(TBase).Name}> fields not found; skipping rebuild");
            return;
        }

        // 原始候选集合去重；具体类型才纳入（抽象类/接口不能实例化，不应占 id）。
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
        List<Type> baseTypes = all
            .Where(t => t.Assembly == BaseAssembly)
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ThenBy(t => t.FullName ?? string.Empty, StringComparer.Ordinal)
            .ToList();
        // 分组 2：桥接 mod 类型，同样确定性排序，排在 base 之后。
        List<Type> bridgeTypes = all
            .Where(t => t.Assembly == BridgeAssembly)
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ThenBy(t => t.FullName ?? string.Empty, StringComparer.Ordinal)
            .ToList();
        // Other mod types: only include types whose owning mod is allowed on every connected peer.
        // Ordering by (mod id, type FullName) is deterministic across peers.
        // 关键点：只保留所有已连接对端都有的 mod 的类型（IsModAllowed），否则本地多出的 mod 会让后续 id 偏移；
        // 归属 mod id 为空（未知程序集）时以 "" 处理并按空串参与排序。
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
        var ordered = new List<Type>(baseTypes.Count + bridgeTypes.Count + otherTypes.Count);
        ordered.AddRange(baseTypes);
        ordered.AddRange(bridgeTypes);
        ordered.AddRange(otherTypes);

        object? target = cache;
        // 若 Initialize 尚未建缓存（cache 为 null），构造一个空缓存并写回静态字段，后续统一填充。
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
        var newList = new List<Type>(ordered);
        var newDict = new Dictionary<Type, int>(ordered.Count);
        // id 从 0 连续递增，与游戏原版 NetTypeCache 的约定一致。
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
[HarmonyPatch(typeof(MessageTypes), nameof(MessageTypes.Initialize))]
public static class MessageTypesInitializePatch
{
    [HarmonyPostfix]
    public static void Postfix()
    {
        MessageTypeRebuilder.Hook();
        // Safe point: ModManager finished loading and ModelDb/ModeId caches are initialized.
        // 此时 ModManager 已加载完所有 mod 且 ModelDb 缓存就绪，适合初始化内容过滤补丁。
        Sts2CompatBridge.Patches.ContentFilterGapPatches.EnsureInitialized();
        TypeCacheRebuilder.RebuildMessageTypes();
    }
}

// 挂钩 ActionTypes.Initialize() 的 postfix：与消息类型相同，初始化完立即重排行动类型表。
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
