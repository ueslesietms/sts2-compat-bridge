// bridge 自身的网络补丁（联机兼容桥的核心握手/manifest 逻辑）。
// 解决的问题：不同玩家本地安装的 mod/游戏版本可能不同，原版握手会因 idDatabaseHash 或 mod 列表不一致
// 直接判定 VersionMismatch/ModMismatch 而拒绝连接。本文件通过：
// 1) 伪造本地版本信息（固定数据库 hash、清空 mod 列表）并把握手不匹配结果强制改为成功；
// 2) 在握手成功/对端 ready 时注册并交换 BridgeManifestMessage（角色、mod、扩展存档条目等），
//    由主机向其他客户端转发，使桥接层能自行比对并补齐差异；
// 3) 在断线时清理对端记录，避免残留旧数据。
// Bridge's own network patches (core handshake/manifest logic of the multiplayer compatibility bridge).
// Problem solved: players may have different locally installed mods/game versions; the vanilla handshake
// would reject the connection with VersionMismatch/ModMismatch due to idDatabaseHash or mod list mismatch. This file:
// 1) Fakes local version info (fixed database hash, cleared mod lists) and forces handshake mismatch results to success;
// 2) Registers and exchanges BridgeManifestMessage on handshake success/peer ready (characters, mods, ext-save entries, etc.),
//    relayed by the host to other clients so the bridge layer can compare and fill differences itself;
// 3) Cleans up peer records on disconnect to avoid stale data.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;

namespace Sts2CompatBridge.Patches;

// bridge 网络逻辑的共享状态与辅助方法（manifest 缓存、协议处理注册、主机转发）。
// Shared state and helper methods for bridge network logic (manifest cache, protocol handler registration, host relay).
internal static class BridgeNetHelpers
{
    // 已知对端 manifest：key 为对端 ownerId；读写必须持有 KnownLock。
    // Known peer manifests: key is the peer's ownerId; reads/writes must hold KnownLock.
    internal static readonly Dictionary<ulong, BridgeManifestMessage> Known = new();
    internal static readonly object KnownLock = new();
    // 当前主机服务实例；仅主机侧非空，用于把客户端 manifest 广播给其他客户端。
    // Current host service instance; non-null only on the host side, used to broadcast a client's manifest to other clients.
    internal static NetHostGameService? HostService;

    // 用弱表记录已注册过 manifest 处理器的服务实例，避免同一实例重复注册，也不阻止其被 GC。
    // Weak table tracking service instances already registered with the manifest handler, avoiding duplicate registration on the same instance without preventing GC.
    private static readonly ConditionalWeakTable<object, object> Registered = new();
    private static readonly object RegisterLock = new();

    // LocalDefault 覆盖日志只打一次的原子标记。
    // Atomic flag ensuring the LocalDefault override log is printed only once.
    private static int _loggedVersionOverride;

    internal static void LogVersionOverrideOnce()
    {
        if (System.Threading.Interlocked.Exchange(ref _loggedVersionOverride, 1) == 0)
        {
            Log.Info($"[{BridgeSession.ModId}] LocalDefault patched: fixed idDatabaseHash=0x{BridgeSession.FixedHash:X8}, mod lists cleared");
        }
    }

    // 给指定网络服务注册 BridgeManifestMessage 处理器（幂等，按实例去重）。
    // Register the BridgeManifestMessage handler on the given network service (idempotent, deduplicated per instance).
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

    // 构造本地 manifest，并用当前服务的 NetId 填充 ownerId（本地 BuildLocalManifest 拿不到连接层 id）；
    // service 为空时退化为 0。
    // Build the local manifest and fill ownerId from the current service's NetId (the local BuildLocalManifest cannot access the connection-layer id);
    // falls back to 0 when service is null.
    internal static BridgeManifestMessage BuildLocalManifest(INetGameService service)
    {
        BridgeManifestMessage msg = BridgeSession.BuildLocalManifest();
        msg.ownerId = service != null ? service.NetId : 0UL;
        return msg;
    }

    // 记录已告警过协议版本不匹配的对端，防止重复刷错误日志。
    // Tracks peers already warned about a protocol version mismatch to prevent repeated error log spam.
    private static readonly HashSet<ulong> _mismatchLogged = new();

    internal static void OnManifestMessage(BridgeManifestMessage msg, ulong senderId)
    {
        // The host relays other peers' manifests with its own envelope senderId, so trust the payload ownerId.
        ulong owner = msg.ownerId != 0 ? msg.ownerId : senderId;
        // 协议版本不一致时无法正确解析后续字段，忽略该对端并提示双端安装同一版本。
        // When protocol versions differ, later fields cannot be parsed correctly; ignore the peer and tell both sides to install the same version.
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
            // 仅主机转发，且排除主机自己的 manifest；IsConnected 防止已断线时发送报错。
            // Relay only on the host and exclude the host's own manifest; IsConnected prevents send errors after disconnect.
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

    // 对端断线：从已知表移除并通知会话层清理其角色/存档映射。
    // Peer disconnected: remove from the known table and notify the session layer to clean up its character/save mappings.
    internal static void RemovePeer(ulong peerId)
    {
        lock (KnownLock)
        {
            Known.Remove(peerId);
        }
        BridgeSession.OnPeerDisconnected(peerId);
    }

    // 在主机发出带 SerializableRun（含 BaseLib 扩展存档数据）的载荷前，先把本端 manifest（和其他已知对端 manifest）
    // 单播给该 peer。原因：BaseLib 的扩展存档条目会按 RegisteredSaves 列表顺序写进 SerializableRun，
    // 主机收到客户端 manifest 后已经裁到交集，而客户端若还没收到主机 manifest 就按自己未裁的完整列表去读，
    // 流会错位（表现为 Unknown ModelId + OutOfMemoryException 丢包 → 超时）。
    // Before the host sends a payload carrying a SerializableRun (which embeds BaseLib extended-save data) to a peer,
    // unicast the local manifest (and known peer manifests) to that peer first. Reason: BaseLib writes extended-save entries
    // into SerializableRun in RegisteredSaves order; the host has already pruned to the intersection after receiving the
    // client's manifest, but a client that hasn't received the host's manifest yet would read with its full unpruned list,
    // misaligning the stream (seen as Unknown ModelId + OutOfMemoryException dropped packet -> timeout).
    internal static void SendManifestsToPeer(ulong peerId)
    {
        var host = HostService;
        if (host == null)
        {
            return;
        }
        try
        {
            EnsureHandlerRegistered(host);
            host.SendMessage(BuildLocalManifest(host), peerId);
            List<KeyValuePair<ulong, BridgeManifestMessage>> snapshot;
            lock (KnownLock)
            {
                snapshot = new List<KeyValuePair<ulong, BridgeManifestMessage>>(Known);
            }
            foreach (var kv in snapshot)
            {
                if (kv.Key != peerId)
                {
                    host.SendMessage(kv.Value, peerId);
                }
            }
        }
        catch (Exception e)
        {
            Log.Error($"[{BridgeSession.ModId}] SendManifestsToPeer failed for peer {peerId}: {e}");
        }
    }

    // 整体断线/重连：清空所有对端状态并重置会话层。
    // Full disconnect/reconnect: clear all peer state and reset the session layer.
    internal static void ClearAllPeers()
    {
        lock (KnownLock)
        {
            Known.Clear();
        }
        BridgeSession.ResetPeers();
    }
}

// PeerVersionInfo.LocalDefault 的 postfix：本端握手时对外通告的默认版本信息里，
// 固定 idDatabaseHash 并清空 gameplayAffectingMods/otherMods，绕过原版版本与 mod 列表的一致性校验。
// Postfix for PeerVersionInfo.LocalDefault: in the default version info advertised during handshake,
// fix idDatabaseHash and clear gameplayAffectingMods/otherMods to bypass the vanilla version and mod-list consistency checks.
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

// HandshakeManager.TryReadHandshakeMessage 的 postfix（__0 为对端 id）：
// 原方法读完握手消息后若判定 VersionMismatch/ModMismatch，这里记录对端版本详情并强制改为 Success，
// 让连接继续，之后靠 bridge manifest 自行交换信息。
// Postfix for HandshakeManager.TryReadHandshakeMessage (__0 is the peer id):
// after the original method reads the handshake message, if it reports VersionMismatch/ModMismatch, log the peer's version details and force it to Success,
// letting the connection continue and leaving information exchange to the bridge manifest.
[HarmonyPatch(typeof(HandshakeManager), "TryReadHandshakeMessage")]
public static class HandshakeManagerTryReadPatch
{
    [HarmonyPostfix]
    public static void Postfix(ulong __0, ref HandshakeResult __result)
    {
        // 仅处理版本/mod 不匹配；其他失败（如网络错误）保持原样。
        // Only handle version/mod mismatch; leave other failures (e.g. network errors) untouched.
        if (__result.status != HandshakeStatus.VersionMismatch && __result.status != HandshakeStatus.ModMismatch)
        {
            return;
        }

        PeerVersionInfo? info = __result.remoteVersionInfo;
        // Nullable 取值前先判 HasValue，避免对端未附带版本信息时抛异常。
        // Check HasValue before reading the nullable to avoid exceptions when the peer sent no version info.
        string version = info.HasValue ? (info.Value.version ?? "<null>") : "<null>";
        string branch = info.HasValue ? info.Value.branch.ToString() : "<null>";
        string hash = info.HasValue ? $"0x{info.Value.idDatabaseHash:X8}" : "<null>";
        Log.Warn($"[{BridgeSession.ModId}] overriding handshake {__result.status} for peer {__0}: remote version={version} branch={branch} hash={hash}");

        __result.status = HandshakeStatus.Success;
    }
}

// 主机握手成功后的 postfix：缓存主机服务引用并注册 manifest 处理器。
// Postfix after host handshake success: cache the host service reference and register the manifest handler.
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

// NetHostGameService.SetPeerReadyForBroadcasting 的 postfix（__0 为刚就绪、可接收广播的对端 id）：
// 做一次 manifest 同步——把本端 manifest 和新对端已知的其他对端 manifest 发给它，
// 同时把它自己的 manifest 广播给所有对端（适用于 3 人及以上大厅）。
// Postfix for NetHostGameService.SetPeerReadyForBroadcasting (__0 is the newly ready peer id that can receive broadcasts):
// Perform a manifest sync: send the local manifest and other peers' manifests already known to the host to the new peer,
// and also broadcast its own manifest to all peers (for 3+ player lobbies).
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
            // 单播本端 manifest 给刚 ready 的对端。
            // Unicast the local manifest to the newly ready peer.
            __instance.SendMessage(BridgeNetHelpers.BuildLocalManifest(__instance), peerId);

            List<KeyValuePair<ulong, BridgeManifestMessage>> snapshot;
            lock (BridgeNetHelpers.KnownLock)
            {
                // 持锁拷贝快照，避免遍历时 OnManifestMessage 并发修改 Known 导致集合异常。
                // Copy a snapshot while holding the lock to avoid collection exceptions when OnManifestMessage concurrently modifies Known during iteration.
                snapshot = new List<KeyValuePair<ulong, BridgeManifestMessage>>(BridgeNetHelpers.Known);
            }
            // 把其他已知对端的 manifest 也补发给新对端。
            // Also send manifests of other known peers to the new peer.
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
            // 若该对端的 manifest 已到达主机，则广播给其他已就绪对端，让所有人互相认识。
            // If this peer's manifest has already arrived at the host, broadcast it to other ready peers so everyone knows each other.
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

// 主机收到对端断线通知后的 postfix（__0 为对端 id）：移除该对端 manifest 并通知会话层。
// Postfix after the host receives a peer disconnect notice (__0 is the peer id): remove that peer's manifest and notify the session layer.
[HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.OnPeerDisconnected))]
public static class NetHostPeerDisconnectedPatch
{
    [HarmonyPostfix]
    public static void Postfix(ulong __0)
    {
        BridgeNetHelpers.RemovePeer(__0);
    }
}

// 主机关闭连接后的 postfix：清空所有对端状态。
// Postfix after the host closes the connection: clear all peer state.
[HarmonyPatch(typeof(NetHostGameService), nameof(NetHostGameService.OnDisconnected))]
public static class NetHostDisconnectedPatch
{
    [HarmonyPostfix]
    public static void Postfix()
    {
        BridgeNetHelpers.ClearAllPeers();
    }
}

// 客户端握手成功后的 postfix：注册 manifest 处理器，并主动向主机发送本端 manifest。
// Postfix after client handshake success: register the manifest handler and proactively send the local manifest to the host.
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

// 客户端与主机断开后的 postfix：清空所有对端状态。
// Postfix after the client disconnects from the host: clear all peer state.
[HarmonyPatch(typeof(NetClientGameService), nameof(NetClientGameService.OnDisconnectedFromHost))]
public static class NetClientDisconnectedFromHostPatch
{
    [HarmonyPostfix]
    public static void Postfix()
    {
        BridgeNetHelpers.ClearAllPeers();
    }
}

// 读档大厅（LoadRunLobby）处理 ClientLoadJoinRequestMessage 前：先给请求方发主机 manifest。
// 原版是在发送 ClientLoadJoinResponseMessage（含 SerializableRun）之后才在 SetPeerReadyForBroadcasting 里发，
// 导致客户端在未裁 BaseLib 扩展存档列表的情况下反序列化，流错位（见 BridgeNetHelpers.SendManifestsToPeer 注释）。
// Before LoadRunLobby handles ClientLoadJoinRequestMessage: send the host manifest to the requester first.
// Vanilla sends it only afterwards in SetPeerReadyForBroadcasting, so the client deserializes the SerializableRun
// before its BaseLib extended-save list has been pruned, misaligning the stream (see SendManifestsToPeer comment).
[HarmonyPatch(typeof(LoadRunLobby), "HandleClientLoadJoinRequestMessage")]
public static class LoadRunLobbyManifestFirstPatch
{
    [HarmonyPrefix]
    public static void Prefix(ulong senderId)
    {
        BridgeNetHelpers.SendManifestsToPeer(senderId);
    }
}

// 进行中局的重连（RunLobby）处理 ClientRejoinRequestMessage 前：同样先发 manifest 再发 ClientRejoinResponseMessage。
// Before RunLobby handles ClientRejoinRequestMessage (mid-run rejoin): also send the manifest before the rejoin response.
[HarmonyPatch(typeof(RunLobby), "HandleClientRejoinRequestMessage")]
public static class RunLobbyManifestFirstPatch
{
    [HarmonyPrefix]
    public static void Prefix(ulong senderId)
    {
        BridgeNetHelpers.SendManifestsToPeer(senderId);
    }
}

// 新开局大厅（StartRunLobby）处理 ClientLobbyJoinRequestMessage 前：先发 manifest 再发 ClientLobbyJoinResponseMessage
// （该响应带 modifiers 的 SavedProperties，也可能受扩展存档裁剪影响）。
// Before StartRunLobby handles ClientLobbyJoinRequestMessage: send the manifest before ClientLobbyJoinResponseMessage
// (that response carries modifier SavedProperties, which can also be affected by extended-save pruning).
[HarmonyPatch(typeof(StartRunLobby), "HandleClientLobbyJoinRequestMessage")]
public static class StartRunLobbyManifestFirstPatch
{
    [HarmonyPrefix]
    public static void Prefix(ulong senderId)
    {
        BridgeNetHelpers.SendManifestsToPeer(senderId);
    }
}
