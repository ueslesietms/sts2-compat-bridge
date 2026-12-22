using System;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Game;

namespace Sts2CompatBridge.Patches;

// 本模块解决「跨 mod 联机时被误判状态不一致踢人」的问题：
// 原版 ChecksumTracker 会比对双方 NetFullCombatState 的字节校验和，不一致就判定状态分歧并踢出客户端。
// 装了不同 mod 的双方即使在玩法上完全一致，状态序列化字节也可能不同（例如单侧卡牌上带 BaseLib 的字段），
// 因此只要检测到有兼容桥接的 peer 在线，就直接跳过校验和比对与分歧踢人；单人模式不受影响。
// This module solves false state-divergence kicks when playing across mods:
// The vanilla ChecksumTracker compares the byte checksums of both sides' NetFullCombatState and kicks the client
// when they differ. Peers with different mods may have identical gameplay but different serialized state bytes
// (e.g., BaseLib fields on only one side's cards), so whenever a bridged peer is online, skip checksum comparison
// and divergence kicks; singleplayer is unaffected.
/// <summary>
/// Cross-mod peers can legitimately produce different NetFullCombatState bytes even with identical
/// gameplay (e.g. BaseLib SavedSpireField props exist on only one side's cards), so the checksum
/// comparison would flag false state divergence and make the host kick the client.
/// Skip the comparison whenever a bridged peer is present; singleplayer stays untouched.
/// </summary>
// 补丁目标：ChecksumTracker.CompareChecksums（比对本地与远端状态校验和，不一致时上报 StateDivergence）。
// Prefix 在存在桥接 peer 时返回 false 直接跳过整个比对；返回 true 则走原版逻辑。
// Patch target: ChecksumTracker.CompareChecksums (compares local and remote state checksums, reports StateDivergence on mismatch).
// The prefix returns false to skip the whole comparison when a bridged peer exists; true runs the vanilla logic.
[HarmonyPatch(typeof(ChecksumTracker), "CompareChecksums")]
public static class ChecksumComparePatch
{
    // 用原子标志保证「跳过比对」这条日志只打印一次，避免每回合刷屏。
    // Atomic flag ensures the "comparison skipped" log is printed only once, avoiding per-turn spam.
    private static int _skippedLogged;

    [HarmonyPrefix]
    public static bool Prefix()
    {
        // 没有桥接 peer（单人/纯原版）时不干预，保留原版反作弊校验。
        // Do not interfere when there is no bridged peer (singleplayer/pure vanilla); keep the vanilla anti-cheat check.
        if (BridgeSession.PeerCount <= 0)
        {
            return true;
        }
        // Interlocked.Exchange 原子地由 0 变 1，只有首次调用者会打出提示日志。
        // Interlocked.Exchange atomically flips 0 to 1; only the first caller emits the notice log.
        if (System.Threading.Interlocked.Exchange(ref _skippedLogged, 1) == 0)
        {
            Log.Info($"[{BridgeSession.ModId}] ChecksumTracker comparison disabled for cross-mod session (peer count {BridgeSession.PeerCount})");
        }
        // 返回 false：跳过原版 CompareChecksums 比对，防止误报分歧。
        // Return false: skip the vanilla CompareChecksums comparison to prevent false divergence reports.
        return false;
    }
}

// 兜底防线：即使某条 StateDivergence 消息还是被发了出来/网络乱序送达，
// 收到时也不允许执行踢人/断连逻辑。
// 补丁目标：ChecksumTracker.OnReceivedStateDivergenceMessage（收到对端状态分歧通知后的处理）。
// Prefix 在有桥接 peer 时返回 false 跳过原方法（连同其断连处理），否则返回 true 走原版。
// Safety net: even if a StateDivergence message is still sent / arrives out of order,
// never allow the kick/disconnect logic to run upon receiving it.
// Patch target: ChecksumTracker.OnReceivedStateDivergenceMessage (handling an incoming peer state-divergence notice).
// The prefix returns false to skip the original method (including its disconnect handling) when a bridged peer exists; otherwise true runs vanilla.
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
        // 仅在存在桥接 peer 时拦截；单人模式返回 true 保持原版行为。
        // Only intercept when a bridged peer exists; singleplayer returns true to keep vanilla behavior.
        return BridgeSession.PeerCount <= 0;
    }
}
