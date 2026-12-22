using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;

namespace Sts2CompatBridge;

/// <summary>
/// Replaces the game's position-based ModelIdSerializationCache net-id mapping
/// (which depends on installed mods / sort order) with content-hash addressing.
/// Two peers with different mod sets produce identical net IDs for identical content.
/// </summary>
// 解决的问题：原版 ModelIdSerializationCache 在 Init 时按「已安装 mod 集合 + 遍历/排序顺序」给
// category/entry/property/epoch 分配连续整数 net ID，并据此计算各 ID 的位宽。联机双方 mod 列表
// 不同时，同一个模型/属性在两边会拿到不同 net ID（甚至位宽不同），序列化后对端解出不匹配。
// 本补丁在 Init 后把四类映射全部替换为稳定内容哈希（StableHash.Hash(kind, name)），并把位宽统一
// 固定为 32 位、Hash 字段固定为约定常量，使不同 mod 集合的客户端对相同内容算出一致 net ID。
[HarmonyPatch]
public static class MappingPatches
{
    // Init 完成后置 true 才启用哈希映射；若读取原版反射字段失败则保持 false，回退原版逻辑。
    private static bool _ready;

    // 四类「名称 <-> net ID」双向映射，均由 Build 按原版 map 中的名称集合用稳定哈希重建。
    private static readonly Dictionary<string, int> _catNameToId = new();
    private static readonly Dictionary<int, string> _catIdToName = new();
    private static readonly Dictionary<string, int> _entryNameToId = new();
    private static readonly Dictionary<int, string> _entryIdToName = new();
    private static readonly Dictionary<string, int> _propNameToId = new();
    private static readonly Dictionary<int, string> _propIdToName = new();
    private static readonly Dictionary<string, int> _epochNameToId = new();
    private static readonly Dictionary<int, string> _epochIdToName = new();

    // 反射访问游戏私有/公有静态成员统一用此标志。
    private const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    // 挂钩 ModelIdSerializationCache.Init() 的 postfix：
    // 在原版完成所有映射表构建之后，反射读取四个 name->netId 原版字典（只取其中的名称集合），
    // 用内容哈希重建本地双向表，并把四个 *IdBitSize 静态属性和 Hash 静态字段改为桥接约定值。
    [HarmonyPatch(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.Init))]
    [HarmonyPostfix]
    private static void Postfix_Init()
    {
        // 重建前先关闭哈希接管，避免半初始化状态被其他线程/回调读到。
        _ready = false;

        var catSource = ReadDictField("_categoryNameToNetIdMap");
        var entrySource = ReadDictField("_entryNameToNetIdMap");
        var propSource = ReadDictField("_propertyNameToNetIdMap");
        var epochSource = ReadDictField("_epochNameToNetIdMap");

        // 任一原版字典读取失败（游戏内部字段改名等）就不启用，保持原版行为而非崩溃。
        if (catSource == null || entrySource == null || propSource == null || epochSource == null)
        {
            Log.Error($"[{BridgeSession.ModId}] content-hash addressing disabled: could not read ModelIdSerializationCache maps");
            return;
        }

        Build("cat", catSource.Keys, _catNameToId, _catIdToName);
        Build("entry", entrySource.Keys, _entryNameToId, _entryIdToName);
        Build("prop", propSource.Keys, _propNameToId, _propIdToName);
        Build("epoch", epochSource.Keys, _epochNameToId, _epochIdToName);

        // 哈希 ID 是完整 32 位整数，位宽必须全部声明为 32，双方比特流才按同样长度读写。
        // 若某类保持较小位宽（如 vanilla 的 log2 数量），哈希高位数会被截断导致对端解错。
        SetStaticMember(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.CategoryIdBitSize), 32);
        SetStaticMember(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.EntryIdBitSize), 32);
        SetStaticMember(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.PropertyIdBitSize), 32);
        SetStaticMember(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.EpochIdBitSize), 32);
        // Hash 属性是游戏用于校验/派生序列化缓存一致性的常量，固定为桥接约定的值避免两边不同。
        SetStaticMember(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.Hash), (uint)BridgeSession.FixedHash);

        _ready = true;

        Log.Info($"[{BridgeSession.ModId}] content-hash addressing enabled. Categories: {_catNameToId.Count} Entries: {_entryNameToId.Count} Properties: {_propNameToId.Count} Epochs: {_epochNameToId.Count}");
    }

    // 反射读取 ModelIdSerializationCache 的私有静态 Dictionary<string,int> 字段；类型不符或不存在返回 null。
    private static Dictionary<string, int>? ReadDictField(string fieldName)
    {
        var field = typeof(ModelIdSerializationCache).GetField(fieldName, StaticAny);
        return field?.GetValue(null) as Dictionary<string, int>;
    }

    private static void Build(
        string kind,
        IEnumerable<string> names,
        Dictionary<string, int> nameToId,
        Dictionary<int, string> idToName)
    {
        nameToId.Clear();
        idToName.Clear();
        foreach (string name in names)
        {
            // kind 前缀区分命名空间，避免同名 entry/property/category 撞到同一个 ID。
            int id = StableHash.Hash(kind, name);
            // 32 位哈希存在碰撞可能：记录错误但保留先到者，后续 ID 反查可能不准（概率极低）。
            if (idToName.TryGetValue(id, out string? existing) && existing != name)
            {
                Log.Error($"[{BridgeSession.ModId}] hash collision in {kind}: '{existing}' and '{name}' both map to {id}");
            }
            nameToId[name] = id;
            idToName.TryAdd(id, name);
        }
    }

    // 通过反射写入静态属性或只读自动属性的编译器生成后备字段（<Name>k__BackingField）。
    // 游戏这些属性可能只有 private set 甚至 init/只读，因此两路都尝试，都失败才报错。
    private static void SetStaticMember(Type type, string memberName, object value)
    {
        var prop = type.GetProperty(memberName, StaticAny);
        var setter = prop?.GetSetMethod(nonPublic: true);
        if (setter != null)
        {
            setter.Invoke(null, new[] { value });
            return;
        }
        var field = type.GetField($"<{memberName}>k__BackingField", StaticAny);
        if (field != null)
        {
            field.SetValue(null, value);
            return;
        }
        Log.Error($"[{BridgeSession.ModId}] failed to set ModelIdSerializationCache.{memberName}");
    }

    // ---- category ----
    // 以下均为 prefix 返回 false 的「短路替换」：_ready 时完全接管结果，不再执行原版位置映射；
    // 未就绪返回 true 让原版执行。参数注入 ref __result/ref 输出参数由 Harmony 按形参名绑定。

    // 替换 GetNetIdForCategory(string)：名称 -> 哈希 ID；未知名称直接抛异常（与原版一致，调用方依赖非空结果）。
    [HarmonyPatch(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.GetNetIdForCategory))]
    [HarmonyPrefix]
    private static bool Prefix_GetNetIdForCategory(string category, ref int __result)
    {
        if (!_ready)
        {
            return true;
        }
        if (!_catNameToId.TryGetValue(category, out int id))
        {
            Log.Warn($"ModelId category {category} could not be mapped to any net ID! (content-hash mode)");
            throw new ArgumentException("ModelId category " + category + " could not be mapped to any net ID!");
        }
        __result = id;
        return false;
    }

    // 替换 TryGetNetIdForCategory(string, out int)：存在返回 true 并写 netId，否则 netId=0、返回 false。
    [HarmonyPatch(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.TryGetNetIdForCategory))]
    [HarmonyPrefix]
    private static bool Prefix_TryGetNetIdForCategory(string category, ref int netId, ref bool __result)
    {
        if (!_ready)
        {
            return true;
        }
        if (_catNameToId.TryGetValue(category, out int id))
        {
            netId = id;
            __result = true;
        }
        else
        {
            netId = 0;
            __result = false;
        }
        return false;
    }

    // 替换 GetCategoryForNetId(int)：反向 ID -> 名称；未知 ID 不抛异常，回退 "NONE" 占位避免对端崩溃。
    [HarmonyPatch(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.GetCategoryForNetId))]
    [HarmonyPrefix]
    private static bool Prefix_GetCategoryForNetId(int netId, ref string __result)
    {
        if (!_ready)
        {
            return true;
        }
        if (_catIdToName.TryGetValue(netId, out string? name))
        {
            __result = name;
        }
        else
        {
            Log.Warn($"Unknown ModelId category net ID {netId}; falling back to NONE (content-hash mode)");
            __result = "NONE";
        }
        return false;
    }

    // ---- entry ----
    // entry 指具体模型/实体的 id 字符串，语义与 category 一致：编码未知抛异常，解码未知回退 NONE。

    // 替换 GetNetIdForEntry(string)：entry 名称 -> 哈希 ID，未知则抛。
    [HarmonyPatch(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.GetNetIdForEntry))]
    [HarmonyPrefix]
    private static bool Prefix_GetNetIdForEntry(string entry, ref int __result)
    {
        if (!_ready)
        {
            return true;
        }
        if (!_entryNameToId.TryGetValue(entry, out int id))
        {
            Log.Warn($"ModelId entry {entry} could not be mapped to any net ID! (content-hash mode)");
            throw new ArgumentException("ModelId entry " + entry + " could not be mapped to any net ID!");
        }
        __result = id;
        return false;
    }

    // 替换 TryGetNetIdForEntry(string, out int)：查表成功写 ID 返回 true，否则 netId=0 返回 false。
    [HarmonyPatch(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.TryGetNetIdForEntry))]
    [HarmonyPrefix]
    private static bool Prefix_TryGetNetIdForEntry(string entry, ref int netId, ref bool __result)
    {
        if (!_ready)
        {
            return true;
        }
        if (_entryNameToId.TryGetValue(entry, out int id))
        {
            netId = id;
            __result = true;
        }
        else
        {
            netId = 0;
            __result = false;
        }
        return false;
    }

    // 替换 GetEntryForNetId(int)：哈希 ID -> entry 名称，未知回退 "NONE"。
    [HarmonyPatch(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.GetEntryForNetId))]
    [HarmonyPrefix]
    private static bool Prefix_GetEntryForNetId(int netId, ref string __result)
    {
        if (!_ready)
        {
            return true;
        }
        if (_entryIdToName.TryGetValue(netId, out string? name))
        {
            __result = name;
        }
        else
        {
            Log.Warn($"Unknown ModelId entry net ID {netId}; falling back to NONE (content-hash mode)");
            __result = "NONE";
        }
        return false;
    }

    // ---- epoch ----
    // epoch 是随时间线/章节推进的模型 ID。与 category/entry 不同，这里对未知 epoch 不抛异常，
    // 因为对端可能拥有本地未安装 mod 的新 epoch；按内容哈希临时登记即可保证双方编码一致。

    // 替换 GetNetIdForEpochId(string)：已知查表；未知按哈希动态登记并告警。
    [HarmonyPatch(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.GetNetIdForEpochId))]
    [HarmonyPrefix]
    private static bool Prefix_GetNetIdForEpochId(string epochId, ref int __result)
    {
        if (!_ready)
        {
            return true;
        }
        if (!_epochNameToId.TryGetValue(epochId, out int id))
        {
            // Unknown epoch id (from a mod the peer may not have): fall back to its content hash instead of throwing.
            id = StableHash.Hash("epoch", epochId);
            // 仅当该哈希 ID 未被其他名称占用时才写入反查表，避免碰撞时覆盖已有映射。
            if (!_epochIdToName.ContainsKey(id))
            {
                _epochNameToId[epochId] = id;
                _epochIdToName[id] = epochId;
            }
            Log.Warn($"[{BridgeSession.ModId}] unknown epoch id '{epochId}' mapped by content hash ({id})");
        }
        __result = id;
        return false;
    }

    // 替换 GetEpochIdForNetId(int)：哈希 ID -> epoch 名称，未知回退 "NONE"。
    [HarmonyPatch(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.GetEpochIdForNetId))]
    [HarmonyPrefix]
    private static bool Prefix_GetEpochIdForNetId(int netId, ref string __result)
    {
        if (!_ready)
        {
            return true;
        }
        if (_epochIdToName.TryGetValue(netId, out string? name))
        {
            __result = name;
        }
        else
        {
            Log.Warn($"Unknown Epoch net ID {netId}; falling back to NONE (content-hash mode)");
            __result = "NONE";
        }
        return false;
    }

    // ---- property ----
    // property 指存档中的 SavedProperty 名称。BaseLib 等 mod 会在 Init 之后才往原版 map 注入新名称，
    // 因此 forward 方向对未知名称动态哈希登记，reverse 方向在查不到时先从原版活字典同步再重试。

    // 替换 GetNetIdForPropertyName(string)：优先查表，未知名称动态按哈希登记。
    [HarmonyPatch(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.GetNetIdForPropertyName))]
    [HarmonyPrefix]
    private static bool Prefix_GetNetIdForPropertyName(string propertyName, ref int __result)
    {
        if (!_ready)
        {
            return true;
        }
        if (!_propNameToId.TryGetValue(propertyName, out int id))
        {
            // BaseLib injects SavedSpireField property names into the vanilla map after Init runs.
            // Register any late name dynamically by its content hash (deterministic across peers).
            id = RegisterPropertyName(propertyName);
        }
        __result = id;
        return false;
    }

    // 替换 GetPropertyNameForNetId(int)：反向 ID -> 属性名；未命中时尝试同步后期注入名称后重查。
    [HarmonyPatch(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.GetPropertyNameForNetId))]
    [HarmonyPrefix]
    private static bool Prefix_GetPropertyNameForNetId(int netId, ref string __result)
    {
        if (!_ready)
        {
            return true;
        }
        if (!_propIdToName.TryGetValue(netId, out string? name))
        {
            // Maybe a late-registered property name exists in the live vanilla map now; sync & retry.
            SyncPropertyNamesFromVanilla();
            _propIdToName.TryGetValue(netId, out name);
        }
        if (name != null)
        {
            __result = name;
        }
        else
        {
            // 存档属性 ID 无法识别时用 __unknown 占位，避免直接抛异常破坏存档加载。
            Log.Warn($"Unknown SavedProperty net ID {netId}; falling back to __unknown (content-hash mode)");
            __result = "__unknown";
        }
        return false;
    }

    // 为 Init 后才出现的存档属性名分配稳定哈希 ID 并写入双向表。
    private static int RegisterPropertyName(string propertyName)
    {
        int id = StableHash.Hash("prop", propertyName);
        // 碰撞时记录错误，但仍返回该 ID 以保证编码端不中断；反查可能指向先注册的名称。
        if (_propIdToName.TryGetValue(id, out string? existing) && existing != propertyName)
        {
            Log.Error($"[{BridgeSession.ModId}] hash collision in prop: '{existing}' and '{propertyName}' both map to {id}");
        }
        _propNameToId[propertyName] = id;
        _propIdToName[id] = propertyName;
        Log.Info($"[{BridgeSession.ModId}] late-registered saved property name '{propertyName}' -> {id} (content hash)");
        return id;
    }

    // 重入保护：SyncPropertyNamesFromVanilla 内部反射读取原版 map 时若再次触发被挂钩的方法，
    // 直接返回避免无限递归/死循环。
    private static bool _syncingProps;

    // 从原版 _propertyNameToNetIdMap 的实时字典中补齐 Init 后动态注入的属性名。
    // 只补本地哈希表里还没有的名字，同名已有映射不会被覆盖。
    private static void SyncPropertyNamesFromVanilla()
    {
        if (_syncingProps)
        {
            return;
        }
        _syncingProps = true;
        try
        {
            var live = ReadDictField("_propertyNameToNetIdMap");
            if (live == null)
            {
                return;
            }
            foreach (string name in live.Keys)
            {
                if (!_propNameToId.ContainsKey(name))
                {
                    int id = StableHash.Hash("prop", name);
                    if (_propIdToName.TryGetValue(id, out string? existing) && existing != name)
                    {
                        Log.Error($"[{BridgeSession.ModId}] hash collision in prop: '{existing}' and '{name}' both map to {id}");
                        // 碰撞时跳过写入，保留已有反查项。
                        continue;
                    }
                    _propNameToId[name] = id;
                    _propIdToName[id] = name;
                }
            }
        }
        finally
        {
            _syncingProps = false;
        }
    }

    // Force all four id widths to the agreed 32 bits even if other mods (BaseLib) later
    // reassign PropertyIdBitSize via reflection after Init.

    // 对四个位宽属性的 getter 做 postfix 强制返回 32，覆盖其他 mod 在 Init 后反射改写位宽的情况。
    // 读取端与写入端都走 getter，因此只改后备字段不够保险，必须在 getter 出口兜底。

    // 挂钩 getter CategoryIdBitSize / EntryIdBitSize / PropertyIdBitSize / EpochIdBitSize。
    [HarmonyPatch(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.CategoryIdBitSize), MethodType.Getter)]
    [HarmonyPostfix]
    private static void Postfix_CategoryBitSize(ref int __result)
    {
        if (_ready)
        {
            __result = 32;
        }
    }

    // postfix EntryIdBitSize getter：就绪时固定 32 位。
    [HarmonyPatch(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.EntryIdBitSize), MethodType.Getter)]
    [HarmonyPostfix]
    private static void Postfix_EntryBitSize(ref int __result)
    {
        if (_ready)
        {
            __result = 32;
        }
    }

    // postfix PropertyIdBitSize getter：BaseLib 等 mod 常改这个值，这里强制拉回 32 位。
    [HarmonyPatch(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.PropertyIdBitSize), MethodType.Getter)]
    [HarmonyPostfix]
    private static void Postfix_PropertyBitSize(ref int __result)
    {
        if (_ready)
        {
            __result = 32;
        }
    }

    // postfix EpochIdBitSize getter：就绪时固定 32 位。
    [HarmonyPatch(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.EpochIdBitSize), MethodType.Getter)]
    [HarmonyPostfix]
    private static void Postfix_EpochBitSize(ref int __result)
    {
        if (_ready)
        {
            __result = 32;
        }
    }
}
