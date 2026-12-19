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

namespace Sts2CompatBridge.Patches;

public static class ContentFilterLists
{
    private const string BaseLibAssemblyName = "BaseLib";
    private const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly object _lock = new();
    private static int _initialized;

    private static readonly Dictionary<string, List<object>> _snapshots = new(StringComparer.Ordinal);

    private static readonly FieldInfo? _fLobbyModifiers = AccessTools.Field(typeof(StartRunLobby), "_modifiers");
    private static readonly FieldInfo? _fModHelperPools = typeof(ModHelper).GetField("_moddedContentForPools", StaticAny);

    private static readonly MethodInfo? _mFilterModifiers = AccessTools.Method(typeof(ContentFilterLists), nameof(FilterModifiers));

    public static void EnsureInitialized()
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0)
        {
            return;
        }
        try
        {
            BridgeSession.AvailabilityChanged += OnAvailabilityChanged;
        }
        catch (Exception e)
        {
            Log.Error($"[{BridgeSession.ModId}] ContentFilterLists failed to subscribe AvailabilityChanged: {e}");
        }
        ApplyContentFilters();
    }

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

    private static void ApplyContentFilters()
    {
        lock (_lock)
        {
            ApplyBaseLibLists();
            ApplyModHelperPools();
        }
    }

    // ---------------- BaseLib custom content lists ----------------

    private static Assembly? FindBaseLibAssembly()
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

    private static void ApplyBaseLibLists()
    {
        try
        {
            Assembly? asm = FindBaseLibAssembly();
            if (asm == null)
            {
                return;
            }

            Type? dictType = asm.GetType("BaseLib.Patches.Content.CustomContentDictionary");
            if (dictType != null)
            {
                FilterStaticListField(dictType, "CustomCharacters");
                FilterStaticListField(dictType, "CustomEncounters");
                FilterStaticListField(dictType, "CustomAncients");
                FilterStaticListField(dictType, "ActCustomEvents");
                FilterStaticListField(dictType, "SharedCustomEvents");
                FilterStaticListField(dictType, "CustomActs");
            }

            FilterStaticListField(asm, "BaseLib.Patches.Content.ModelDbSharedCardPoolsPatch", "CustomSharedPools");
            FilterStaticListField(asm, "BaseLib.Patches.Content.ModelDbSharedRelicPoolsPatch", "customSharedPools");
            FilterStaticListField(asm, "BaseLib.Patches.Content.ModelDbSharedPotionPoolsPatch", "customSharedPools");
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] ContentFilterLists BaseLib list filtering failed: {e}");
        }
    }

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

    private static void FilterStaticListField(Type type, string fieldName)
    {
        try
        {
            FieldInfo? field = type.GetField(fieldName, StaticAny);
            if (field == null)
            {
                Log.Warn($"[{BridgeSession.ModId}] ContentFilterLists: field {type.FullName}.{fieldName} not found");
                return;
            }
            if (field.GetValue(null) is not IList live)
            {
                return;
            }
            string key = type.FullName + "." + fieldName;
            FilterListInPlace(key, live, IsAllowedEntry);
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] ContentFilterLists: failed filtering {type.FullName}.{fieldName}: {e}");
        }
    }

    private static bool IsAllowedEntry(object? entry)
    {
        if (entry == null)
        {
            return false;
        }
        return BridgeSession.IsTypeAllowed(entry.GetType());
    }

    // ---------------- ModHelper._moddedContentForPools ----------------

    private static void ApplyModHelperPools()
    {
        try
        {
            if (_fModHelperPools?.GetValue(null) is not IDictionary dict)
            {
                return;
            }
            foreach (DictionaryEntry entry in dict)
            {
                try
                {
                    object? content = entry.Value;
                    if (content == null)
                    {
                        continue;
                    }
                    FieldInfo? modelsField = content.GetType().GetField("modelsToAdd", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (modelsField?.GetValue(content) is not IList models)
                    {
                        continue;
                    }
                    string poolKey = entry.Key?.ToString() ?? "<null>";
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

    private static void FilterListInPlace(string key, IList live, Func<object?, bool> isAllowed)
    {
        if (!_snapshots.TryGetValue(key, out List<object>? snapshot))
        {
            snapshot = new List<object>();
            _snapshots[key] = snapshot;
        }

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
        foreach (object item in snapshot)
        {
            if (isAllowed(item))
            {
                desired.Add(item);
            }
        }

        if (SameMembership(live, desired))
        {
            return;
        }

        live.Clear();
        foreach (object item in desired)
        {
            live.Add(item);
        }
        Log.Info($"[{BridgeSession.ModId}] Content filter {key}: kept={desired.Count} pruned={snapshot.Count - desired.Count}");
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

    // ---------------- run modifier filtering ----------------

    /// <summary>
    /// Filters modifier lists for cross-peer determinism: drops deprecated modifiers and any
    /// modifier not allowed across connected peers. Singleplayer (no peers) passes through.
    /// </summary>
    public static List<ModifierModel> FilterModifiers(List<ModifierModel>? modifiers)
    {
        if (BridgeSession.PeerCount == 0)
        {
            return modifiers ?? new List<ModifierModel>();
        }
        if (modifiers == null)
        {
            return new List<ModifierModel>();
        }
        return new List<ModifierModel>(modifiers.Where(m => m != null && m is not DeprecatedModifier && BridgeSession.IsModelAllowed(m)));
    }

    public static void FilterStoredLobbyModifiers(StartRunLobby? lobby)
    {
        try
        {
            if (lobby == null || BridgeSession.PeerCount == 0)
            {
                return;
            }
            if (_fLobbyModifiers?.GetValue(lobby) is not List<ModifierModel> list)
            {
                return;
            }
            int before = list.Count;
            list.RemoveAll(m => m == null || m is DeprecatedModifier || !BridgeSession.IsModelAllowed(m));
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

    private static IEnumerable<CodeInstruction> PrependFilterModifiers(IEnumerable<CodeInstruction> instructions, string context)
    {
        List<CodeInstruction> list = instructions.ToList();
        try
        {
            if (_mFilterModifiers == null)
            {
                Log.Error($"[{BridgeSession.ModId}] {context} transpiler: FilterModifiers lookup failed; skipping");
                return list;
            }
            list.InsertRange(0, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_2),
                new CodeInstruction(OpCodes.Call, _mFilterModifiers),
                new CodeInstruction(OpCodes.Starg_S, (byte)2),
            });
            return list;
        }
        catch (Exception e)
        {
            Log.Error($"[{BridgeSession.ModId}] {context} transpiler failed: {e}");
            return instructions;
        }
    }

    internal static IEnumerable<CodeInstruction> TranspileBeginRunForAllPlayers(IEnumerable<CodeInstruction> instructions)
    {
        return PrependFilterModifiers(instructions, "BeginRunForAllPlayers");
    }

    internal static IEnumerable<CodeInstruction> TranspileBeginRunLocally(IEnumerable<CodeInstruction> instructions)
    {
        return PrependFilterModifiers(instructions, "BeginRunLocally");
    }
}

[HarmonyPatch(typeof(StartRunLobby), "BeginRunForAllPlayers")]
internal static class StartRunLobbyBeginRunForAllPlayersContentFilterPatch
{
    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        return ContentFilterLists.TranspileBeginRunForAllPlayers(instructions);
    }
}

[HarmonyPatch(typeof(StartRunLobby), "BeginRunLocally")]
internal static class StartRunLobbyBeginRunLocallyContentFilterPatch
{
    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        return ContentFilterLists.TranspileBeginRunLocally(instructions);
    }
}

[HarmonyPatch(typeof(StartRunLobby), "HandleModifiersChangedMessage")]
internal static class StartRunLobbyHandleModifiersChangedContentFilterPatch
{
    [HarmonyPostfix]
    private static void Postfix(StartRunLobby __instance)
    {
        ContentFilterLists.FilterStoredLobbyModifiers(__instance);
    }
}

[HarmonyPatch(typeof(StartRunLobby), nameof(StartRunLobby.SetModifiers))]
internal static class StartRunLobbySetModifiersContentFilterPatch
{
    [HarmonyPostfix]
    private static void Postfix(StartRunLobby __instance)
    {
        ContentFilterLists.FilterStoredLobbyModifiers(__instance);
    }
}
