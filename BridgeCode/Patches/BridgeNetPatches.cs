using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;

namespace Sts2CompatBridge.Patches;

internal static class BridgeNetHelpers
{
    internal static readonly Dictionary<ulong, BridgeManifestMessage> Known = new();
    internal static readonly object KnownLock = new();
    internal static NetHostGameService? HostService;

    private static readonly ConditionalWeakTable<object, object> Registered = new();
    private static readonly object RegisterLock = new();

    private static int _loggedVersionOverride;

    internal static void LogVersionOverrideOnce()
    {
        if (System.Threading.Interlocked.Exchange(ref _loggedVersionOverride, 1) == 0)
        {
            Log.Info($"[{BridgeSession.ModId}] LocalDefault patched: fixed idDatabaseHash=0x{BridgeSession.FixedHash:X8}, mod lists cleared");
        }
    }

    internal static void EnsureHandlerRegistered(INetGameService service)
    {
        if (service == null)
        {
            return;
        }
        lock (RegisterLock)
        {
            if (Registered.TryGetValue(service, out _))
            {
                return;
            }
            service.RegisterMessageHandler<BridgeManifestMessage>(OnManifestMessage);
            Registered.Add(service, new object());
        }
    }

    internal static BridgeManifestMessage BuildLocalManifest(INetGameService service)
    {
        BridgeManifestMessage msg = BridgeSession.BuildLocalManifest();
        msg.ownerId = service != null ? service.NetId : 0UL;
        return msg;
    }

    private static readonly HashSet<ulong> _mismatchLogged = new();

    internal static void OnManifestMessage(BridgeManifestMessage msg, ulong senderId)
    {
        // The host relays other peers' manifests with its own envelope senderId, so trust the payload ownerId.
        ulong owner = msg.ownerId != 0 ? msg.ownerId : senderId;
        if (msg.protocolVersion != BridgeManifestMessage.CurrentProtocolVersion)
        {
            bool first;
            lock (KnownLock)
            {
                first = _mismatchLogged.Add(owner);
            }
            if (first)
            {
                Log.Error($"[{BridgeSession.ModId}] protocol version mismatch from peer {owner}: peer speaks v{msg.protocolVersion}, we expect v{BridgeManifestMessage.CurrentProtocolVersion}. Install the same Sts2CompatBridge version on BOTH sides; ignoring this peer's manifest.");
            }
            return;
        }
        lock (KnownLock)
        {
            Known[owner] = msg;
        }
        BridgeSession.OnPeerManifest(owner, msg.playerName, msg.characterIds, msg.characterTitles, msg.characterDescriptions, msg.characterModIds, msg.characterModNames, msg.modIds, msg.extSaveEntries);
        Log.Info($"[{BridgeSession.ModId}] manifest from peer {owner} ({msg.playerName ?? "?"}) (envelope {senderId}): {msg.characterIds?.Count ?? 0} characters, {msg.modIds?.Count ?? 0} mods, {msg.extSaveEntries?.Count ?? 0} ext-save entries");
        // On the host, relay a client's manifest to all other ready clients (3+ player lobbies).
        // The payload keeps the original ownerId so recipients attribute it correctly.
        try
        {
            var host = HostService;
            if (host != null && owner != host.NetId && host.IsConnected)
            {
                host.SendMessage(msg);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] host relay of manifest from {owner} failed: {e.Message}");
        }
    }

    internal static void RemovePeer(ulong peerId)
    {
        lock (KnownLock)
        {
            Known.Remove(peerId);
        }
        BridgeSession.OnPeerDisconnected(peerId);
    }

    internal static void ClearAllPeers()
    {
        lock (KnownLock)
        {
            Known.Clear();
        }
        BridgeSession.ResetPeers();
    }
}

[HarmonyPatch(typeof(PeerVersionInfo), nameof(PeerVersionInfo.LocalDefault))]
public static class PeerVersionInfoLocalDefaultPatch
{
    [HarmonyPostfix]
    public static void Postfix(ref PeerVersionInfo __result)
    {
        __result.idDatabaseHash = BridgeSession.FixedHash;
        __result.gameplayAffectingMods = null;
        __result.otherMods = null;
        BridgeNetHelpers.LogVersionOverrideOnce();
    }
}

[HarmonyPatch(typeof(HandshakeManager), "TryReadHandshakeMessage")]
public static class HandshakeManagerTryReadPatch
{
    [HarmonyPostfix]
    public static void Postfix(ulong __0, ref HandshakeResult __result)
    {
        if (__result.status != HandshakeStatus.VersionMismatch && __result.status != HandshakeStatus.ModMismatch)
        {
            return;
        }

        PeerVersionInfo? info = __result.remoteVersionInfo;
        string version = info.HasValue ? (info.Value.version ?? "<null>") : "<null>";
        string branch = info.HasValue ? info.Value.branch.ToString() : "<null>";
        string hash = info.HasValue ? $"0x{info.Value.idDatabaseHash:X8}" : "<null>";
        Log.Warn($"[{BridgeSession.ModId}] overriding handshake {__result.status} for peer {__0}: remote version={version} branch={branch} hash={hash}");

        __result.status = HandshakeStatus.Success;
    }
}

[HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.HandshakeSucceeded))]
public static class NetHostHandshakeSucceededPatch
{
    [HarmonyPostfix]
    public static void Postfix(NetHostGameService __instance)
    {
        BridgeNetHelpers.HostService = __instance;
        BridgeNetHelpers.EnsureHandlerRegistered(__instance);
    }
}

[HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.SetPeerReadyForBroadcasting))]
public static class NetHostPeerReadyPatch
{
    [HarmonyPostfix]
    public static void Postfix(NetHostGameService __instance, ulong __0)
    {
        BridgeNetHelpers.EnsureHandlerRegistered(__instance);
        ulong peerId = __0;
        try
        {
            __instance.SendMessage(BridgeNetHelpers.BuildLocalManifest(__instance), peerId);

            List<KeyValuePair<ulong, BridgeManifestMessage>> snapshot;
            lock (BridgeNetHelpers.KnownLock)
            {
                snapshot = new List<KeyValuePair<ulong, BridgeManifestMessage>>(BridgeNetHelpers.Known);
            }
            foreach (var kv in snapshot)
            {
                if (kv.Key != peerId)
                {
                    __instance.SendMessage(kv.Value, peerId);
                }
            }

            BridgeManifestMessage peerManifest = default;
            bool hasPeer;
            lock (BridgeNetHelpers.KnownLock)
            {
                hasPeer = BridgeNetHelpers.Known.TryGetValue(peerId, out peerManifest);
            }
            if (hasPeer)
            {
                __instance.SendMessage(peerManifest);
            }
        }
        catch (Exception e)
        {
            Log.Error($"[{BridgeSession.ModId}] SetPeerReadyForBroadcasting manifest exchange failed for peer {peerId}: {e}");
        }
    }
}

[HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.OnPeerDisconnected))]
public static class NetHostPeerDisconnectedPatch
{
    [HarmonyPostfix]
    public static void Postfix(ulong __0)
    {
        BridgeNetHelpers.RemovePeer(__0);
    }
}

[HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.OnDisconnected))]
public static class NetHostDisconnectedPatch
{
    [HarmonyPostfix]
    public static void Postfix()
    {
        BridgeNetHelpers.ClearAllPeers();
    }
}

[HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.HandshakeSucceeded))]
public static class NetClientHandshakeSucceededPatch
{
    [HarmonyPostfix]
    public static void Postfix(NetClientGameService __instance)
    {
        BridgeNetHelpers.EnsureHandlerRegistered(__instance);
        try
        {
            __instance.SendMessage(BridgeNetHelpers.BuildLocalManifest(__instance));
        }
        catch (Exception e)
        {
            Log.Error($"[{BridgeSession.ModId}] client manifest send failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.OnDisconnectedFromHost))]
public static class NetClientDisconnectedFromHostPatch
{
    [HarmonyPostfix]
    public static void Postfix()
    {
        BridgeNetHelpers.ClearAllPeers();
    }
}
