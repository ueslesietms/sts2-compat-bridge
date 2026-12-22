using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Multiplayer.Transport.Steam;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Platform.Steam;
using MegaCrit.Sts2.addons.mega_text;
using Steamworks;
using GameSteamClient = MegaCrit.Sts2.Core.Multiplayer.Transport.Steam.SteamClient;

namespace Sts2CompatBridge.Patches;

/// <summary>
/// "Force attempt" joining a friend's multiplayer game.
///  - The in-game Join Friends screen also lists Steam friends currently playing STS2 even when Steam does not
///    report a joinable lobby for them (closed / private / mid-run lobby).
///  - Clicking such a friend skips Steam lobby joining and connects P2P directly to their Steam ID.
///  - The host accepts direct P2P connections from Steam friends even if they are not in its lobby.
/// </summary>
internal static class ForceJoinPatches
{
    private const ulong Sts2AppId = 2868840uL;
    public const ulong OfflineToggleSentinel = 0xFFFFFFFFFFFFFFF0UL;
    public const ulong AllToggleSentinel = 0xFFFFFFFFFFFFFFF1UL;
    private static bool _showOfflineFriends;
    private static bool _showAllFriends;
    private static int _offlineFriendCount;
    private static int _allFriendCount;
    private static readonly MethodInfo? MRefreshButtonClicked = AccessTools.Method(typeof(NJoinFriendScreen), "RefreshButtonClicked");

    private static readonly object LogLock = new();
    private static readonly HashSet<string> LoggedOnce = new(StringComparer.Ordinal);

    // Friends added to the Join Friends list only because they are playing STS2 without an open lobby.
    private static readonly HashSet<ulong> ForceListedFriends = new();
    private static readonly HashSet<ulong> OfflineListedFriends = new();
    private static readonly HashSet<ulong> OtherListedFriends = new();

    private static readonly FieldInfo? FLobbyId = AccessTools.Field(typeof(GameSteamClient), "_lobbyId");
    private static readonly FieldInfo? FHostNetId = AccessTools.Field(typeof(GameSteamClient), "_hostNetId");
    private static readonly FieldInfo? FConn = AccessTools.Field(typeof(GameSteamClient), "_conn");
    private static readonly FieldInfo? FIsConnected = AccessTools.Field(typeof(GameSteamClient), "_isConnected");
    private static readonly FieldInfo? FConnectingTcs = AccessTools.Field(typeof(GameSteamClient), "_connectingTaskCompletionSource");
    private static readonly FieldInfo? FNetStatusCallback = AccessTools.Field(typeof(GameSteamClient), "_netStatusChangedCallback");
    private static readonly FieldInfo? FHandler = AccessTools.Field(typeof(NetClient), "_handler");
    private static readonly MethodInfo? MOnNetStatusChanged = AccessTools.Method(typeof(GameSteamClient), "OnNetStatusChanged");
    private static readonly MethodInfo? MCancelConnection = AccessTools.Method(typeof(GameSteamClient), "CancelConnection");
    private static readonly MethodInfo? MCleanupConnection = AccessTools.Method(typeof(GameSteamClient), "CleanupConnection");
    private static readonly Type? ConnectionResultType = typeof(GameSteamClient).GetNestedType("ConnectionResult", BindingFlags.NonPublic);

    public static void Apply(Harmony harmony)
    {
        TryPatch(harmony, "friend list", typeof(SteamPlatformUtilStrategy), nameof(SteamPlatformUtilStrategy.GetFriendsWithOpenLobbies), postfix: nameof(FriendsListPostfix));
        TryPatch(harmony, "connect friend", typeof(GameSteamClient), "ConnectToLobbyOwnedByFriend", prefix: nameof(ConnectToFriendPrefix));
        TryPatch(harmony, "host accept", typeof(SteamHost), "IsInLobby", prefix: nameof(HostIsInLobbyPrefix));
        TryPatch(harmony, "cleanup lobby", typeof(GameSteamClient), "CleanupLobby", prefix: nameof(NullLobbyGuardPrefix));
        TryPatch(harmony, "disconnect internal", typeof(GameSteamClient), "DisconnectFromHostInternal", prefix: nameof(NullLobbyGuardPrefix));
        TryPatch(harmony, "leave lobby zero", typeof(SteamMatchmaking), nameof(SteamMatchmaking.LeaveLobby), prefix: nameof(LeaveLobbyZeroPrefix));
        TryPatch(harmony, "join friend label", typeof(NJoinFriendButton), "_Ready", postfix: nameof(JoinFriendButtonReadyPostfix));
        TryPatch(harmony, "join friend toggle", typeof(NJoinFriendScreen), "JoinGame", prefix: nameof(JoinGameTogglePrefix));
        Log.Info($"[{BridgeSession.ModId}] force-join patches applied");
    }

    private static void TryPatch(Harmony harmony, string label, Type type, string methodName, string? prefix = null, string? postfix = null)
    {
        try
        {
            MethodInfo? target = AccessTools.Method(type, methodName);
            if (target == null)
            {
                Log.Warn($"[{BridgeSession.ModId}] force-join: {label} target {type.Name}.{methodName} not found; skipping");
                return;
            }
            HarmonyMethod? prefixMethod = prefix == null ? null : new HarmonyMethod(typeof(ForceJoinPatches), prefix);
            HarmonyMethod? postfixMethod = postfix == null ? null : new HarmonyMethod(typeof(ForceJoinPatches), postfix);
            harmony.Patch(target, prefix: prefixMethod, postfix: postfixMethod);
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] force-join: patching {label} ({type.Name}.{methodName}) failed: {e.Message}");
        }
    }

    private static void LogOnce(string key, string message)
    {
        lock (LogLock)
        {
            if (!LoggedOnce.Add(key))
            {
                return;
            }
        }
        Log.Info(message);
    }

    // ---- Steam friends list: include friends playing STS2 without an open lobby ----

    private static void FriendsListPostfix(ref Task<IEnumerable<ulong>> __result)
    {
        try
        {
            if (!SteamInitializer.Initialized || __result == null || !__result.IsCompletedSuccessfully)
            {
                return;
            }
            List<ulong> friends = __result.GetAwaiter().GetResult()?.ToList() ?? new List<ulong>();
            lock (LogLock)
            {
                ForceListedFriends.Clear();
                OfflineListedFriends.Clear();
                OtherListedFriends.Clear();
            }
            HashSet<ulong> seen = new HashSet<ulong>(friends);
            int count = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
            List<CSteamID> allFriends = new List<CSteamID>(count);
            for (int i = 0; i < count; i++)
            {
                allFriends.Add(SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate));
            }

            // 1) Friends playing STS2 without a joinable lobby (private / closed / mid-run).
            foreach (CSteamID friendId in allFriends)
            {
                ulong id = friendId.m_SteamID;
                if (seen.Contains(id))
                {
                    continue;
                }
                if (SteamFriends.GetFriendGamePlayed(friendId, out FriendGameInfo_t info) && info.m_gameID.m_GameID == Sts2AppId)
                {
                    friends.Add(id);
                    seen.Add(id);
                    lock (LogLock)
                    {
                        ForceListedFriends.Add(id);
                    }
                    LogOnce("list:" + id, $"[{BridgeSession.ModId}] force-join: showing friend {id} in the Join Friends list (playing STS2, no open lobby reported)");
                }
            }

            // 2) Friends appearing offline: may be truly offline OR online in invisible mode.
            //    Steam hides game/lobby info for invisible friends, so the only way to pick them is to list
            //    offline friends too and let the click perform a forced direct P2P attempt.
            //    They are collapsed behind a toggle row by default so the list stays readable.
            List<ulong> offline = new List<ulong>();
            foreach (CSteamID friendId in allFriends)
            {
                ulong id = friendId.m_SteamID;
                if (seen.Contains(id))
                {
                    continue;
                }
                EPersonaState state = SteamFriends.GetFriendPersonaState(friendId);
                if (state == EPersonaState.k_EPersonaStateOffline || state == EPersonaState.k_EPersonaStateInvisible)
                {
                    offline.Add(id);
                }
            }
            lock (LogLock)
            {
                _offlineFriendCount = offline.Count;
            }
            if (offline.Count > 0)
            {
                if (_showOfflineFriends)
                {
                    foreach (ulong id in offline)
                    {
                        friends.Add(id);
                        seen.Add(id);
                        lock (LogLock)
                        {
                            ForceListedFriends.Add(id);
                            OfflineListedFriends.Add(id);
                        }
                        LogOnce("list-offline:" + id, $"[{BridgeSession.ModId}] force-join: showing offline/invisible friend {id} in the Join Friends list for a forced direct attempt");
                    }
                }
                // Sentinel entry rendered as a "expand/collapse offline friends" row at the bottom.
                friends.Add(OfflineToggleSentinel);
            }

            // 3) Every remaining Steam friend: online/idle friends not currently playing STS2,
            //    or any other state the game's normal Join Friends list doesn't surface.
            //    Collapsed behind its own toggle row; clicking one still attempts a direct P2P connect.
            HashSet<ulong> offlineSet = new HashSet<ulong>(offline);
            List<ulong> others = new List<ulong>();
            foreach (CSteamID friendId in allFriends)
            {
                ulong id = friendId.m_SteamID;
                if (seen.Contains(id) || offlineSet.Contains(id))
                {
                    continue;
                }
                others.Add(id);
            }
            lock (LogLock)
            {
                _allFriendCount = others.Count;
            }
            if (others.Count > 0)
            {
                if (_showAllFriends)
                {
                    foreach (ulong id in others)
                    {
                        friends.Add(id);
                        seen.Add(id);
                        lock (LogLock)
                        {
                            ForceListedFriends.Add(id);
                            OtherListedFriends.Add(id);
                        }
                        LogOnce("list-other:" + id, $"[{BridgeSession.ModId}] force-join: showing friend {id} in the Join Friends list (all-friends expansion) for a forced direct attempt");
                    }
                }
                friends.Add(AllToggleSentinel);
            }
            __result = Task.FromResult<IEnumerable<ulong>>(friends);
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] force-join: friends list patch failed: {e.Message}");
        }
    }

    // ---- Join Friends button: mark force-attempt entries with a visible hint ----

    private static void JoinFriendButtonReadyPostfix(NJoinFriendButton __instance)
    {
        try
        {
            if (__instance.PlayerId == OfflineToggleSentinel)
            {
                int offlineCount;
                lock (LogLock)
                {
                    offlineCount = _offlineFriendCount;
                }
                MegaRichTextLabel? toggleLabel = __instance.GetNodeOrNull<MegaRichTextLabel>("%Text");
                if (toggleLabel != null)
                {
                    string text = _showOfflineFriends ? "－ 收起离线好友" : "＋ 展开离线好友";
                    toggleLabel.Text = "[center][color=#ffcc66]" + text + "（" + offlineCount + "）[/color][/center]";
                }
                __instance.TooltipText = _showOfflineFriends
                    ? "点击收起显示为离线的好友"
                    : "显示为离线/隐身的好友默认折叠；展开后点击可强制尝试直连（真正离线的人会超时失败）";
                return;
            }
            if (__instance.PlayerId == AllToggleSentinel)
            {
                int allCount;
                lock (LogLock)
                {
                    allCount = _allFriendCount;
                }
                MegaRichTextLabel? allLabel = __instance.GetNodeOrNull<MegaRichTextLabel>("%Text");
                if (allLabel != null)
                {
                    string text = _showAllFriends ? "－ 收起其他好友" : "＋ 展开所有好友";
                    allLabel.Text = "[center][color=#ffcc66]" + text + "（" + allCount + "）[/color][/center]";
                }
                __instance.TooltipText = _showAllFriends
                    ? "点击收起其他好友"
                    : "列出所有不在上方列表里的 Steam 好友（在线但没在玩 StS2 等）；点击可强制尝试直连（没开游戏的人会超时失败）";
                return;
            }
            bool forceListed;
            bool offlineListed;
            bool otherListed;
            lock (LogLock)
            {
                forceListed = ForceListedFriends.Contains(__instance.PlayerId);
                offlineListed = OfflineListedFriends.Contains(__instance.PlayerId);
                otherListed = OtherListedFriends.Contains(__instance.PlayerId);
            }
            if (!forceListed)
            {
                return;
            }
            if (offlineListed)
            {
                MegaRichTextLabel? label = __instance.GetNodeOrNull<MegaRichTextLabel>("%Text");
                if (label != null)
                {
                    string name = PlatformUtil.GetPlayerName(PlatformUtil.PrimaryPlatform, __instance.PlayerId);
                    label.Text = "[center][color=#8a919b]" + name + "[/color][/center]";
                }
            }
            AddForceBadge(__instance);
            __instance.TooltipText = otherListed
                ? "对方当前没在玩 StS2 或没有开放大厅（也可能是隐身/离线）；点击会跳过 Steam 大厅直接强制尝试连接对方的多人游戏"
                : "没检测到开放大厅，或对方是离线/隐身状态；点击会跳过 Steam 大厅直接强制尝试连接对方的多人游戏";
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] force-join: join friend button hint failed: {e.Message}");
        }
    }

    private static bool JoinGameTogglePrefix(NJoinFriendScreen __instance, IClientConnectionInitializer connInitializer)
    {
        try
        {
            if (connInitializer != null && connInitializer.GetHostId() == OfflineToggleSentinel)
            {
                _showOfflineFriends = !_showOfflineFriends;
                Log.Info($"[{BridgeSession.ModId}] force-join: offline friends section {(_showOfflineFriends ? "expanded" : "collapsed")}");
                try
                {
                    MRefreshButtonClicked?.Invoke(__instance, null);
                }
                catch (Exception e)
                {
                    Log.Warn($"[{BridgeSession.ModId}] force-join: refreshing friends list after toggle failed: {e.Message}");
                }
                return false;
            }
            if (connInitializer != null && connInitializer.GetHostId() == AllToggleSentinel)
            {
                _showAllFriends = !_showAllFriends;
                Log.Info($"[{BridgeSession.ModId}] force-join: all-friends section {(_showAllFriends ? "expanded" : "collapsed")}");
                try
                {
                    MRefreshButtonClicked?.Invoke(__instance, null);
                }
                catch (Exception e)
                {
                    Log.Warn($"[{BridgeSession.ModId}] force-join: refreshing friends list after all-friends toggle failed: {e.Message}");
                }
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] force-join: join toggle prefix failed: {e.Message}");
        }
        return true;
    }

    private static void AddForceBadge(NJoinFriendButton button)
    {
        try
        {
            if (button.GetNodeOrNull<Control>("ForceJoinHintBadge") != null)
            {
                return;
            }
            NinePatchRect? image = button.GetNodeOrNull<NinePatchRect>("Image");
            float boxW = image != null && image.Size.X > 0f ? image.Size.X : button.Size.X;
            float boxH = image != null && image.Size.Y > 0f ? image.Size.Y : button.Size.Y;
            if (boxW <= 0f || boxH <= 0f)
            {
                LogOnce("badgebadbox:" + button.PlayerId, $"[{BridgeSession.ModId}] force-join badge: button box size unknown (image={image?.Size}, button={button.Size})");
                return;
            }

            float badgePx = Math.Max(18f, boxH * 0.38f);
            // Use plain Label: MegaLabel asserts a theme font override in _Ready() and throws when built in code.
            Label badge = new Label
            {
                Name = "ForceJoinHintBadge",
                Text = "!",
                MouseFilter = Control.MouseFilterEnum.Ignore,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Size = new Vector2(badgePx, badgePx),
                Position = new Vector2(boxW - badgePx * 0.85f, -badgePx * 0.20f)
            };
            badge.AddThemeColorOverride("font_color", new Color(1f, 0.80f, 0.32f));
            badge.AddThemeColorOverride("font_outline_color", new Color(0.12f, 0.07f, 0.02f));
            badge.AddThemeConstantOverride("outline_size", Math.Max(3, (int)Math.Round(badgePx * 0.14f)));
            badge.AddThemeFontSizeOverride("font_size", Math.Max(12, (int)Math.Round(badgePx * 0.90f)));
            button.AddChild(badge);
            LogOnce("badge:" + button.PlayerId, $"[{BridgeSession.ModId}] force-join badge: added '!' badge to friend {button.PlayerId} (box={boxW:F0}x{boxH:F0}, badge={badgePx:F0})");
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] force-join: adding badge failed: {e.Message}");
        }
    }

    // ---- Client: fall back to direct P2P when the friend has no joinable Steam lobby ----

    private static bool ConnectToFriendPrefix(GameSteamClient __instance, ulong __0, CancellationToken __1, ref Task<NetErrorInfo?> __result)
    {
        try
        {
            ulong friendId = __0;
            bool playing = false;
            CSteamID lobbyId = CSteamID.Nil;
            try
            {
                if (SteamFriends.GetFriendGamePlayed(new CSteamID(friendId), out FriendGameInfo_t info))
                {
                    playing = info.m_gameID.m_GameID == Sts2AppId;
                    lobbyId = info.m_steamIDLobby;
                }
            }
            catch (Exception e)
            {
                Log.Warn($"[{BridgeSession.ModId}] force-join: GetFriendGamePlayed({friendId}) failed: {e.Message}");
            }

            if (playing && lobbyId.m_SteamID != 0)
            {
                // Normal joinable lobby path.
                return true;
            }

            LogOnce("direct:" + friendId, $"[{BridgeSession.ModId}] force-join: friend {friendId} (playing STS2={playing}, joinable lobby={(lobbyId.m_SteamID != 0 ? lobbyId.m_SteamID.ToString() : "none")}); attempting direct P2P connection");
            __result = ConnectDirectP2PAsync(__instance, friendId, __1);
            return false;
        }
        catch (Exception e)
        {
            Log.Error($"[{BridgeSession.ModId}] force-join: connect prefix failed for {__0}: {e}");
            return true;
        }
    }

    private static async Task<NetErrorInfo?> ConnectDirectP2PAsync(GameSteamClient client, ulong hostSteamId, CancellationToken cancelToken)
    {
        if (ConnectionResultType == null || FConnectingTcs == null || FConn == null || FNetStatusCallback == null ||
            FIsConnected == null || FHostNetId == null || FHandler == null || FLobbyId == null ||
            MOnNetStatusChanged == null || MCancelConnection == null || MCleanupConnection == null)
        {
            Log.Error($"[{BridgeSession.ModId}] force-join: SteamClient internals not found; cannot force direct P2P");
            return new NetErrorInfo(NetError.InternalError, selfInitiated: false);
        }

        Type tcsType = typeof(TaskCompletionSource<>).MakeGenericType(ConnectionResultType);
        object tcs = Activator.CreateInstance(tcsType)!;
        Task task = (Task)tcsType.GetProperty("Task")!.GetValue(tcs)!;
        FConnectingTcs.SetValue(client, tcs);
        FLobbyId.SetValue(client, null);

        Callback<SteamNetConnectionStatusChangedCallback_t>? callback = null;
        callback = new Callback<SteamNetConnectionStatusChangedCallback_t>(data =>
        {
            try
            {
                MOnNetStatusChanged!.Invoke(client, new object[] { data });
            }
            catch (Exception e)
            {
                Log.Warn($"[{BridgeSession.ModId}] force-join: status callback error: {e.InnerException?.Message ?? e.Message}");
            }
        });
        FNetStatusCallback.SetValue(client, callback);

        SteamNetworkingIdentity identity = default;
        identity.SetSteamID64(hostSteamId);
        HSteamNetConnection conn = SteamNetworkingSockets.ConnectP2P(ref identity, 0, 0, null);
        FConn.SetValue(client, (HSteamNetConnection?)conn);

        CancellationTokenRegistration reg = default;
        if (cancelToken.CanBeCanceled)
        {
            reg = cancelToken.Register(() =>
            {
                try
                {
                    MCancelConnection!.Invoke(client, null);
                }
                catch
                {
                }
            });
        }
        try
        {
            if (cancelToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancelToken);
            }
            await task.ConfigureAwait(false);
            object? result = task.GetType().GetProperty("Result")!.GetValue(task);
            object? reasonObj = ConnectionResultType.GetField("disconnectionReason")!.GetValue(result);
            if (reasonObj is SteamDisconnectionReason reason && reason != SteamDisconnectionReason.None)
            {
                string debug = $"force-join direct P2P to {hostSteamId} failed: {reason}";
                Log.Warn($"[{BridgeSession.ModId}] {debug}");
                try
                {
                    MCleanupConnection.Invoke(client, new object?[] { (int)reason, debug });
                }
                catch (Exception ce)
                {
                    Log.Warn($"[{BridgeSession.ModId}] force-join: cleanup after failed direct P2P threw: {ce.InnerException?.Message ?? ce.Message}");
                }
                return new NetErrorInfo(reason, debug, selfInitiated: false);
            }

            FConnectingTcs.SetValue(client, null);
            FIsConnected.SetValue(client, true);
            FHostNetId.SetValue(client, new CSteamID(hostSteamId));
            if (FHandler.GetValue(client) is INetClientHandler handler)
            {
                handler.OnConnectedToHost();
            }
            Log.Info($"[{BridgeSession.ModId}] force-join: direct P2P connected to host {hostSteamId}");
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            Log.Error($"[{BridgeSession.ModId}] force-join: direct P2P to {hostSteamId} failed: {e}");
            try
            {
                MCleanupConnection.Invoke(client, new object?[] { (int)SteamDisconnectionReason.InternalError, e.Message });
            }
            catch
            {
            }
            return new NetErrorInfo(NetError.InternalError, selfInitiated: false);
        }
        finally
        {
            reg.Dispose();
        }
    }

    // ---- Host: accept direct P2P connections from Steam friends ----

    private static bool HostIsInLobbyPrefix(SteamNetworkingIdentity __0, ref bool __result)
    {
        try
        {
            CSteamID steamId = __0.GetSteamID();
            if (steamId != CSteamID.Nil && SteamFriends.GetFriendRelationship(steamId) == EFriendRelationship.k_EFriendRelationshipFriend)
            {
                __result = true;
                return false;
            }
        }
        catch
        {
        }
        return true;
    }

    // ---- Client: direct P2P connections have no Steam lobby; don't crash when leaving it ----

    private static void NullLobbyGuardPrefix(GameSteamClient __instance)
    {
        try
        {
            if (FLobbyId != null && FLobbyId.GetValue(__instance) == null)
            {
                FLobbyId.SetValue(__instance, (CSteamID?)new CSteamID(0));
            }
        }
        catch
        {
        }
    }

    private static bool LeaveLobbyZeroPrefix(CSteamID __0)
    {
        return __0.m_SteamID != 0;
    }
}
