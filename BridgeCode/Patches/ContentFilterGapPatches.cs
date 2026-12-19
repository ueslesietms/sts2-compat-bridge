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
/// </summary>
public static class ContentFilterGapPatches
{
    private static int _initialized;
    private static Harmony? _manualHarmony;

    private static readonly MethodInfo? _mFilterModifiersReadOnly =
        AccessTools.Method(typeof(ContentFilterGapPatches), nameof(FilterModifiersReadOnly));

    /// <summary>
    /// Manual runtime patching for BaseLib / per-subclass ActModel methods + hook subscriber filtering.
    /// Must be called once from MainFile.Initialize (after or before PatchAll; both are fine).
    /// </summary>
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
            Log.Error($"[{BridgeSession.ModId}] ContentFilterGapPatches failed to subscribe AvailabilityChanged: {e}");
        }
        try
        {
            ModHelperHookSubscriberFilter.Apply();
        }
        catch (Exception e)
        {
            Log.Error($"[{BridgeSession.ModId}] ContentFilterGapPatches initial hook filtering failed: {e}");
        }
        try
        {
            _manualHarmony = new Harmony(BridgeSession.ModId + ".gaps");
        }
        catch (Exception e)
        {
            Log.Error($"[{BridgeSession.ModId}] ContentFilterGapPatches failed to create Harmony instance: {e}");
            return;
        }
        try
        {
            ContentFilterGapRuntimePatches.PatchActGetUnlockedAncients(_manualHarmony);
        }
        catch (Exception e)
        {
            Log.Error($"[{BridgeSession.ModId}] ContentFilterGapPatches GetUnlockedAncients patching failed: {e}");
        }
        try
        {
            ContentFilterGapRuntimePatches.PatchBaseLibModelDbPatches(_manualHarmony);
        }
        catch (Exception e)
        {
            Log.Error($"[{BridgeSession.ModId}] ContentFilterGapPatches BaseLib ModelDbPatches patching failed: {e}");
        }
    }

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
            Log.Error($"[{BridgeSession.ModId}] {context} transpiler failed: {e}");
            return instructions;
        }
    }

    internal static IEnumerable<CodeInstruction> TranspileCreateForNewRun(IEnumerable<CodeInstruction> instructions)
    {
        return PrependFilterModifiers(instructions, "RunState.CreateForNewRun");
    }

    internal static IEnumerable<CodeInstruction> TranspileCreateShared(IEnumerable<CodeInstruction> instructions)
    {
        return PrependFilterModifiers(instructions, "RunState.CreateShared");
    }
}

// ---------------- RunState.CreateForNewRun / CreateShared modifier filtering ----------------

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
    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        return ContentFilterGapPatches.TranspileCreateForNewRun(instructions);
    }
}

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
    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        return ContentFilterGapPatches.TranspileCreateShared(instructions);
    }
}

// ---------------- ModelDb missing getters ----------------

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

[HarmonyPatch(typeof(ActModel), nameof(ActModel.SetSharedAncientSubset))]
internal static class ActModelSetSharedAncientSubsetContentFilterGapPatch
{
    [HarmonyPrefix]
    private static void Prefix(ref List<AncientEventModel> sharedAncientSubset)
    {
        try
        {
            if (sharedAncientSubset == null || BridgeSession.PeerCount == 0)
            {
                return;
            }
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

public static class ContentFilterGapRuntimePatches
{
    private const string BaseLibAssemblyName = "BaseLib";
    private const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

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

    private static void BaseLibMutuallyExclusiveModifiersPostfix(ref IReadOnlyList<IReadOnlySet<ModifierModel>> __result)
    {
        try
        {
            if (__result == null || BridgeSession.PeerCount == 0)
            {
                return;
            }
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

internal static class ModHelperHookSubscriberFilter
{
    private const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly object _lock = new();
    private static readonly Dictionary<string, List<object>> _snapshots = new(StringComparer.Ordinal);

    private static readonly FieldInfo? _fRunHookSubscribers =
        typeof(ModHelper).GetField("_runHookSubscribers", StaticAny);
    private static readonly FieldInfo? _fCombatHookSubscribers =
        typeof(ModHelper).GetField("_combatHookSubscribers", StaticAny);

    internal static void Apply()
    {
        lock (_lock)
        {
            FilterField("run", _fRunHookSubscribers);
            FilterField("combat", _fCombatHookSubscribers);
        }
    }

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
            if (SameMembership(live, desired))
            {
                return;
            }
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
