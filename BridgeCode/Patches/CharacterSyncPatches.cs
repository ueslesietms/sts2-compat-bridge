// CharacterSyncPatches.cs —— 远端角色占位按钮与 mod 缺失提示的界面同步。
// 解决的问题：联机房间中其他玩家可能安装了本地没有的角色 mod，或者本地没有某角色。
// 本文件在本地角色选择界面为「只在对方那里存在」的角色动态创建占位按钮（显示 "?"，
// 带 mod 缺失提示），并在选中被禁/占位角色时改写右侧详情面板，说明缺少哪个 mod；
// 同时提供把占位情况写进游戏角色选择界面的入口，供 CharacterFilterPatches 调用。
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

// 中文：远端角色的纯界面占位模型：某个角色存在于其他玩家的 mod 集合中，但本端未安装。
// 由于真正的 CharacterModel 构造函数会检查 ModelDb（本端没有该角色会失败），
// 实例通过 GetUninitializedObject 绕过构造函数创建，只手动设置 Id；
// 其余属性全部返回安全占位值，仅用于渲染按钮与生成提示文案，不参与实际游戏逻辑。
/// <summary>
/// UI-only stand-in for a character that exists on another peer's mod set but is not installed locally.
/// The real CharacterModel constructor checks ModelDb, so instances are created uninitialized with only Id set.
/// </summary>
internal sealed class RemotePlaceholderCharacter : CharacterModel
{
    // 占位属性全部返回最小/安全值：避免基类或 UI 在未知角色上调用卡池、初始牌组等时崩溃。
    // 锁定图标与选择图标使用游戏自带的 "locked random" 占位图。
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

    // 反射 AbstractModel 的自动属性后备字段 <Id>k__BackingField：
    // 因为未走构造函数，只能直接写 backing field 来设置模型 Id。
    private static readonly FieldInfo? IdField = AccessTools.Field(typeof(AbstractModel), "<Id>k__BackingField");

    // 从 "CATEGORY.entry" 形式的 key 建占位角色；第一个 '.' 分隔 ModelId 的类别与条目。
    // 无 '.' 时整串作为条目、类别默认 CHARACTER。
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
        // GetUninitializedObject 跳过构造函数（构造函数会查 ModelDb 导致对未知角色抛异常）。
        RemotePlaceholderCharacter placeholder = (RemotePlaceholderCharacter)RuntimeHelpers.GetUninitializedObject(typeof(RemotePlaceholderCharacter));
        IdField?.SetValue(placeholder, new ModelId(category, entry));
        return placeholder;
    }
}

// 同步器：管理角色选择界面上的远端占位按钮（创建/移除/视觉/详情面板）与焦点导航重建。
internal static class CharacterSyncPatches
{
    // 每个角色选择界面各自记录已创建的占位按钮：key -> 按钮节点。
    // ConditionalWeakTable 弱引用界面节点，界面销毁后自动清理。
    private static readonly ConditionalWeakTable<NCharacterSelectScreen, Dictionary<string, NCharacterSelectButton>> PlaceholderButtons = new();

    // 反射缓存界面私有节点/控件字段：用于往按钮容器加占位按钮、读取详情面板与随机按钮。
    // 均为可空，游戏版本字段改名时对应功能静默失效而不崩溃。
    private static readonly FieldInfo? FButtonContainer = AccessTools.Field(typeof(NCharacterSelectScreen), "_charButtonContainer");
    private static readonly FieldInfo? FButtonScene = AccessTools.Field(typeof(NCharacterSelectScreen), "_charSelectButtonScene");
    private static readonly FieldInfo? FRandomButton = AccessTools.Field(typeof(NCharacterSelectScreen), "_randomCharacterButton");
    private static readonly FieldInfo? FNameLabel = AccessTools.Field(typeof(NCharacterSelectScreen), "_name");
    private static readonly FieldInfo? FDescription = AccessTools.Field(typeof(NCharacterSelectScreen), "_description");
    private static readonly FieldInfo? FRelicTitle = AccessTools.Field(typeof(NCharacterSelectScreen), "_relicTitle");
    private static readonly FieldInfo? FRelicDescription = AccessTools.Field(typeof(NCharacterSelectScreen), "_relicDescription");
    private static readonly FieldInfo? FRelicIcon = AccessTools.Field(typeof(NCharacterSelectScreen), "_relicIcon");
    private static readonly FieldInfo? FRelicIconOutline = AccessTools.Field(typeof(NCharacterSelectScreen), "_relicIconOutline");

    // 遍历场景树，找到所有角色选择界面并同步远端占位按钮。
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

    // 把一个界面的占位按钮与远端独有角色列表做差量同步：
    // 删除已不需要的占位按钮，为缺少的角色创建占位按钮；有新按钮时重建焦点邻居。
    public static void SyncScreen(NCharacterSelectScreen screen)
    {
        try
        {
            if (screen == null || !GodotObject.IsInstanceValid(screen))
            {
                return;
            }
            // 按钮容器来自反射，界面构造中可能尚为空/已释放，需校验 Godot 对象有效性。
            Control? container = FButtonContainer?.GetValue(screen) as Control;
            if (container == null || !GodotObject.IsInstanceValid(container))
            {
                return;
            }
            // 期望列表来自会话同步数据：只存在其他玩家端、本端未安装的角色。
            List<CharacterUiInfo> desired = BridgeSession.GetRemoteOnlyCharacters();
            Dictionary<string, NCharacterSelectButton> existing = PlaceholderButtons.GetOrCreateValue(screen);

            // 先清理过期占位按钮（对方已不再拥有或角色已变为本地可用）。
            List<string> stale = existing.Keys.Where(k => !desired.Any(d => d.Key == k)).ToList();
            foreach (string key in stale)
            {
                if (existing.TryGetValue(key, out NCharacterSelectButton? oldButton))
                {
                    if (oldButton != null && GodotObject.IsInstanceValid(oldButton))
                    {
                        // QueueFree 延迟到帧末释放，避免在遍历/信号回调中直接销毁节点。
                        oldButton.QueueFree();
                    }
                }
                existing.Remove(key);
            }

            // 再补齐缺失的占位按钮；任何一步失败都只跳过该按钮，不影响其他角色。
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

            // 新增了子节点会打乱手柄/键盘焦点链，需要重建上下左右邻居。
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

    // 为单个远端角色创建占位按钮：加载并实例化按钮场景、加到容器、
    // 用 RemotePlaceholderCharacter 初始化后套用锁定/占位外观。
    private static NCharacterSelectButton? CreatePlaceholderButton(NCharacterSelectScreen screen, Control container, CharacterUiInfo info)
    {
        // 优先复用界面自带的按钮场景模板；反射取不到时用约定资源路径兜底。
        PackedScene? scene = FButtonScene?.GetValue(screen) as PackedScene;
        scene ??= ResourceLoader.Load<PackedScene>("res://scenes/screens/char_select/char_select_button.tscn");
        if (scene == null)
        {
            Log.Warn($"[{BridgeSession.ModId}] char-sync: char_select_button scene not found");
            return null;
        }
        NCharacterSelectButton button = scene.Instantiate<NCharacterSelectButton>(PackedScene.GenEditState.Disabled);
        // Godot 节点名只允许安全字符，把 ModelId 里的非法字符（如 '.'）替换成 '_'。
        string nodeName = new string(info.Key.Select(ch => char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' ? ch : '_').ToArray());
        button.Name = "BridgeRemoteChar_" + nodeName;
        // 挂到容器后立即调整到随机按钮之前，保持角色顺序在随机按钮左侧。
        container.AddChild(button);
        NCharacterSelectButton? randomButton = FRandomButton?.GetValue(screen) as NCharacterSelectButton;
        // 仅当随机按钮与本按钮同容器时才调整位置；随机按钮可能被隐藏或不在此容器。
        if (randomButton != null && GodotObject.IsInstanceValid(randomButton) && randomButton.GetParent() == container)
        {
            container.MoveChild(button, Math.Max(0, randomButton.GetIndex() - 1));
        }
        RemotePlaceholderCharacter placeholder = RemotePlaceholderCharacter.Create(info.Key);
        // 初始化失败（如模板/参数变化）时销毁按钮并返回 null，避免留下半初始化节点。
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
        // 与本地角色过滤保持同一套状态：先标记被桥接锁定，再套锁定视觉（会触发占位符号绘制）。
        CharacterFilterPatches.MarkBlocked(button, placeholder);
        CharacterFilterPatches.ApplyLockedVisuals(button, placeholder);
        return button;
    }

    // 绘制远端占位按钮的特殊视觉：清空原图标，叠加一个居中的金色 "?" 符号。
    public static void ApplyPlaceholderVisuals(NCharacterSelectButton button)
    {
        try
        {
            if (button == null || !GodotObject.IsInstanceValid(button))
            {
                return;
            }
            // 反射拿 _icon 清空纹理，避免显示错误的本地角色图标。
            TextureRect? icon = AccessTools.Field(typeof(NCharacterSelectButton), "_icon")?.GetValue(button) as TextureRect;
            if (icon != null)
            {
                icon.Texture = null;
            }
            // 节点名固定用于判重：重复调用 ApplyLockedVisuals 时不会叠加多个 "?"。
            if (button.GetNodeOrNull<Control>("BridgePlaceholderSymbol") != null)
            {
                return;
            }
            // Use plain Label: MegaLabel asserts a theme font override in _Ready() and throws when built in code.
            // 用普通 Label 而不是 MegaLabel：MegaLabel 在 _Ready 中要求主题字体覆盖，纯代码创建会抛异常。
            Label symbol = new Label
            {
                Name = "BridgePlaceholderSymbol",
                Text = "?",
                // MouseFilter=Ignore：让鼠标事件穿透到父按钮，不阻挡按钮点击/悬停。
                MouseFilter = Control.MouseFilterEnum.Ignore,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            symbol.AddThemeColorOverride("font_color", new Color(1f, 0.82f, 0.35f));
            symbol.AddThemeColorOverride("font_outline_color", new Color(0.10f, 0.06f, 0.02f));
            symbol.AddThemeConstantOverride("outline_size", 6);
            symbol.AddThemeFontSizeOverride("font_size", 64);
            // 放到按钮子节点最底层（索引 0），避免覆盖按钮原有的锁定图标/边框等子节点。
            button.AddChild(symbol);
            button.MoveChild(symbol, 0);
            // 铺满整个按钮区域，使 "?" 居中显示。
            symbol.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            // 字体大小依赖按钮实际尺寸，构造阶段 Size 可能尚未布局完成，
            // 因此用 CallDeferred 等一帧布局后再按按钮高度动态调整（约 52%）。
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

    // 当选中被禁角色或远端占位角色时，改写右侧详情面板：
    // 显示角色名、被禁说明（缺 mod/已安装玩家），清空遗物信息并隐藏遗物图标，
    // 避免面板残留上一个角色或无效占位数据导致的误导展示。
    public static void ApplyBlockedInfoPanel(NCharacterSelectScreen screen, CharacterModel character)
    {
        try
        {
            if (screen == null || character == null)
            {
                return;
            }
            // 只对会话中登记过的角色 UI 信息生效（本端已知其标题/描述/mod 信息）。
            string key = BridgeSession.ModelKey(character.Id);
            CharacterUiInfo? info = BridgeSession.GetCharacterInfo(key);
            if (info == null)
            {
                return;
            }
            if (FNameLabel?.GetValue(screen) is MegaLabel nameLabel)
            {
            // 标题空时退化为 ModelId key，保证面板总有可读文字。
                nameLabel.SetTextAutoSize(string.IsNullOrWhiteSpace(info.Title) ? key : info.Title);
            }
            if (FDescription?.GetValue(screen) is MegaRichTextLabel description)
            {
                description.Text = CharacterFilterPatches.BuildBlockedDescription(info);
            }
            // 清空遗物标题/描述/null 图标：占位角色没有真实遗物，避免显示旧数据。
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

    // 重建按钮容器内可见控件的焦点邻居：
    // 上下指向自身、左右在可见按钮间循环，保证手柄/键盘焦点不会落到已隐藏/已删除节点。
    private static void RebuildFocusNeighbors(Control container)
    {
        try
        {
            List<Control> list = container.GetChildren().OfType<Control>().Where(c => c.Visible).ToList();
            if (list.Count == 0)
            {
                return;
            }
            // 按当前可见子节点顺序设置左右循环邻居；节点路径需为场景树内有效路径（容器需已在树中）。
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

// Harmony 补丁：NCharacterSelectScreen.SelectCharacter（选中某个角色按钮）。
// Postfix 在游戏完成选中逻辑后，若选中的是被禁角色或远端占位角色，
// 用被禁说明覆盖右侧详情面板。
[HarmonyPatch(typeof(NCharacterSelectScreen), nameof(NCharacterSelectScreen.SelectCharacter))]
internal static class CharacterSelectScreenSelectSyncPatch
{
    [HarmonyPostfix]
    // Postfix：按钮可能为空或尚未绑定角色，先做空值保护。
    private static void Postfix(NCharacterSelectScreen __instance, NCharacterSelectButton charSelectButton)
    {
        try
        {
            CharacterModel? character = charSelectButton?.Character;
            if (character == null)
            {
                return;
            }
            // 普通且可用的角色走游戏原有详情展示，无需干预。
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
