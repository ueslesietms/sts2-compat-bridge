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
[HarmonyPatch]
public static class MappingPatches
{
    private static bool _ready;

    private static readonly Dictionary<string, int> _catNameToId = new();
    private static readonly Dictionary<int, string> _catIdToName = new();
    private static readonly Dictionary<string, int> _entryNameToId = new();
    private static readonly Dictionary<int, string> _entryIdToName = new();
    private static readonly Dictionary<string, int> _propNameToId = new();
    private static readonly Dictionary<int, string> _propIdToName = new();
    private static readonly Dictionary<string, int> _epochNameToId = new();
    private static readonly Dictionary<int, string> _epochIdToName = new();

    private const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    [HarmonyPatch(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.Init))]
    [HarmonyPostfix]
    private static void Postfix_Init()
    {
        _ready = false;

        var catSource = ReadDictField("_categoryNameToNetIdMap");
        var entrySource = ReadDictField("_entryNameToNetIdMap");
        var propSource = ReadDictField("_propertyNameToNetIdMap");
        var epochSource = ReadDictField("_epochNameToNetIdMap");

        if (catSource == null || entrySource == null || propSource == null || epochSource == null)
        {
            Log.Error($"[{BridgeSession.ModId}] content-hash addressing disabled: could not read ModelIdSerializationCache maps");
            return;
        }

        Build("cat", catSource.Keys, _catNameToId, _catIdToName);
        Build("entry", entrySource.Keys, _entryNameToId, _entryIdToName);
        Build("prop", propSource.Keys, _propNameToId, _propIdToName);
        Build("epoch", epochSource.Keys, _epochNameToId, _epochIdToName);

        SetStaticMember(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.CategoryIdBitSize), 32);
        SetStaticMember(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.EntryIdBitSize), 32);
        SetStaticMember(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.PropertyIdBitSize), 32);
        SetStaticMember(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.EpochIdBitSize), 32);
        SetStaticMember(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.Hash), (uint)BridgeSession.FixedHash);

        _ready = true;

        Log.Info($"[{BridgeSession.ModId}] content-hash addressing enabled. Categories: {_catNameToId.Count} Entries: {_entryNameToId.Count} Properties: {_propNameToId.Count} Epochs: {_epochNameToId.Count}");
    }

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
            int id = StableHash.Hash(kind, name);
            if (idToName.TryGetValue(id, out string? existing) && existing != name)
            {
                Log.Error($"[{BridgeSession.ModId}] hash collision in {kind}: '{existing}' and '{name}' both map to {id}");
            }
            nameToId[name] = id;
            idToName.TryAdd(id, name);
        }
    }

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
            Log.Warn($"Unknown SavedProperty net ID {netId}; falling back to __unknown (content-hash mode)");
            __result = "__unknown";
        }
        return false;
    }

    private static int RegisterPropertyName(string propertyName)
    {
        int id = StableHash.Hash("prop", propertyName);
        if (_propIdToName.TryGetValue(id, out string? existing) && existing != propertyName)
        {
            Log.Error($"[{BridgeSession.ModId}] hash collision in prop: '{existing}' and '{propertyName}' both map to {id}");
        }
        _propNameToId[propertyName] = id;
        _propIdToName[id] = propertyName;
        Log.Info($"[{BridgeSession.ModId}] late-registered saved property name '{propertyName}' -> {id} (content hash)");
        return id;
    }

    private static bool _syncingProps;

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

    [HarmonyPatch(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.CategoryIdBitSize), MethodType.Getter)]
    [HarmonyPostfix]
    private static void Postfix_CategoryBitSize(ref int __result)
    {
        if (_ready)
        {
            __result = 32;
        }
    }

    [HarmonyPatch(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.EntryIdBitSize), MethodType.Getter)]
    [HarmonyPostfix]
    private static void Postfix_EntryBitSize(ref int __result)
    {
        if (_ready)
        {
            __result = 32;
        }
    }

    [HarmonyPatch(typeof(ModelIdSerializationCache), nameof(ModelIdSerializationCache.PropertyIdBitSize), MethodType.Getter)]
    [HarmonyPostfix]
    private static void Postfix_PropertyBitSize(ref int __result)
    {
        if (_ready)
        {
            __result = 32;
        }
    }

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
