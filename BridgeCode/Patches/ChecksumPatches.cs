using System;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Game;

namespace Sts2CompatBridge.Patches;

/// <summary>
/// Cross-mod peers can legitimately produce different NetFullCombatState bytes even with identical
/// gameplay (e.g. BaseLib SavedSpireField props exist on only one side's cards), so the checksum
/// comparison would flag false state divergence and make the host kick the client.
/// Skip the comparison whenever a bridged peer is present; singleplayer stays untouched.
/// </summary>
[HarmonyPatch(typeof(ChecksumTracker), "CompareChecksums")]
public static class ChecksumComparePatch
{
    private static int _skippedLogged;

    [HarmonyPrefix]
    public static bool Prefix()
    {
        if (BridgeSession.PeerCount <= 0)
        {
            return true;
        }
        if (System.Threading.Interlocked.Exchange(ref _skippedLogged, 1) == 0)
        {
            Log.Info($"[{BridgeSession.ModId}] ChecksumTracker comparison disabled for cross-mod session (peer count {BridgeSession.PeerCount})");
        }
        return false;
    }
}

/// <summary>
/// Belt and braces: never let a StateDivergence message kick/disconnect anyone while bridged peers
/// are connected. Keeps the vanilla state dump logging path intact.
/// </summary>
[HarmonyPatch(typeof(ChecksumTracker), "OnReceivedStateDivergenceMessage")]
public static class ChecksumDivergenceReceivedPatch
{
    [HarmonyPrefix]
    public static bool Prefix()
    {
        return BridgeSession.PeerCount <= 0;
    }
}
