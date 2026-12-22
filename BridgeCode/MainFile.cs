using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;

namespace Sts2CompatBridge;

// 解决的问题：本 mod 的统一入口。游戏通过 [ModInitializer] 在 mod 加载阶段调用 Initialize，
// 这里按严格先后顺序完成：
// 1) 先初始化需要「早于补丁挂钩/早于游戏序列化」的组件（存档协调器、枚举位宽缓存、内容过滤列表）；
// 2) 再用 Harmony 以 BridgeSession.ModId 为实例 id 批量打上本程序集内所有 [HarmonyPatch] 类；
// 3) 最后追加需要持有 harmony 实例的手动补丁（强制加房）与 BaseLib 自定义消息安全兜底。
// 顺序很重要：EnumWidthPatch/ContentFilterLists 必须在任何网络读写或 Harmony 补丁生效前把静态缓存改好。
// Problem solved: unified entry point of this mod. The game calls Initialize during mod loading via [ModInitializer];
// here we perform the following in strict order:
// 1) First initialize components that must run before patch hooking / game serialization (save reconciler, enum width cache, content filter lists);
// 2) Then use Harmony with BridgeSession.ModId as the instance id to batch-apply all [HarmonyPatch] classes in this assembly;
// 3) Finally add manual patches needing the harmony instance (force join) and the BaseLib custom-message safety fallback.
// Order matters: EnumWidthPatch/ContentFilterLists must adjust static caches before any network I/O or Harmony patches take effect.
[ModInitializer(nameof(Initialize))]
public partial class MainFile : Node
{
    // 游戏 mod 加载器调用的初始化回调（方法名由 ModInitializer 特性参数 nameof(Initialize) 指定）。
    // Initialization callback invoked by the game's mod loader (method name specified by ModInitializer's nameof(Initialize) attribute argument).
    public static void Initialize()
    {
        // 先做不依赖 Harmony 的静态缓存/状态初始化，避免后续任何补丁或联机路径看到未配置状态。
        // First initialize static caches/state that don't depend on Harmony, so later patches or network paths never see unconfigured state.
        Sts2CompatBridge.Patches.ExtendedSaveReconciler.EnsureInitialized();
        Sts2CompatBridge.Patches.EnumWidthPatch.Apply();
        Sts2CompatBridge.Patches.ContentFilterLists.EnsureInitialized();
        var harmony = new Harmony(BridgeSession.ModId);
        // 批量扫描并应用本 mod 程序集中带 [HarmonyPatch] 特性的所有类（映射/消息类型等补丁）。
        // Batch-scan and apply all classes with [HarmonyPatch] in this mod assembly (mapping/message type patches, etc.).
        harmony.PatchAll(Assembly.GetExecutingAssembly());
        // 需要传入 harmony 实例手动挂载的补丁；失败只告警，不阻断其余初始化。
        // Patches that require the harmony instance to be attached manually; failures only warn and do not block the rest of initialization.
        try { Sts2CompatBridge.Patches.ForceJoinPatches.Apply(harmony); } catch (System.Exception e) { MegaCrit.Sts2.Core.Logging.Log.Warn($"[{BridgeSession.ModId}] force-join patch apply failed: {e.Message}"); }
        // BaseLib 自定义消息相关的安全补丁为可选能力，缺失/异常时静默跳过。
        // The BaseLib custom-message safety patch is optional; silently skip if missing or on exception.
        try { Sts2CompatBridge.Patches.BaseLibCustomMessageSafety.EnsureInitialized(); } catch (System.Exception) { }
        MegaCrit.Sts2.Core.Logging.Log.Info($"[{BridgeSession.ModId}] initialized");
    }
}
