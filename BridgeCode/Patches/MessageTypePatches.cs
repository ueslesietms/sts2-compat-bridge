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

internal static class TypeCacheRebuilder
{
    private static readonly Assembly BaseAssembly = typeof(MessageTypes).Assembly;
    private static readonly Assembly BridgeAssembly = typeof(BridgeSession).Assembly;
    private static readonly object RebuildLock = new();

    internal static void RebuildMessageTypes()
    {
        lock (RebuildLock)
        {
            try
            {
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

    private static void RebuildInner<TBase>(object? cache, FieldInfo cacheField, IEnumerable<Type> types, bool logManifestId) where TBase : class
    {
        Type cacheType = typeof(NetTypeCache<TBase>);
        FieldInfo? idToTypeField = cacheType.GetField("_idToType", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo? typeToIdField = cacheType.GetField("_typeToId", BindingFlags.Instance | BindingFlags.NonPublic);
        if (idToTypeField == null || typeToIdField == null)
        {
            Log.Error($"[{BridgeSession.ModId}] NetTypeCache<{typeof(TBase).Name}> fields not found; skipping rebuild");
            return;
        }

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

        List<Type> baseTypes = all
            .Where(t => t.Assembly == BaseAssembly)
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ThenBy(t => t.FullName ?? string.Empty, StringComparer.Ordinal)
            .ToList();
        List<Type> bridgeTypes = all
            .Where(t => t.Assembly == BridgeAssembly)
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ThenBy(t => t.FullName ?? string.Empty, StringComparer.Ordinal)
            .ToList();
        // Other mod types: only include types whose owning mod is allowed on every connected peer.
        // Ordering by (mod id, type FullName) is deterministic across peers.
        List<Type> otherTypes = all
            .Where(t => t.Assembly != BaseAssembly && t.Assembly != BridgeAssembly)
            .Select(t => (t, mod: BridgeSession.GetOwningModId(t.Assembly) ?? string.Empty))
            .Where(x => BridgeSession.IsModAllowed(x.mod))
            .OrderBy(x => x.mod, StringComparer.Ordinal)
            .ThenBy(x => x.t.FullName ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(x => x.t.Name, StringComparer.Ordinal)
            .Select(x => x.t)
            .ToList();

        var ordered = new List<Type>(baseTypes.Count + bridgeTypes.Count + otherTypes.Count);
        ordered.AddRange(baseTypes);
        ordered.AddRange(bridgeTypes);
        ordered.AddRange(otherTypes);

        object? target = cache;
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
        var newList = new List<Type>(ordered);
        var newDict = new Dictionary<Type, int>(ordered.Count);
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

[HarmonyPatch(typeof(MessageTypes), nameof(MessageTypes.Initialize))]
public static class MessageTypesInitializePatch
{
    [HarmonyPostfix]
    public static void Postfix()
    {
        MessageTypeRebuilder.Hook();
        // Safe point: ModManager finished loading and ModelDb/ModeId caches are initialized.
        Sts2CompatBridge.Patches.ContentFilterGapPatches.EnsureInitialized();
        TypeCacheRebuilder.RebuildMessageTypes();
    }
}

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
