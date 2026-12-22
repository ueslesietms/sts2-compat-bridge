using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;

namespace Sts2CompatBridge;

[ModInitializer(nameof(Initialize))]
public partial class MainFile : Node
{
    public static void Initialize()
    {
        Sts2CompatBridge.Patches.ExtendedSaveReconciler.EnsureInitialized();
        Sts2CompatBridge.Patches.EnumWidthPatch.Apply();
        Sts2CompatBridge.Patches.ContentFilterLists.EnsureInitialized();
        var harmony = new Harmony(BridgeSession.ModId);
        harmony.PatchAll(Assembly.GetExecutingAssembly());
        try { Sts2CompatBridge.Patches.ForceJoinPatches.Apply(harmony); } catch (System.Exception e) { MegaCrit.Sts2.Core.Logging.Log.Warn($"[{BridgeSession.ModId}] force-join patch apply failed: {e.Message}"); }
        try { Sts2CompatBridge.Patches.BaseLibCustomMessageSafety.EnsureInitialized(); } catch (System.Exception) { }
        MegaCrit.Sts2.Core.Logging.Log.Info($"[{BridgeSession.ModId}] initialized");
    }
}
