using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Characters;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.addons.mega_text;

namespace Sts2CompatBridge.Patches;

/// <summary>
/// UI-only stand-in for a character that exists on another peer's mod set but is not installed locally.
/// The real CharacterModel constructor checks ModelDb, so instances are created uninitialized with only Id set.
/// </summary>
internal sealed class RemotePlaceholderCharacter : CharacterModel
{
    public override Color NameColor => StsColors.gold;
    public override CharacterGender Gender => CharacterGender.Neutral;
    protected override CharacterModel? UnlocksAfterRunAs => null;
    public override int StartingHp => 1;
    public override int StartingGold => 1;
    public override CardPoolModel CardPool => null!;
    public override RelicPoolModel RelicPool => null!;
    public override PotionPoolModel PotionPool => null!;
    public override IEnumerable<CardModel> StartingDeck => Array.Empty<CardModel>();
    public override IReadOnlyList<RelicModel> StartingRelics => new List<RelicModel> { ModelDb.Relic<Circlet>() };
    public override float AttackAnimDelay => 0f;
    public override float CastAnimDelay => 0f;
    public override List<string> GetArchitectAttackVfx() => new List<string>();
    public override string CharacterSelectSfx => "event:/sfx/characters/ironclad/ironclad_select";
    protected override string CharacterSelectIconPath => ImageHelper.GetImagePath("packed/character_select/char_select_random_locked.png");
    protected override string CharacterSelectLockedIconPath => ImageHelper.GetImagePath("packed/character_select/char_select_random_locked.png");

    private static readonly FieldInfo? IdField = AccessTools.Field(typeof(AbstractModel), "<Id>k__BackingField");

    public static RemotePlaceholderCharacter Create(string key)
    {
        string category = "CHARACTER";
        string entry = key;
        int dot = key.IndexOf('.');
        if (dot > 0 && dot < key.Length - 1)
        {
            category = key.Substring(0, dot);
            entry = key.Substring(dot + 1);
        }
        RemotePlaceholderCharacter placeholder = (RemotePlaceholderCharacter)RuntimeHelpers.GetUninitializedObject(typeof(RemotePlaceholderCharacter));
        IdField?.SetValue(placeholder, new ModelId(category, entry));
        return placeholder;
    }
}

internal static class CharacterSyncPatches
{
    private static readonly ConditionalWeakTable<NCharacterSelectScreen, Dictionary<string, NCharacterSelectButton>> PlaceholderButtons = new();

    private static readonly FieldInfo? FButtonContainer = AccessTools.Field(typeof(NCharacterSelectScreen), "_charButtonContainer");
    private static readonly FieldInfo? FButtonScene = AccessTools.Field(typeof(NCharacterSelectScreen), "_charSelectButtonScene");
    private static readonly FieldInfo? FRandomButton = AccessTools.Field(typeof(NCharacterSelectScreen), "_randomCharacterButton");
    private static readonly FieldInfo? FNameLabel = AccessTools.Field(typeof(NCharacterSelectScreen), "_name");
    private static readonly FieldInfo? FDescription = AccessTools.Field(typeof(NCharacterSelectScreen), "_description");
    private static readonly FieldInfo? FRelicTitle = AccessTools.Field(typeof(NCharacterSelectScreen), "_relicTitle");
    private static readonly FieldInfo? FRelicDescription = AccessTools.Field(typeof(NCharacterSelectScreen), "_relicDescription");
    private static readonly FieldInfo? FRelicIcon = AccessTools.Field(typeof(NCharacterSelectScreen), "_relicIcon");
    private static readonly FieldInfo? FRelicIconOutline = AccessTools.Field(typeof(NCharacterSelectScreen), "_relicIconOutline");

    public static void SyncAll()
    {
        try
        {
            SceneTree? tree = Engine.GetMainLoop() as SceneTree;
            if (tree?.Root == null)
            {
                return;
            }
            foreach (Node node in tree.Root.FindChildren("*", "", true, false))
            {
                if (node is NCharacterSelectScreen screen)
                {
                    SyncScreen(screen);
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] char-sync: SyncAll failed: {e.Message}");
        }
    }

    public static void SyncScreen(NCharacterSelectScreen screen)
    {
        try
        {
            if (screen == null || !GodotObject.IsInstanceValid(screen))
            {
                return;
            }
            Control? container = FButtonContainer?.GetValue(screen) as Control;
            if (container == null || !GodotObject.IsInstanceValid(container))
            {
                return;
            }
            List<CharacterUiInfo> desired = BridgeSession.GetRemoteOnlyCharacters();
            Dictionary<string, NCharacterSelectButton> existing = PlaceholderButtons.GetOrCreateValue(screen);

            List<string> stale = existing.Keys.Where(k => !desired.Any(d => d.Key == k)).ToList();
            foreach (string key in stale)
            {
                if (existing.TryGetValue(key, out NCharacterSelectButton? oldButton))
                {
                    if (oldButton != null && GodotObject.IsInstanceValid(oldButton))
                    {
                        oldButton.QueueFree();
                    }
                }
                existing.Remove(key);
            }

            bool added = false;
            foreach (CharacterUiInfo info in desired)
            {
                if (existing.ContainsKey(info.Key))
                {
                    continue;
                }
                NCharacterSelectButton? button = CreatePlaceholderButton(screen, container, info);
                if (button == null)
                {
                    continue;
                }
                existing[info.Key] = button;
                added = true;
                Log.Info($"[{BridgeSession.ModId}] char-sync: added placeholder button for {info.Key} ({info.Title})");
            }

            if (added)
            {
                RebuildFocusNeighbors(container);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] char-sync: SyncScreen failed: {e.Message}");
        }
    }

    private static NCharacterSelectButton? CreatePlaceholderButton(NCharacterSelectScreen screen, Control container, CharacterUiInfo info)
    {
        PackedScene? scene = FButtonScene?.GetValue(screen) as PackedScene;
        scene ??= ResourceLoader.Load<PackedScene>("res://scenes/screens/char_select/char_select_button.tscn");
        if (scene == null)
        {
            Log.Warn($"[{BridgeSession.ModId}] char-sync: char_select_button scene not found");
            return null;
        }
        NCharacterSelectButton button = scene.Instantiate<NCharacterSelectButton>(PackedScene.GenEditState.Disabled);
        string nodeName = new string(info.Key.Select(ch => char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' ? ch : '_').ToArray());
        button.Name = "BridgeRemoteChar_" + nodeName;
        container.AddChild(button);
        NCharacterSelectButton? randomButton = FRandomButton?.GetValue(screen) as NCharacterSelectButton;
        if (randomButton != null && GodotObject.IsInstanceValid(randomButton) && randomButton.GetParent() == container)
        {
            container.MoveChild(button, Math.Max(0, randomButton.GetIndex() - 1));
        }
        RemotePlaceholderCharacter placeholder = RemotePlaceholderCharacter.Create(info.Key);
        try
        {
            button.Init(placeholder, screen);
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] char-sync: placeholder Init failed for {info.Key}: {e}");
            button.QueueFree();
            return null;
        }
        CharacterFilterPatches.MarkBlocked(button, placeholder);
        CharacterFilterPatches.ApplyLockedVisuals(button, placeholder);
        return button;
    }

    public static void ApplyPlaceholderVisuals(NCharacterSelectButton button)
    {
        try
        {
            if (button == null || !GodotObject.IsInstanceValid(button))
            {
                return;
            }
            TextureRect? icon = AccessTools.Field(typeof(NCharacterSelectButton), "_icon")?.GetValue(button) as TextureRect;
            if (icon != null)
            {
                icon.Texture = null;
            }
            if (button.GetNodeOrNull<Control>("BridgePlaceholderSymbol") != null)
            {
                return;
            }
            // Use plain Label: MegaLabel asserts a theme font override in _Ready() and throws when built in code.
            Label symbol = new Label
            {
                Name = "BridgePlaceholderSymbol",
                Text = "?",
                MouseFilter = Control.MouseFilterEnum.Ignore,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            symbol.AddThemeColorOverride("font_color", new Color(1f, 0.82f, 0.35f));
            symbol.AddThemeColorOverride("font_outline_color", new Color(0.10f, 0.06f, 0.02f));
            symbol.AddThemeConstantOverride("outline_size", 6);
            symbol.AddThemeFontSizeOverride("font_size", 64);
            button.AddChild(symbol);
            button.MoveChild(symbol, 0);
            symbol.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            Callable.From(() =>
            {
                try
                {
                    if (GodotObject.IsInstanceValid(symbol) && GodotObject.IsInstanceValid(button) && button.Size.Y > 0f)
                    {
                        symbol.AddThemeFontSizeOverride("font_size", Math.Max(20, (int)Math.Round(button.Size.Y * 0.52f)));
                    }
                }
                catch
                {
                }
            }).CallDeferred();
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] char-sync: placeholder visuals failed: {e.Message}");
        }
    }

    public static void ApplyBlockedInfoPanel(NCharacterSelectScreen screen, CharacterModel character)
    {
        try
        {
            if (screen == null || character == null)
            {
                return;
            }
            string key = BridgeSession.ModelKey(character.Id);
            CharacterUiInfo? info = BridgeSession.GetCharacterInfo(key);
            if (info == null)
            {
                return;
            }
            if (FNameLabel?.GetValue(screen) is MegaLabel nameLabel)
            {
                nameLabel.SetTextAutoSize(string.IsNullOrWhiteSpace(info.Title) ? key : info.Title);
            }
            if (FDescription?.GetValue(screen) is MegaRichTextLabel description)
            {
                description.Text = CharacterFilterPatches.BuildBlockedDescription(info);
            }
            if (FRelicTitle?.GetValue(screen) is MegaRichTextLabel relicTitle)
            {
                relicTitle.Text = string.Empty;
            }
            if (FRelicDescription?.GetValue(screen) is MegaRichTextLabel relicDescription)
            {
                relicDescription.Text = string.Empty;
            }
            if (FRelicIcon?.GetValue(screen) is TextureRect relicIcon)
            {
                relicIcon.SelfModulate = StsColors.transparentBlack;
            }
            if (FRelicIconOutline?.GetValue(screen) is TextureRect relicIconOutline)
            {
                relicIconOutline.SelfModulate = StsColors.transparentBlack;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] char-sync: ApplyBlockedInfoPanel failed: {e.Message}");
        }
    }

    private static void RebuildFocusNeighbors(Control container)
    {
        try
        {
            List<Control> list = container.GetChildren().OfType<Control>().Where(c => c.Visible).ToList();
            if (list.Count == 0)
            {
                return;
            }
            for (int i = 0; i < list.Count; i++)
            {
                Control c = list[i];
                c.FocusNeighborTop = c.GetPath();
                c.FocusNeighborBottom = c.GetPath();
                c.FocusNeighborLeft = list[(i - 1 + list.Count) % list.Count].GetPath();
                c.FocusNeighborRight = list[(i + 1) % list.Count].GetPath();
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] char-sync: RebuildFocusNeighbors failed: {e.Message}");
        }
    }
}

[HarmonyPatch(typeof(NCharacterSelectScreen), nameof(NCharacterSelectScreen.SelectCharacter))]
internal static class CharacterSelectScreenSelectSyncPatch
{
    [HarmonyPostfix]
    private static void Postfix(NCharacterSelectScreen __instance, NCharacterSelectButton charSelectButton)
    {
        try
        {
            CharacterModel? character = charSelectButton?.Character;
            if (character == null)
            {
                return;
            }
            bool placeholder = character is RemotePlaceholderCharacter;
            bool blocked = CharacterFilterPatches.IsBlockedByBridge(character);
            if (!placeholder && !blocked)
            {
                return;
            }
            CharacterSyncPatches.ApplyBlockedInfoPanel(__instance, character);
        }
        catch (Exception e)
        {
            Log.Warn($"[{BridgeSession.ModId}] char-sync: SelectCharacter postfix failed: {e.Message}");
        }
    }
}
