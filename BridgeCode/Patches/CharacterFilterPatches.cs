using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Saves;
using Sts2CompatBridge.Patches;

namespace Sts2CompatBridge;

public static class CharacterFilterPatches
{
    public const string KeyUnavailable = "STS2BRIDGE.CHARACTER_UNAVAILABLE";
    public const string KeyUnavailableNoMod = "STS2BRIDGE.CHARACTER_UNAVAILABLE_NOMOD";
    public const string KeyBlockedInfo = "STS2BRIDGE.CHARACTER_BLOCKED_INFO";
    public const string KeyBlockedNoMod = "STS2BRIDGE.CHARACTER_BLOCKED_NOMOD";

    private static readonly object _locLock = new();
    private static bool _localeCallbackRegistered;
    private static int _initialized;

    private static readonly ConditionalWeakTable<NCharacterSelectButton, object> _bridgeBlocked = new();

    private static readonly FieldInfo? _fIsLocked = AccessTools.Field(typeof(NCharacterSelectButton), "_isLocked");
    private static readonly FieldInfo? _fIcon = AccessTools.Field(typeof(NCharacterSelectButton), "_icon");
    private static readonly FieldInfo? _fLock = AccessTools.Field(typeof(NCharacterSelectButton), "_lock");
    private static readonly MethodInfo? _mRefreshState = AccessTools.Method(typeof(NCharacterSelectButton), "RefreshState");

    private static readonly FieldInfo? _fRandomButton = AccessTools.Field(typeof(NCharacterSelectScreen), "_randomCharacterButton");
    private static readonly MethodInfo? _mUpdateRandomVisibility = AccessTools.Method(typeof(NCharacterSelectScreen), "UpdateRandomCharacterVisibility");

    public static IEnumerable<CharacterModel> AllowedCharactersAsEnumerable()
    {
        return BridgeSession.AllowedCharacters();
    }

    /// <summary>Filter an existing character sequence (e.g. BaseLib's random-eligible pool) by cross-peer availability.</summary>
    public static IEnumerable<CharacterModel> FilterAllowedCharacters(IEnumerable<CharacterModel> source)
    {
        if (source == null)
        {
            yield break;
        }
        foreach (CharacterModel c in source)
        {
            if (BridgeSession.IsCharacterAllowed(c.Id))
            {
                yield return c;
            }
        }
    }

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
            Log.Error($"[Sts2CompatBridge] failed to subscribe AvailabilityChanged: {e}");
        }
        try
        {
            EnsureLoc();
        }
        catch (Exception e)
        {
            Log.Warn($"[Sts2CompatBridge] EnsureLoc at init failed: {e}");
        }
    }

    public static bool EnsureLoc()
    {
        lock (_locLock)
        {
            try
            {
                LocManager? mgr = LocManager.Instance;
                if (mgr == null)
                {
                    return false;
                }
                if (!MergeKeys(mgr))
                {
                    return false;
                }
                if (!_localeCallbackRegistered)
                {
                    _localeCallbackRegistered = true;
                    try
                    {
                        mgr.SubscribeToLocaleChange(ReInjectLoc);
                    }
                    catch (Exception e)
                    {
                        Log.Warn($"[Sts2CompatBridge] SubscribeToLocaleChange failed: {e}");
                    }
                }
                return true;
            }
            catch (Exception e)
            {
                Log.Warn($"[Sts2CompatBridge] EnsureLoc failed: {e}");
                return false;
            }
        }
    }

    private static void ReInjectLoc()
    {
        lock (_locLock)
        {
            try
            {
                LocManager? mgr = LocManager.Instance;
                if (mgr != null)
                {
                    MergeKeys(mgr);
                }
            }
            catch (Exception e)
            {
                Log.Warn($"[Sts2CompatBridge] ReInjectLoc failed: {e}");
            }
        }
    }

    private static bool MergeKeys(LocManager mgr)
    {
        LocTable? table;
        try
        {
            table = mgr.GetTable("main_menu_ui");
        }
        catch (Exception)
        {
            return false;
        }
        if (table == null)
        {
            return false;
        }
        if (table.IsLocalKey(KeyUnavailable) && table.IsLocalKey(KeyUnavailableNoMod) &&
            table.IsLocalKey(KeyBlockedInfo) && table.IsLocalKey(KeyBlockedNoMod))
        {
            return true;
        }
        table.MergeWith(new Dictionary<string, string>
        {
            [KeyUnavailable] = "该角色需要对方也安装对应 mod [{mod}] / Requires the other player(s) to install mod '{mod}'",
            [KeyUnavailableNoMod] = "该角色在对方未安装 / Unavailable on another player's install",
            [KeyBlockedInfo] = "{desc}\n\n[color=#ffcc66]需要安装 mod：{mod}[/color]\n[color=#ffcc66]已安装该 mod 的玩家：{players}[/color]",
            [KeyBlockedNoMod] = "{desc}\n\n[color=#ffcc66]其他玩家未安装该角色对应的 mod[/color]"
        });
        return table.IsLocalKey(KeyUnavailable) && table.IsLocalKey(KeyUnavailableNoMod) &&
            table.IsLocalKey(KeyBlockedInfo) && table.IsLocalKey(KeyBlockedNoMod);
    }

    private static void OnAvailabilityChanged()
    {
        try
        {
            Callable.From(ApplyAll).CallDeferred();
        }
        catch (Exception e)
        {
            Log.Warn($"[Sts2CompatBridge] CallDeferred failed, applying directly: {e}");
            ApplyAll();
        }
    }

    public static void ApplyAll()
    {
        try
        {
            EnsureInitialized();
            SceneTree? tree = Engine.GetMainLoop() as SceneTree;
            if (tree?.Root == null)
            {
                return;
            }
            foreach (Node node in tree.Root.FindChildren("*", "", true, false))
            {
                if (node is NCharacterSelectButton button)
                {
                    ApplyToButton(button);
                }
                else if (node is NCharacterSelectScreen screen)
                {
                    CharacterSyncPatches.SyncScreen(screen);
                    RefreshScreen(screen);
                }
            }
            CharacterSyncPatches.SyncAll();
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ApplyAll failed: {e}");
        }
    }

    private static void RefreshScreen(NCharacterSelectScreen screen)
    {
        try
        {
            if (_mUpdateRandomVisibility != null)
            {
                _mUpdateRandomVisibility.Invoke(screen, null);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Sts2CompatBridge] UpdateRandomCharacterVisibility invoke failed: {e}");
        }
        EnforceRandomVisibility(screen);
    }

    public static void EnforceRandomVisibility(NCharacterSelectScreen screen)
    {
        try
        {
            if (screen == null || !GodotObject.IsInstanceValid(screen))
            {
                return;
            }
            List<CharacterModel> allowed = BridgeSession.AllowedCharacters();
            if (allowed.Count >= ModelDb.AllCharacters.Count())
            {
                return;
            }
            if (_fRandomButton?.GetValue(screen) is NCharacterSelectButton randomButton && GodotObject.IsInstanceValid(randomButton))
            {
                randomButton.Visible = false;
            }
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] EnforceRandomVisibility failed: {e}");
        }
    }

    private static bool IsBridgeBlockedTarget(CharacterModel? character)
    {
        return character != null && character is not RandomCharacter && character is not RotatingCharacter;
    }

    public static void ApplyToButton(NCharacterSelectButton button)
    {
        try
        {
            if (button == null || !GodotObject.IsInstanceValid(button))
            {
                return;
            }
            CharacterModel? character = button.Character;
            if (!IsBridgeBlockedTarget(character))
            {
                return;
            }
            bool allowed = BridgeSession.IsCharacterAllowed(character!.Id);
            bool wasBlocked = _bridgeBlocked.TryGetValue(button, out object? originalState);
            if (!allowed)
            {
                if (!wasBlocked)
                {
                    Log.Info($"[Sts2CompatBridge] Disabled character {BridgeSession.ModelKey(character.Id)}: not present on every peer");
                    bool originallyUnlocked = true;
                    try
                    {
                        originallyUnlocked = SaveManager.Instance.GenerateUnlockStateFromProgress().Characters.Contains(character);
                    }
                    catch (Exception)
                    {
                    }
                    _bridgeBlocked.Remove(button);
                    _bridgeBlocked.Add(button, originallyUnlocked);
                }
                ApplyLockedVisuals(button, character);
            }
            else if (wasBlocked)
            {
                Log.Info($"[Sts2CompatBridge] Re-enabled character {BridgeSession.ModelKey(character.Id)}: now available on every peer");
                _bridgeBlocked.Remove(button);
                bool originallyUnlocked = originalState is bool b && b;
                RestoreVisuals(button, character, originallyUnlocked);
            }
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ApplyToButton failed: {e}");
        }
    }

    public static void MarkBlocked(NCharacterSelectButton button, CharacterModel character)
    {
        bool originallyUnlocked = true;
        try
        {
            originallyUnlocked = SaveManager.Instance.GenerateUnlockStateFromProgress().Characters.Contains(character);
        }
        catch (Exception)
        {
        }
        _bridgeBlocked.Remove(button);
        _bridgeBlocked.Add(button, originallyUnlocked);
    }

    public static void ApplyLockedVisuals(NCharacterSelectButton button, CharacterModel character)
    {
        try
        {
            _fIsLocked?.SetValue(button, true);
            if (_fIcon?.GetValue(button) is TextureRect icon)
            {
                icon.Texture = character.CharacterSelectLockedIcon;
            }
            if (_fLock?.GetValue(button) is TextureRect lockRect)
            {
                lockRect.Visible = true;
            }
            if (character is RemotePlaceholderCharacter)
            {
                CharacterSyncPatches.ApplyPlaceholderVisuals(button);
            }
            RefreshState(button);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ApplyLockedVisuals failed: {e}");
        }
    }

    private static void RestoreVisuals(NCharacterSelectButton button, CharacterModel character, bool originallyUnlocked)
    {
        try
        {
            _fIsLocked?.SetValue(button, !originallyUnlocked);
            if (_fIcon?.GetValue(button) is TextureRect icon)
            {
                icon.Texture = originallyUnlocked ? character.CharacterSelectIcon : character.CharacterSelectLockedIcon;
            }
            if (_fLock?.GetValue(button) is TextureRect lockRect)
            {
                lockRect.Visible = !originallyUnlocked;
            }
            RefreshState(button);
            if (originallyUnlocked)
            {
                button.Enable();
            }
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] RestoreVisuals failed: {e}");
        }
    }

    private static void RefreshState(NCharacterSelectButton button)
    {
        try
        {
            _mRefreshState?.Invoke(button, null);
        }
        catch (Exception)
        {
            // RefreshPlayerIcons touches _delegate.Lobby which is null while the screen is still
            // being constructed (InitCharacterButtons runs before the lobby exists). The visual
            // lock fields are already applied before this call, so silently ignore it.
        }
    }

    public static string FormatModDisplay(CharacterUiInfo info)
    {
        string id = info.ModId ?? "";
        string name = info.ModName ?? "";
        if (string.IsNullOrEmpty(id))
        {
            return "";
        }
        if (string.IsNullOrEmpty(name) || name == id)
        {
            return id;
        }
        return $"{name}（{id}）";
    }

    public static string PlayersText(string? modId)
    {
        List<string> players = BridgeSession.PlayersWithMod(modId);
        return players.Count > 0 ? string.Join("、", players) : "（无）";
    }

    public static LocString BuildBlockedLocString(CharacterUiInfo info)
    {
        EnsureLoc();
        string desc = info.Description ?? "";
        if (string.IsNullOrEmpty(info.ModId))
        {
            LocString locNoMod = new LocString("main_menu_ui", KeyBlockedNoMod);
            locNoMod.Add("desc", desc);
            return locNoMod;
        }
        LocString loc = new LocString("main_menu_ui", KeyBlockedInfo);
        loc.Add("desc", desc);
        loc.Add("mod", FormatModDisplay(info));
        loc.Add("players", PlayersText(info.ModId));
        return loc;
    }

    public static string BuildBlockedDescription(CharacterUiInfo info)
    {
        try
        {
            return BuildBlockedLocString(info).GetFormattedText();
        }
        catch (Exception e)
        {
            Log.Warn($"[Sts2CompatBridge] BuildBlockedDescription failed: {e.Message}");
            return (info.Description ?? "") + "\n\n需要安装 mod：" + FormatModDisplay(info) + "\n已安装该 mod 的玩家：" + PlayersText(info.ModId);
        }
    }

    public static bool IsBlockedByBridge(CharacterModel? character)
    {
        if (!IsBridgeBlockedTarget(character))
        {
            return false;
        }
        return !BridgeSession.IsCharacterAllowed(character!.Id);
    }
}

[HarmonyPatch(typeof(NCharacterSelectButton), nameof(NCharacterSelectButton.Init))]
internal static class CharacterSelectButtonInitPatch
{
    [HarmonyPostfix]
    private static void Postfix(NCharacterSelectButton __instance, CharacterModel character)
    {
        try
        {
            CharacterFilterPatches.EnsureInitialized();
            if (!CharacterFilterPatches.IsBlockedByBridge(character))
            {
                return;
            }
            CharacterFilterPatches.MarkBlocked(__instance, character);
            CharacterFilterPatches.ApplyLockedVisuals(__instance, character);
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] NCharacterSelectButton.Init postfix failed: {e}");
        }
    }
}

[HarmonyPatch(typeof(CharacterModel), nameof(CharacterModel.GetUnlockText))]
internal static class CharacterModelGetUnlockTextPatch
{
    [HarmonyPrefix]
    private static bool Prefix(CharacterModel __instance, ref LocString __result)
    {
        try
        {
            if (__instance is RandomCharacter || __instance is RotatingCharacter)
            {
                return true;
            }
            CharacterFilterPatches.EnsureInitialized();
            bool placeholder = __instance is RemotePlaceholderCharacter;
            if (!placeholder && BridgeSession.IsCharacterAllowed(__instance.Id))
            {
                return true;
            }
            if (!CharacterFilterPatches.EnsureLoc())
            {
                __result = new LocString("main_menu_ui", "CHARACTER_SELECT.locked.title");
                return false;
            }
            CharacterUiInfo? info = BridgeSession.GetCharacterInfo(BridgeSession.ModelKey(__instance.Id));
            if (info != null)
            {
                __result = CharacterFilterPatches.BuildBlockedLocString(info);
                return false;
            }
            string? modId = BridgeSession.GetOwningModId(__instance.Id);
            if (!string.IsNullOrEmpty(modId))
            {
                LocString loc = new LocString("main_menu_ui", CharacterFilterPatches.KeyUnavailable);
                loc.Add("mod", modId!);
                __result = loc;
            }
            else
            {
                __result = new LocString("main_menu_ui", CharacterFilterPatches.KeyUnavailableNoMod);
            }
            return false;
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] CharacterModel.GetUnlockText prefix failed: {e}");
            return true;
        }
    }
}

[HarmonyPatch(typeof(NCharacterSelectScreen), "InitCharacterButtons")]
internal static class CharacterSelectScreenInitButtonsPatch
{
    [HarmonyPostfix]
    private static void Postfix(NCharacterSelectScreen __instance)
    {
        CharacterFilterPatches.EnsureInitialized();
        CharacterFilterPatches.ApplyAll();
    }
}

[HarmonyPatch(typeof(NCharacterSelectScreen), nameof(NCharacterSelectScreen.OnSubmenuOpened))]
internal static class CharacterSelectScreenSubmenuOpenedPatch
{
    [HarmonyPostfix]
    private static void Postfix(NCharacterSelectScreen __instance)
    {
        CharacterFilterPatches.ApplyAll();
    }
}

[HarmonyPatch(typeof(NCharacterSelectScreen), "UpdateRandomCharacterVisibility")]
internal static class CharacterSelectScreenRandomVisibilityPatch
{
    [HarmonyPostfix]
    private static void Postfix(NCharacterSelectScreen __instance)
    {
        CharacterFilterPatches.EnforceRandomVisibility(__instance);
    }
}

[HarmonyPatch(typeof(StartRunLobby), "BeginRunLocally")]
internal static class StartRunLobbyBeginRunLocallyPatch
{
    private static readonly MethodInfo? FromMethod = AccessTools.PropertyGetter(typeof(ModelDb), nameof(ModelDb.AllCharacters));
    // Direct swap: replaces the no-arg ModelDb.AllCharacters getter call with our no-arg source.
    private static readonly MethodInfo? DirectToMethod = AccessTools.Method(typeof(CharacterFilterPatches), nameof(CharacterFilterPatches.AllowedCharactersAsEnumerable));
    // Wrap: filters an existing IEnumerable<CharacterModel> already on the stack (BaseLib's GetRandomEligibleCharacters).
    private static readonly MethodInfo? ToMethod = AccessTools.Method(typeof(CharacterFilterPatches), nameof(CharacterFilterPatches.FilterAllowedCharacters));

    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        try
        {
            List<CodeInstruction> list = instructions.ToList();
            MethodInfo? from = FromMethod;
            MethodInfo? to = ToMethod;
            MethodInfo? directTo = DirectToMethod;
            if (from == null || to == null || directTo == null)
            {
                Log.Error("[Sts2CompatBridge] BeginRunLocally transpiler: method lookup failed; skipping");
                return list;
            }
            int replacedDirect = 0;
            int wrapped = 0;
            for (int i = 0; i < list.Count; i++)
            {
                CodeInstruction ins = list[i];
                if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt) && ins.operand is MethodInfo mi)
                {
                    if (mi == from || (mi.Name == from.Name && mi.DeclaringType?.FullName == from.DeclaringType?.FullName))
                    {
                        // No previous transpiler touched the getter: swap the no-arg getter with our no-arg source.
                        ins.operand = directTo;
                        replacedDirect++;
                    }
                    else if (mi.Name == "GetRandomEligibleCharacters" && mi.DeclaringType?.FullName?.StartsWith("BaseLib.") == true)
                    {
                        // BaseLib already swapped ModelDb.AllCharacters -> GetRandomEligibleCharacters().
                        // Keep its call, then funnel the result through our cross-peer filter.
                        list.Insert(i + 1, new CodeInstruction(OpCodes.Call, to));
                        wrapped++;
                        i++;
                    }
                }
            }
            Log.Info($"[Sts2CompatBridge] BeginRunLocally transpiler: swapped {replacedDirect}, wrapped BaseLib pool {wrapped}");
            return list;
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] BeginRunLocally transpiler failed: {e}");
            return instructions;
        }
    }
}

[HarmonyPatch(typeof(StartRunLobby), nameof(StartRunLobby.SetLocalCharacter))]
internal static class StartRunLobbySetLocalCharacterPatch
{
    [HarmonyPrefix]
    private static bool Prefix(CharacterModel character)
    {
        try
        {
            if (CharacterFilterPatches.IsBlockedByBridge(character))
            {
                Log.Warn($"[Sts2CompatBridge] Blocked SetLocalCharacter for unavailable character {BridgeSession.ModelKey(character!.Id)}");
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] SetLocalCharacter prefix failed: {e}");
        }
        return true;
    }
}

[HarmonyPatch(typeof(StartRunLobby), "ChangeCharacter")]
internal static class StartRunLobbyChangeCharacterPatch
{
    [HarmonyPrefix]
    private static bool Prefix(ulong playerId, CharacterModel character)
    {
        try
        {
            if (CharacterFilterPatches.IsBlockedByBridge(character))
            {
                Log.Warn($"[Sts2CompatBridge] Blocked ChangeCharacter for player {playerId}, unavailable character {BridgeSession.ModelKey(character!.Id)}");
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] ChangeCharacter prefix failed: {e}");
        }
        return true;
    }
}
