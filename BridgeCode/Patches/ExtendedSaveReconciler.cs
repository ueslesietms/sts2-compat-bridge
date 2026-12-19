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
/// </summary>
public static class ExtendedSaveReconciler
{
    private const string BaseLibAssemblyName = "BaseLib";
    private const string HandlerTypeName = "ExtendedSaveHandlers`2";
    private const string HandlerFullName = "BaseLib.Patches.Saves.ExtendedSaveHandlers`2";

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

    private static readonly object _lock = new();
    private static bool _initialized;

    private sealed class HandlerState
    {
        public required string Key;
        public required PropertyInfo RegisteredSavesProperty;
        public List<object>? Snapshot;
        public List<string>? SnapshotKeys;
    }

    private static Dictionary<string, HandlerState>? _handlers;
    private static Dictionary<string, List<string>>? _snapshots;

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

    public static List<string> CollectEntries()
    {
        lock (_lock)
        {
            return CollectEntriesLocked();
        }
    }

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

                    if (SameMembership(live, desired))
                    {
                        continue;
                    }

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

    private static void EnsureSnapshotLocked(HandlerState state, IList live)
    {
        _snapshots ??= new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (state.Snapshot != null && state.SnapshotKeys != null)
        {
            return;
        }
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

    private static string ComposeKey(string handlerKey, string id) => handlerKey + "|" + id;
}
