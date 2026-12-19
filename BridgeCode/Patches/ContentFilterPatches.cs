using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Unlocks;

namespace Sts2CompatBridge.Patches;

/// <summary>
/// Filters mod-owned content not present on every connected peer out of gameplay pools/collections,
/// so deterministic RNG stays aligned between peers with different mod sets.
/// </summary>
public static class ContentFilterPatches
{
    private static int _activationLogged;

    public static void LogFirstActivation()
    {
        if (Interlocked.Exchange(ref _activationLogged, 1) == 0)
        {
            Log.Info($"[Sts2CompatBridge] content filtering active (peers={BridgeSession.PeerCount})");
        }
    }

    private static void EnsureActivationLogged()
    {
        if (Volatile.Read(ref _activationLogged) == 0)
        {
            LogFirstActivation();
        }
    }

    public static IEnumerable<T> Filter<T>(IEnumerable<T>? src) where T : AbstractModel
    {
        if (src == null)
        {
            return src!;
        }
        if (BridgeSession.PeerCount == 0)
        {
            return src;
        }
        EnsureActivationLogged();
        return src.Where(m => m == null || BridgeSession.IsModelAllowed(m)).ToList();
    }

    public static IEnumerable<EventModel> FilterEvents(ActModel act)
    {
        try
        {
            return Filter<EventModel>(act?.AllEvents);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] FilterEvents failed: {e}");
            try
            {
                return act?.AllEvents ?? Array.Empty<EventModel>();
            }
            catch
            {
                return Array.Empty<EventModel>();
            }
        }
    }

    public static IEnumerable<EventModel> FilterSharedEvents()
    {
        try
        {
            return Filter<EventModel>(ModelDb.AllSharedEvents);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] FilterSharedEvents failed: {e}");
            try
            {
                return ModelDb.AllSharedEvents;
            }
            catch
            {
                return Array.Empty<EventModel>();
            }
        }
    }
}

// ---------------- ModelDb static getters ----------------

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllCharacters), MethodType.Getter)]
internal static class ModelDbAllCharactersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<CharacterModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllCharacters postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllSharedEvents), MethodType.Getter)]
internal static class ModelDbAllSharedEventsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<EventModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllSharedEvents postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllSharedAncients), MethodType.Getter)]
internal static class ModelDbAllSharedAncientsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<AncientEventModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllSharedAncients postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllSharedCardPools), MethodType.Getter)]
internal static class ModelDbAllSharedCardPoolsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<CardPoolModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllSharedCardPools postfix failed: {e}");
        }
    }
}

[HarmonyPatch]
internal static class ModelDbAllSharedRelicPoolsPatch
{
    public static MethodBase TargetMethod() => AccessTools.PropertyGetter(typeof(ModelDb), "AllSharedRelicPools")!;

    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<RelicPoolModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllSharedRelicPools postfix failed: {e}");
        }
    }
}

[HarmonyPatch]
internal static class ModelDbAllSharedPotionPoolsPatch
{
    public static MethodBase TargetMethod() => AccessTools.PropertyGetter(typeof(ModelDb), "AllSharedPotionPools")!;

    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<PotionPoolModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllSharedPotionPools postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.Acts), MethodType.Getter)]
internal static class ModelDbActsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<ActModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.Acts postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.ActsByIndex), MethodType.Getter)]
internal static class ModelDbActsByIndexPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IReadOnlyList<IReadOnlyList<ActModel>> __result)
    {
        try
        {
            if (__result == null || BridgeSession.PeerCount == 0)
            {
                return;
            }
            ContentFilterPatches.LogFirstActivation();
            var filtered = new List<IReadOnlyList<ActModel>>(__result.Count);
            foreach (IReadOnlyList<ActModel>? bucket in __result)
            {
                if (bucket == null)
                {
                    continue;
                }
                List<ActModel> allowed = ContentFilterPatches.Filter(bucket).ToList();
                if (allowed.Count > 0)
                {
                    filtered.Add(allowed);
                }
            }
            __result = filtered;
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.ActsByIndex postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllCards), MethodType.Getter)]
internal static class ModelDbAllCardsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<CardModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllCards postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllRelics), MethodType.Getter)]
internal static class ModelDbAllRelicsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<RelicModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllRelics postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllPotions), MethodType.Getter)]
internal static class ModelDbAllPotionsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<PotionModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllPotions postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllEvents), MethodType.Getter)]
internal static class ModelDbAllEventsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<EventModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllEvents postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllEncounters), MethodType.Getter)]
internal static class ModelDbAllEncountersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<EncounterModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllEncounters postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllAncients), MethodType.Getter)]
internal static class ModelDbAllAncientsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<AncientEventModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllAncients postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllCardPools), MethodType.Getter)]
internal static class ModelDbAllCardPoolsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<CardPoolModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllCardPools postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllPotionPools), MethodType.Getter)]
internal static class ModelDbAllPotionPoolsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<PotionPoolModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllPotionPools postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllRelicPools), MethodType.Getter)]
internal static class ModelDbAllRelicPoolsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<RelicPoolModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllRelicPools postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllCharacterCardPools), MethodType.Getter)]
internal static class ModelDbAllCharacterCardPoolsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<CardPoolModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllCharacterCardPools postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllCharacterPotionPools), MethodType.Getter)]
internal static class ModelDbAllCharacterPotionPoolsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<PotionPoolModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllCharacterPotionPools postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllCharacterRelicPools), MethodType.Getter)]
internal static class ModelDbAllCharacterRelicPoolsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<RelicPoolModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.AllCharacterRelicPools postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.CharacterRelicPools), MethodType.Getter)]
internal static class ModelDbCharacterRelicPoolsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<RelicPoolModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.CharacterRelicPools postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.GoodModifiers), MethodType.Getter)]
internal static class ModelDbGoodModifiersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IReadOnlyList<ModifierModel> __result)
    {
        try
        {
            if (__result == null || BridgeSession.PeerCount == 0)
            {
                return;
            }
            __result = ContentFilterPatches.Filter(__result).ToList();
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.GoodModifiers postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.BadModifiers), MethodType.Getter)]
internal static class ModelDbBadModifiersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IReadOnlyList<ModifierModel> __result)
    {
        try
        {
            if (__result == null || BridgeSession.PeerCount == 0)
            {
                return;
            }
            __result = ContentFilterPatches.Filter(__result).ToList();
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ModelDb.BadModifiers postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.MutuallyExclusiveModifiers), MethodType.Getter)]
internal static class ModelDbMutuallyExclusiveModifiersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IReadOnlyList<IReadOnlySet<ModifierModel>> __result)
    {
        try
        {
            if (__result == null || BridgeSession.PeerCount == 0)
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
                    if (m == null || BridgeSession.IsModelAllowed(m))
                    {
                        if (m != null)
                        {
                            allowed.Add(m);
                        }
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
            Log.Error($"[Sts2CompatBridge] ModelDb.MutuallyExclusiveModifiers postfix failed: {e}");
        }
    }
}

// ---------------- Pool model instance getters ----------------

[HarmonyPatch(typeof(CardPoolModel), nameof(CardPoolModel.AllCards), MethodType.Getter)]
internal static class CardPoolModelAllCardsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<CardModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] CardPoolModel.AllCards postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(RelicPoolModel), nameof(RelicPoolModel.AllRelics), MethodType.Getter)]
internal static class RelicPoolModelAllRelicsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<RelicModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] RelicPoolModel.AllRelics postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(PotionPoolModel), nameof(PotionPoolModel.AllPotions), MethodType.Getter)]
internal static class PotionPoolModelAllPotionsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<PotionModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] PotionPoolModel.AllPotions postfix failed: {e}");
        }
    }
}

// ---------------- ActModel instance getters ----------------

[HarmonyPatch(typeof(ActModel), nameof(ActModel.AllEncounters), MethodType.Getter)]
internal static class ActModelAllEncountersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<EncounterModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ActModel.AllEncounters postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ActModel), nameof(ActModel.AllWeakEncounters), MethodType.Getter)]
internal static class ActModelAllWeakEncountersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<EncounterModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ActModel.AllWeakEncounters postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ActModel), nameof(ActModel.AllRegularEncounters), MethodType.Getter)]
internal static class ActModelAllRegularEncountersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<EncounterModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ActModel.AllRegularEncounters postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ActModel), nameof(ActModel.AllEliteEncounters), MethodType.Getter)]
internal static class ActModelAllEliteEncountersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<EncounterModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ActModel.AllEliteEncounters postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(ActModel), nameof(ActModel.AllBossEncounters), MethodType.Getter)]
internal static class ActModelAllBossEncountersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<EncounterModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ActModel.AllBossEncounters postfix failed: {e}");
        }
    }
}

// ---------------- ActModel.GenerateRooms transpiler (AllEvents) ----------------

[HarmonyPatch(typeof(ActModel), nameof(ActModel.GenerateRooms), new Type[] { typeof(Rng), typeof(UnlockState), typeof(bool), typeof(bool) })]
internal static class ActModelGenerateRoomsTranspiler
{
    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        List<CodeInstruction> list = instructions.ToList();
        try
        {
            MethodInfo? fromEvents = AccessTools.PropertyGetter(typeof(ActModel), nameof(ActModel.AllEvents));
            MethodInfo? fromShared = AccessTools.PropertyGetter(typeof(ModelDb), nameof(ModelDb.AllSharedEvents));
            MethodInfo? toEvents = AccessTools.Method(typeof(ContentFilterPatches), nameof(ContentFilterPatches.FilterEvents));
            MethodInfo? toShared = AccessTools.Method(typeof(ContentFilterPatches), nameof(ContentFilterPatches.FilterSharedEvents));
            if (toEvents == null || toShared == null)
            {
                Log.Error("[Sts2CompatBridge] ActModel.GenerateRooms transpiler: method lookup failed; skipping");
                return list;
            }
            int replacedEvents = 0;
            int replacedShared = 0;
            for (int i = 0; i < list.Count; i++)
            {
                CodeInstruction ins = list[i];
                if (ins.opcode != OpCodes.Call && ins.opcode != OpCodes.Callvirt)
                {
                    continue;
                }
                if (ins.operand is not MethodInfo mi)
                {
                    continue;
                }
                if (mi.Name == "get_AllEvents" && mi.DeclaringType == typeof(ActModel) && (fromEvents == null || mi == fromEvents || mi.DeclaringType == fromEvents.DeclaringType))
                {
                    ins.opcode = OpCodes.Call;
                    ins.operand = toEvents;
                    replacedEvents++;
                }
                else if (mi.Name == "get_AllSharedEvents" && mi.DeclaringType == typeof(ModelDb) && (fromShared == null || mi == fromShared || mi.DeclaringType == fromShared.DeclaringType))
                {
                    ins.opcode = OpCodes.Call;
                    ins.operand = toShared;
                    replacedShared++;
                }
            }
            Log.Info($"[Sts2CompatBridge] ActModel.GenerateRooms transpiler: replaced AllEvents={replacedEvents}, AllSharedEvents={replacedShared}");
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ActModel.GenerateRooms transpiler failed: {e}");
        }
        return list;
    }
}

// ---------------- UnlockState getters ----------------

[HarmonyPatch(typeof(UnlockState), nameof(UnlockState.Characters), MethodType.Getter)]
internal static class UnlockStateCharactersPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<CharacterModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] UnlockState.Characters postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(UnlockState), nameof(UnlockState.SharedAncients), MethodType.Getter)]
internal static class UnlockStateSharedAncientsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref IEnumerable<AncientEventModel> __result)
    {
        try
        {
            __result = ContentFilterPatches.Filter(__result);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] UnlockState.SharedAncients postfix failed: {e}");
        }
    }
}

// ---------------- RestSiteOption.Generate ----------------

[HarmonyPatch(typeof(RestSiteOption), nameof(RestSiteOption.Generate))]
internal static class RestSiteOptionGeneratePatch
{
    [HarmonyPostfix]
    private static void Postfix(ref List<RestSiteOption> __result)
    {
        try
        {
            if (__result == null || BridgeSession.PeerCount == 0)
            {
                return;
            }
            bool anyRemoved = false;
            foreach (RestSiteOption? opt in __result)
            {
                if (opt != null && !BridgeSession.IsTypeAllowed(opt.GetType()))
                {
                    anyRemoved = true;
                    break;
                }
            }
            if (!anyRemoved)
            {
                return;
            }
            ContentFilterPatches.LogFirstActivation();
            var filtered = new List<RestSiteOption>(__result.Count);
            foreach (RestSiteOption? opt in __result)
            {
                if (opt == null || BridgeSession.IsTypeAllowed(opt.GetType()))
                {
                    filtered.Add(opt!);
                }
            }
            __result = filtered;
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] RestSiteOption.Generate postfix failed: {e}");
        }
    }
}
