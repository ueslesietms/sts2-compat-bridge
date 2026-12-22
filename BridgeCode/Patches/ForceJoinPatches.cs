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

// 本模块解决「强制加入联机」问题：原版联机需要 Steam 大厅可加入，好友大厅不可见/私密/隐藏时无法点进去。
// This module solves the "force join multiplayer" problem: vanilla multiplayer requires a joinable Steam lobby, so invisible/private/hidden friend lobbies cannot be clicked into.
// 这里通过 Harmony 补丁在好友列表里补出这些好友，并在点击时绕过 Steam 大厅直接发起 P2P 直连；
// Here Harmony patches add those friends to the friends list, and clicking them bypasses the Steam lobby to initiate a direct P2P connection;
// 主机侧放宽大厅校验接受好友直连，客户端侧兜底没有大厅 ID 时的退出清理逻辑。
// the host relaxes lobby validation to accept direct friend connections, and the client provides fallback cleanup logic on exit when there is no lobby ID.
/// <summary>
/// "Force attempt" joining a friend's multiplayer game.
///  - The in-game Join Friends screen also lists Steam friends currently playing STS2 even when Steam does not
///    report a joinable lobby for them (closed / private / mid-run lobby).
///  - Clicking such a friend skips Steam lobby joining and connects P2P directly to their Steam ID.
///  - The host accepts direct P2P connections from Steam friends even if they are not in its lobby.
/// </summary>
internal static class ForceJoinPatches
{
    // 《杀戮尖塔2》的 Steam AppId，用于判断好友是否正在玩本游戏。
    // Slay the Spire 2's Steam AppId, used to check whether a friend is currently playing this game.
    private const ulong Sts2AppId = 2868840uL;
    // 两个哨兵 ID：塞进好友列表充当「展开/收起」这类的伪好友条目（真实 SteamID 不会到这个范围）。
    // Two sentinel IDs: inserted into the friends list as pseudo-friend entries for "expand/collapse" rows (real SteamIDs never reach this range).
    public const ulong OfflineToggleSentinel = 0xFFFFFFFFFFFFFFF0UL;
    public const ulong AllToggleSentinel = 0xFFFFFFFFFFFFFFF1UL;
    // 折叠区展开状态：默认折叠，避免把大量离线/其他好友塞进列表。
    // Collapsed-section expand state: collapsed by default to avoid flooding the list with many offline/other friends.
    private static bool _showOfflineFriends;
    private static bool _showAllFriends;
    private static int _offlineFriendCount;
    private static int _allFriendCount;
    // 反射缓存：刷新好友列表需要调用界面私有方法，动态查找一次后复用。
    // Reflection cache: refreshing the friends list requires calling a private screen method, looked up once and reused.
    private static readonly MethodInfo? MRefreshButtonClicked = AccessTools.Method(typeof(NJoinFriendScreen), "RefreshButtonClicked");

    // 统一锁：保护下面这些静态集合（UI 渲染线程与回调线程都可能访问）。
    // Shared lock protecting the static collections below (accessed by both the UI rendering thread and callback threads).
    private static readonly object LogLock = new();
    // 去重日志：同一 key 只打印一次，避免列表反复刷新刷爆日志。
    // Deduplicated logging: each key is printed only once, avoiding log spam from repeated list refreshes.
    private static readonly HashSet<string> LoggedOnce = new(StringComparer.Ordinal);

    // Friends added to the Join Friends list only because they are playing STS2 without an open lobby.
    // 记录被本补丁额外塞进列表的好友，点击按钮时据此加 "!" 提示徽标与说明。
    // Records friends extra-inserted into the list by this patch; used to add the "!" hint badge and tooltip when the button is clicked.
    private static readonly HashSet<ulong> ForceListedFriends = new();
    private static readonly HashSet<ulong> OfflineListedFriends = new();
    private static readonly HashSet<ulong> OtherListedFriends = new();

    // 反射缓存 GameSteamClient 的私有字段/方法：原版没有「无大厅直连」入口，只能手动模拟其内部连接状态机。
    // Reflection cache for GameSteamClient private fields/methods: vanilla has no "direct connect without a lobby" entry, so its internal connection state machine must be mimicked manually.
    // 反射目标缺失时字段为 null，后续代码统一做空检查退化为原版行为。
    // When a reflection target is missing the field stays null, and later code uniformly null-checks and degrades to vanilla behavior.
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
    // ConnectionResult 是 GameSteamClient 的私有嵌套类型，用反射取出供 TaskCompletionSource 泛型实例化。
    // ConnectionResult is a private nested type of GameSteamClient, retrieved via reflection for generic TaskCompletionSource instantiation.
    private static readonly Type? ConnectionResultType = typeof(GameSteamClient).GetNestedType("ConnectionResult", BindingFlags.NonPublic);

    // 注册全部补丁入口；逐个 TryPatch 是为了某个方法在新版游戏里改名/消失时不影响其余补丁。
    // Registers all patch entry points; each is applied via TryPatch so a renamed/removed method in a new game version does not affect the other patches.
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

    // 统一的安全打补丁封装：目标不存在或打补丁抛异常时只记警告继续，不让整个 mod 加载失败。
    // Unified safe patching wrapper: if the target is missing or patching throws, log a warning and continue so the whole mod does not fail to load.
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

    // 按 key 去重的日志输出（线程安全）。
    // Key-deduplicated log output (thread-safe).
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
    // 补丁目标：SteamPlatformUtilStrategy.GetFriendsWithOpenLobbies（原版只返回有开放大厅的好友）。
    // Patch target: SteamPlatformUtilStrategy.GetFriendsWithOpenLobbies (vanilla only returns friends with open lobbies).
    // Postfix 通过 ref __result 替换返回的好友 ID 列表：追加「正在玩 STS2 但无开放大厅」「离线/隐身」
    // The postfix replaces the returned friend ID list via ref __result: appends three categories — "playing STS2 without an open lobby", "offline/invisible",
    // 「所有其他好友」三类条目，并在末尾插入两个哨兵行用于 UI 上的展开/收起开关。
    // and "all other friends" — and inserts two sentinel rows at the end as expand/collapse toggles in the UI.

    private static void FriendsListPostfix(ref Task<IEnumerable<ulong>> __result)
    {
        try
        {
            // 只在 Steam 已初始化且原任务已完成时接管；否则保持原返回值不动，避免阻塞或破坏原异步流程。
            // Take over only when Steam is initialized and the original task completed successfully; otherwise leave the original return value untouched to avoid blocking or breaking the async flow.
            if (!SteamInitializer.Initialized || __result == null || !__result.IsCompletedSuccessfully)
            {
                return;
            }
            // 结果任务已完成，可安全同步取结果；拷贝成可变 List 以便追加条目。
            // The result task is complete so it can be read synchronously; copy it into a mutable List to append entries.
            List<ulong> friends = __result.GetAwaiter().GetResult()?.ToList() ?? new List<ulong>();
            // 每次刷新重建分类集合，防止已取消好友/状态变化后残留旧标记。
            // Rebuild category sets on each refresh so stale marks do not remain after unfriending or status changes.
            lock (LogLock)
            {
                ForceListedFriends.Clear();
                OfflineListedFriends.Clear();
                OtherListedFriends.Clear();
            }
            // seen 用来去重，防止同一好友被原列表和追加逻辑重复加入。
            // seen is used for deduplication so the same friend is not added by both the original list and the append logic.
            HashSet<ulong> seen = new HashSet<ulong>(friends);
            // 枚举 Steam 全部直接好友（k_EFriendFlagImmediate 不包含分组节点）。
            // Enumerate all direct Steam friends (k_EFriendFlagImmediate excludes group nodes).
            int count = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
            List<CSteamID> allFriends = new List<CSteamID>(count);
            for (int i = 0; i < count; i++)
            {
                allFriends.Add(SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate));
            }

            // 1) Friends playing STS2 without a joinable lobby (private / closed / mid-run).
            // 通过 GetFriendGamePlayed 判断好友正在运行的游戏是否是 STS2；原列表没有则补进来。
            // Uses GetFriendGamePlayed to determine whether the friend is running STS2; adds them if missing from the original list.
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
            //    注意：真正离线的好友也会被列出，点击后会超时失败，这是有意为之的折中。
            //    Note: truly offline friends are also listed and will fail with a timeout when clicked; this is an intentional trade-off.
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
            // 记录数量供哨兵行显示「展开离线好友（N）」。
            // Records the count so the sentinel row can display "Expand offline friends (N)".
            lock (LogLock)
            {
                _offlineFriendCount = offline.Count;
            }
            if (offline.Count > 0)
            {
                // 只有用户展开时才真正把离线好友加入列表；折叠时仅追加哨兵行。
                // Only add offline friends to the list when the user expands the section; when collapsed, append only the sentinel row.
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
                // 哨兵 ID 会被 NJoinFriendButton 识别并渲染成开关行，点击由 JoinGameTogglePrefix 拦截。
                // The sentinel ID is recognized by NJoinFriendButton and rendered as a toggle row; its click is intercepted by JoinGameTogglePrefix.
                friends.Add(OfflineToggleSentinel);
            }

            // 3) Every remaining Steam friend: online/idle friends not currently playing STS2,
            //    or any other state the game's normal Join Friends list doesn't surface.
            //    Collapsed behind its own toggle row; clicking one still attempts a direct P2P connect.
            // offlineSet 用于把已归入离线类的好友排除掉，避免两个分组重复显示。
            // offlineSet excludes friends already categorized as offline so the two groups do not show duplicates.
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
            // 记录「其他好友」数量，供第二个哨兵行展示。
            // Records the "other friends" count for display in the second sentinel row.
            lock (LogLock)
            {
                _allFriendCount = others.Count;
            }
            if (others.Count > 0)
            {
                // 同样默认折叠，用户点开「展开所有好友」后才真正列出。
                // Also collapsed by default; friends are listed only after the user clicks "expand all friends".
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
            // 用已完成的 Task 替换原返回值，调用方 await 后即可拿到扩充后的列表。
            // Replaces the original return value with a completed Task so the caller gets the expanded list after awaiting.
            __result = Task.FromResult<IEnumerable<ulong>>(friends);
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] force-join: friends list patch failed: {e.Message}");
        }
    }

    // ---- Join Friends button: mark force-attempt entries with a visible hint ----
    // 补丁目标：NJoinFriendButton._Ready（好友按钮初始化）。
    // Patch target: NJoinFriendButton._Ready (friend button initialization).
    // Postfix 在按钮就绪后修改其显示：哨兵行改写成中文开关文字，强制加入的好友加 "!" 徽标和提示文案。
    // The postfix modifies how the button displays once ready: sentinel rows become Chinese toggle labels, and force-joined friends get a "!" badge and hint text.

    private static void JoinFriendButtonReadyPostfix(NJoinFriendButton __instance)
    {
        try
        {
            // 离线分组哨兵行：显示数量与展开/收起状态。
            // Offline-group sentinel row: shows the count and expanded/collapsed state.
            if (__instance.PlayerId == OfflineToggleSentinel)
            {
                int offlineCount;
                lock (LogLock)
                {
                    offlineCount = _offlineFriendCount;
                }
                // 通过节点路径 %Text 取按钮文本控件（场景唯一节点名），取不到就跳过文本替换。
                // Gets the button text control via the %Text node path (a unique scene node name); skips text replacement if unavailable.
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
            // 所有好友分组哨兵行。
            // All-friends group sentinel row.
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
            // 普通好友按钮：只有本补丁额外塞进列表的才需要改写 UI，原版来源的保持原样。
            // Normal friend button: only friends extra-added to the list by this patch need UI changes; vanilla-sourced entries stay untouched.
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
            // 离线/隐身好友的按钮文字压暗，视觉上区分出这是一次不确定的直连尝试。
            // Dims the button text for offline/invisible friends to visually indicate an uncertain direct-connect attempt.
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
            // 按来源分类给出不同提示：其他好友 vs 正在玩但无大厅/离线。
            // Gives different hints by source category: other friends vs playing without a lobby/offline.
            __instance.TooltipText = otherListed
                ? "对方当前没在玩 StS2 或没有开放大厅（也可能是隐身/离线）；点击会跳过 Steam 大厅直接强制尝试连接对方的多人游戏"
                : "没检测到开放大厅，或对方是离线/隐身状态；点击会跳过 Steam 大厅直接强制尝试连接对方的多人游戏";
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] force-join: join friend button hint failed: {e.Message}");
        }
    }

    // 补丁目标：NJoinFriendScreen.JoinGame（点击好友条目发起加入）。
    // Patch target: NJoinFriendScreen.JoinGame (clicking a friend entry to start joining).
    // Prefix 拦截哨兵条目的点击：翻转对应分组的展开状态并刷新列表，返回 false 跳过原版加入逻辑；
    // The prefix intercepts clicks on sentinel entries: toggles the corresponding section's expanded state and refreshes the list, returning false to skip vanilla join logic;
    // 普通好友返回 true 交还原版流程（后续由 ConnectToFriendPrefix 兜底直连）。
    // normal friends return true to hand back to the vanilla flow (ConnectToFriendPrefix later falls back to direct connect).
    private static bool JoinGameTogglePrefix(NJoinFriendScreen __instance, IClientConnectionInitializer connInitializer)
    {
        try
        {
            // 用 HostId 比对哨兵值（哨兵被当作伪主机 ID 封装在 connInitializer 里）。
            // Compares HostId against the sentinel value (the sentinel is wrapped as a pseudo host ID inside connInitializer).
            if (connInitializer != null && connInitializer.GetHostId() == OfflineToggleSentinel)
            {
                _showOfflineFriends = !_showOfflineFriends;
                Log.Info($"[{BridgeSession.ModId}] force-join: offline friends section {(_showOfflineFriends ? "expanded" : "collapsed")}");
                // 反射触发界面原有的刷新按钮逻辑重建列表；失败只记日志，不阻断状态切换。
                // Invokes the screen's existing refresh logic via reflection to rebuild the list; failures only log and do not block the state toggle.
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
            // 「所有好友」哨兵行同理。
            // Same handling for the "all friends" sentinel row.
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

    // 在强制加入好友按钮右上角动态挂一个 "!" 小徽标（用纯代码构造 Godot 控件）。
    // Dynamically attaches a small "!" badge to the top-right corner of force-join friend buttons (constructing the Godot control in code).
    private static void AddForceBadge(NJoinFriendButton button)
    {
        try
        {
            // 幂等检查：按钮刷新复用时避免重复叠加徽标节点。
            // Idempotency check: avoids stacking duplicate badge nodes when the button is reused on refresh.
            if (button.GetNodeOrNull<Control>("ForceJoinHintBadge") != null)
            {
                return;
            }
            // 优先按按钮背景图尺寸定位，取不到再退回按钮自身尺寸。
            // Prefers positioning by the button background image's size, falling back to the button's own size.
            NinePatchRect? image = button.GetNodeOrNull<NinePatchRect>("Image");
            float boxW = image != null && image.Size.X > 0f ? image.Size.X : button.Size.X;
            float boxH = image != null && image.Size.Y > 0f ? image.Size.Y : button.Size.Y;
            // 尺寸未知（布局尚未完成）时放弃添加，下次 _Ready 再试。
            // Gives up adding when the size is unknown (layout not finished yet), retrying on the next _Ready.
            if (boxW <= 0f || boxH <= 0f)
            {
                LogOnce("badgebadbox:" + button.PlayerId, $"[{BridgeSession.ModId}] force-join badge: button box size unknown (image={image?.Size}, button={button.Size})");
                return;
            }

            // 徽标尺寸随按钮高度缩放，并设最小像素保证可读。
            // Badge size scales with button height, with a minimum pixel size for readability.
            float badgePx = Math.Max(18f, boxH * 0.38f);
            // Use plain Label: MegaLabel asserts a theme font override in _Ready() and throws when built in code.
            Label badge = new Label
            {
                Name = "ForceJoinHintBadge",
                Text = "!",
                // Ignore 让点击穿透徽标落到按钮本体上，不遮拦点击事件。
                // Ignore lets clicks pass through the badge to the button itself, not blocking click events.
                MouseFilter = Control.MouseFilterEnum.Ignore,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Size = new Vector2(badgePx, badgePx),
                // 贴在右上角并略微外溢，形成角标效果。
                // Anchored at the top-right corner with a slight overflow to form a corner badge.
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
    // 补丁目标：SteamClient(GameSteamClient).ConnectToLobbyOwnedByFriend(ulong friendId, CancellationToken)。
    // Patch target: SteamClient(GameSteamClient).ConnectToLobbyOwnedByFriend(ulong friendId, CancellationToken).
    // Prefix 检查好友当前游戏/大厅信息：有可加入大厅时返回 true 走原版大厅加入；
    // The prefix checks the friend's current game/lobby info: returns true to use vanilla lobby joining when a joinable lobby exists;
    // 否则直接调用 ConnectDirectP2PAsync 发起裸 P2P 连接，把结果写入 __result 并返回 false 跳过原逻辑。
    // otherwise it calls ConnectDirectP2PAsync directly to initiate a bare P2P connection, writes the result to __result, and returns false to skip the original logic.

    private static bool ConnectToFriendPrefix(GameSteamClient __instance, ulong __0, CancellationToken __1, ref Task<NetErrorInfo?> __result)
    {
        try
        {
            // 参数 __0 为好友 SteamID，__1 为取消令牌。
            // Parameter __0 is the friend's SteamID; __1 is the cancellation token.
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

            // 只有「正在玩 STS2 且有非零大厅 ID」才算常规可加入路径；离线/隐身/私密大厅都可能拿不到信息。
            // Only "playing STS2 with a non-zero lobby ID" counts as a normal joinable path; offline/invisible/private lobbies may yield no info.
            if (playing && lobbyId.m_SteamID != 0)
            {
                // Normal joinable lobby path.
                return true;
            }

            // 其余情况一律走强制直连，并改写 __result 后返回 false 跳过原版 ConnectToLobbyOwnedByFriend。
            // In all other cases use forced direct connect, rewrite __result, and return false to skip vanilla ConnectToLobbyOwnedByFriend.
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

    // 绕过 Steam 大厅，直接用 SteamNetworkingSockets.ConnectP2P 连接对方 SteamID。
    // Bypasses the Steam lobby and connects directly to the peer's SteamID using SteamNetworkingSockets.ConnectP2P.
    // 因为原版连接流程绑定在大厅加入上，这里反射手动搭建其内部状态机：
    // Because the vanilla connection flow is tied to lobby joining, its internal state machine is built manually via reflection here:
    // 建 TCS 等待连接结果 → 注册 Steam 回调转发给 OnNetStatusChanged → 保存连接句柄并等待完成。
    // create a TCS waiting for the connection result -> register a Steam callback forwarded to OnNetStatusChanged -> save the connection handle and wait for completion.
    private static async Task<NetErrorInfo?> ConnectDirectP2PAsync(GameSteamClient client, ulong hostSteamId, CancellationToken cancelToken)
    {
        // 反射目标缺失说明游戏内部实现已变，无法安全模拟状态机，直接返回内部错误而不是抛异常。
        // A missing reflection target means the game internals changed; the state machine cannot be safely mimicked, so return an internal error instead of throwing.
        if (ConnectionResultType == null || FConnectingTcs == null || FConn == null || FNetStatusCallback == null ||
            FIsConnected == null || FHostNetId == null || FHandler == null || FLobbyId == null ||
            MOnNetStatusChanged == null || MCancelConnection == null || MCleanupConnection == null)
        {
            Log.Error($"[{BridgeSession.ModId}] force-join: SteamClient internals not found; cannot force direct P2P");
            return new NetErrorInfo(NetError.InternalError, selfInitiated: false);
        }

        // 反射构造 TaskCompletionSource<ConnectionResult>，原版方法完成时就是靠它回传结果。
        // Constructs TaskCompletionSource<ConnectionResult> via reflection; the vanilla method uses it to return its result on completion.
        Type tcsType = typeof(TaskCompletionSource<>).MakeGenericType(ConnectionResultType);
        object tcs = Activator.CreateInstance(tcsType)!;
        Task task = (Task)tcsType.GetProperty("Task")!.GetValue(tcs)!;
        FConnectingTcs.SetValue(client, tcs);
        // 直连没有大厅，显式清空 _lobbyId，避免后续退出时对 null 解引用。
        // Direct connect has no lobby; explicitly clear _lobbyId to avoid null dereferences on later exit.
        FLobbyId.SetValue(client, null);

        // 持有回调引用防止被 GC 回收（Steamworks Callback 必须保持存活否则不再触发）；
        // Holds a callback reference to prevent GC collection (Steamworks Callback must stay alive or it stops firing);
        // 收到连接状态变化后转发给客户端自身的 OnNetStatusChanged，由它驱动 TCS 完成/失败。
        // forwards connection status changes to the client's own OnNetStatusChanged, which drives the TCS to completion/failure.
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

        // 以对方 SteamID64 构造网络身份并发起 P2P 连接（虚拟端口/配置传 0/null 使用默认）。
        // Builds the network identity from the peer's SteamID64 and initiates the P2P connection (virtual port/config passed as 0/null to use defaults).
        SteamNetworkingIdentity identity = default;
        identity.SetSteamID64(hostSteamId);
        HSteamNetConnection conn = SteamNetworkingSockets.ConnectP2P(ref identity, 0, 0, null);
        // 把连接句柄写回客户端字段，供后续收发消息和状态查询使用。
        // Writes the connection handle back to the client field for later message sending/receiving and status queries.
        FConn.SetValue(client, (HSteamNetConnection?)conn);

        // 取消令牌支持：取消时调用客户端内部 CancelConnection 中止连接。
        // Cancellation token support: calls the client's internal CancelConnection to abort the connection on cancellation.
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
            // 注册回调前若已取消，直接拒绝发起后续流程。
            // If already cancelled before registering the callback, refuse to proceed with the rest of the flow.
            if (cancelToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancelToken);
            }
            await task.ConfigureAwait(false);
            // 读取 ConnectionResult 里的断开原因；反射取 Result 属性与 disconnectionReason 字段。
            // Reads the disconnect reason from ConnectionResult; retrieves the Result property and disconnectionReason field via reflection.
            object? result = task.GetType().GetProperty("Result")!.GetValue(task);
            object? reasonObj = ConnectionResultType.GetField("disconnectionReason")!.GetValue(result);
            if (reasonObj is SteamDisconnectionReason reason && reason != SteamDisconnectionReason.None)
            {
                // 连接被 Steam 以明确原因断开：通知客户端清理并转成 NetErrorInfo 返回给调用方。
                // The connection was disconnected by Steam with an explicit reason: notify the client to clean up and convert to NetErrorInfo for the caller.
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

            // 连接成功：清掉等待中的 TCS、置已连接状态、记录主机 SteamID，
            // Connection succeeded: clear the pending TCS, set the connected flag, and record the host SteamID,
            // 最后回调上层 handler 的 OnConnectedToHost，让游戏正式进入联机状态。
            // finally notify the upper handler's OnConnectedToHost so the game officially enters the multiplayer state.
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
            // 取消是调用方主动行为，原样抛出，不当作连接失败记错误。
            // Cancellation is an intentional caller action; rethrow as-is and do not log it as a connection failure.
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
            // 无论成功失败都释放取消注册，防止令牌持有已结束的连接回调。
            // Always disposes the cancellation registration, whether it succeeded or failed, so the token does not hold the finished connection callback.
            reg.Dispose();
        }
    }

    // ---- Host: accept direct P2P connections from Steam friends ----
    // 补丁目标：SteamHost.IsInLobby(SteamNetworkingIdentity)（主机用来校验连入者是否在自家大厅）。
    // Patch target: SteamHost.IsInLobby(SteamNetworkingIdentity) (the host uses it to validate whether a joiner is in its lobby).
    // Prefix 对 Steam 好友直接放行：返回 false 并强制 __result = true，绕过大厅成员校验。
    // The prefix allows Steam friends through directly: returns false and forces __result = true, bypassing lobby membership validation.

    private static bool HostIsInLobbyPrefix(SteamNetworkingIdentity __0, ref bool __result)
    {
        try
        {
            CSteamID steamId = __0.GetSteamID();
            // Nil 身份不是合法好友，保持原逻辑；好友关系校验用 Steam 关系接口，避免伪造任意连接。
            // A Nil identity is not a valid friend so keep original logic; friend checks use the Steam relationship API to avoid spoofed arbitrary connections.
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
    // 补丁目标：GameSteamClient.CleanupLobby 与 DisconnectFromHostInternal（两处共用此 Prefix）。
    // Patch target: GameSteamClient.CleanupLobby and DisconnectFromHostInternal (both share this prefix).
    // Prefix 在直连场景下 _lobbyId 为 null 时填入 0 号大厅（CSteamID(0)），
    // In the direct-connect case, when _lobbyId is null the prefix fills in lobby 0 (CSteamID(0)),
    // 让原方法里的 LeaveLobby 等调用拿到非 null 值而不是抛 NullReferenceException。
    // so LeaveLobby and other calls in the original method get a non-null value instead of throwing NullReferenceException.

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

    // 补丁目标：SteamMatchmaking.LeaveLobby(CSteamID)。
    // Patch target: SteamMatchmaking.LeaveLobby(CSteamID).
    // Prefix 对 0 号大厅直接跳过（返回 false），因为直连时没有真实大厅可退，调用 Steam API 会报错。
    // The prefix skips lobby 0 directly (returns false), because direct connections have no real lobby to leave and calling the Steam API would error.
    private static bool LeaveLobbyZeroPrefix(CSteamID __0)
    {
        return __0.m_SteamID != 0;
    }
}
