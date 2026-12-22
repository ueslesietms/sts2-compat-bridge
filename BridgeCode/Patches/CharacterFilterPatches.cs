// CharacterFilterPatches.cs —— 角色选择界面的跨端角色可用性过滤。
// Cross-peer character availability filtering on the character select screen.
// 解决的问题：联机时某角色（或其所属 mod）可能只在部分玩家本地存在。
// Problem solved: in multiplayer, a character (or its mod) may exist locally only on some players.
// 若让本地玩家选中它，其他未安装该角色的玩家无法加载，会导致房间/开局失败。
// If the local player selects it, players who do not have that character cannot load it, causing room/run start failure.
// 本文件在角色选择按钮上把「并非所有玩家都可用」的角色显示为锁定并阻止选择，
// This file displays characters that are "not available on every player" as locked on the character select buttons and blocks selection,
// 同时在角色说明和解锁提示里写明缺少哪个 mod、哪些玩家已安装。
// while stating in the character description and unlock hint which mod is missing and which players have it installed.
// 并通过 Harmony 补丁拦截按钮初始化、角色选择、开始游戏等入口，确保被禁角色无法进入对局。
// It also intercepts button initialization, character selection, run start, and similar entry points with Harmony patches to ensure blocked characters cannot enter a run.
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

// 角色过滤逻辑主体：负责本地化文案注入、遍历角色选择界面对按钮应用/恢复锁定样式，
// Core of the character filtering logic: injects localization strings, walks the character select screen to apply/restore locked visuals on buttons,
// 以及对外提供 IsCharacterAllowed 查询（远端占位与同步逻辑也会复用这里的方法）。
// and exposes the IsCharacterAllowed query (remote placeholder and sync logic also reuse the methods here).
public static class CharacterFilterPatches
{
    // 注入到游戏 main_menu_ui 本地化表中的自定义 key（不丢原语言，中英双语）。
    // Custom keys injected into the game's main_menu_ui localization table (bilingual Chinese/English, preserving the original language).
    public const string KeyUnavailable = "STS2BRIDGE.CHARACTER_UNAVAILABLE";
    public const string KeyUnavailableNoMod = "STS2BRIDGE.CHARACTER_UNAVAILABLE_NOMOD";
    public const string KeyBlockedInfo = "STS2BRIDGE.CHARACTER_BLOCKED_INFO";
    public const string KeyBlockedNoMod = "STS2BRIDGE.CHARACTER_BLOCKED_NOMOD";

    // 串行化本地化表的注入与 locale 切换回调，防止多线程同时 MergeWith。
    // Serializes localization table injection and the locale-change callback to prevent concurrent MergeWith calls from multiple threads.
    // _initialized 用 Interlocked 保证 EnsureInitialized 只执行一次。
    // _initialized uses Interlocked to guarantee EnsureInitialized runs only once.
    private static readonly object _locLock = new();
    private static bool _localeCallbackRegistered;
    private static int _initialized;

    // 记录被桥接逻辑临时锁定的按钮 -> 它原本是否已解锁（bool）。
    // Records bridge-temporarily-locked buttons -> whether they were originally unlocked (bool).
    // 用 ConditionalWeakTable 弱引用按钮节点，按钮释放后条目自动回收，避免内存泄漏。
    // Uses ConditionalWeakTable to weakly reference button nodes so entries are collected automatically after button disposal, avoiding memory leaks.
    private static readonly ConditionalWeakTable<NCharacterSelectButton, object> _bridgeBlocked = new();

    // 反射缓存游戏私有字段/方法：避免每次刷新都查找，取不到时保持 null，
    // Reflection cache for private game fields/methods: avoids lookups on every refresh and stays null when unavailable,
    // 后续用法以 ?. 或 null 判断降级，保证游戏更新后只是失效而不抛异常。
    // later uses fall back via ?. or null checks, so a game update only disables the feature instead of throwing.
    private static readonly FieldInfo? _fIsLocked = AccessTools.Field(typeof(NCharacterSelectButton), "_isLocked");
    private static readonly FieldInfo? _fIcon = AccessTools.Field(typeof(NCharacterSelectButton), "_icon");
    private static readonly FieldInfo? _fLock = AccessTools.Field(typeof(NCharacterSelectButton), "_lock");
    private static readonly MethodInfo? _mRefreshState = AccessTools.Method(typeof(NCharacterSelectButton), "RefreshState");

    // 随机角色按钮及刷新其可见性的私有方法（过滤后可能需要隐藏随机按钮）。
    // The random character button and the private method refreshing its visibility (the random button may need hiding after filtering).
    private static readonly FieldInfo? _fRandomButton = AccessTools.Field(typeof(NCharacterSelectScreen), "_randomCharacterButton");
    private static readonly MethodInfo? _mUpdateRandomVisibility = AccessTools.Method(typeof(NCharacterSelectScreen), "UpdateRandomCharacterVisibility");

    // 供 transpiler 直接替换 ModelDb.AllCharacters getter 的无参枚举源。
    // No-arg enumeration source used by the transpiler to directly replace the ModelDb.AllCharacters getter.
    public static IEnumerable<CharacterModel> AllowedCharactersAsEnumerable()
    {
        return BridgeSession.AllowedCharacters();
    }

    // 按跨端可用性过滤已有角色序列：用于 BaseLib 等已自行生成候选池后，
    // Filters an existing character sequence by cross-peer availability: used after BaseLib etc. have generated their own candidate pool,
    // 再叠加一层「所有玩家都拥有」的过滤，惰性枚举（yield）。
    // to layer on an additional "owned by every player" filter, with lazy enumeration (yield).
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

    // 幂等初始化：订阅可用性变化事件并注入本地化文案。
    // Idempotent initialization: subscribes to the availability-changed event and injects localization strings.
    // Interlocked.Exchange 保证并发多次调用时只执行一次订阅/初始化。
    // Interlocked.Exchange guarantees subscribe/init runs only once even under concurrent calls.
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

    // 向 LocManager 注入自定义本地化 key，并订阅 locale 切换回调以便切换语言后重注入。
    // Injects custom localization keys into LocManager and subscribes to the locale-change callback so keys are re-injected after a language switch.
    // 返回 false 表示当前还拿不到 LocManager/本地化表，调用方应做降级处理。
    // Returns false when LocManager/the localization table is not yet available; callers should handle the fallback.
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
                // 只注册一次 locale 切换回调，避免重复订阅导致多次重注入。
                // Register the locale-change callback only once to avoid duplicate subscriptions causing repeated re-injection.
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

    // locale 切换回调：语言/本地化表重载后，把我们的 key 重新合并进去。
    // Locale-change callback: after the language/localization table reloads, merges our keys back in.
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

    // 把自定义文案合并进 main_menu_ui 表；若四个 key 已存在则直接返回 true。
    // Merges custom text into the main_menu_ui table; returns true immediately if all four keys already exist.
    // 返回值表示合并后四个 key 是否都已就绪（注入失败时用于上层降级）。
    // The return value indicates whether all four keys are ready after merging (used by callers to fall back on injection failure).
    private static bool MergeKeys(LocManager mgr)
    {
        LocTable? table;
        try
        {
            // 本地化表尚未加载完成时 GetTable 可能抛异常或返回 null，视为未就绪。
            // While the localization table is still loading, GetTable may throw or return null; treat that as not ready.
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
        // MergeWith 只添加/覆盖我们的 key；已存在检查在开头，避免重复覆盖游戏或其他 mod 的文本。
        // MergeWith only adds/overwrites our keys; the existence check at the top avoids overwriting game or other mod text repeatedly.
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

    // 角色可用性变化回调：通过场景树延迟调用 ApplyAll。
    // Character availability-changed callback: defers ApplyAll through the scene tree.
    private static void OnAvailabilityChanged()
    {
        try
        {
            // Godot UI/节点操作必须在主线程执行，而事件可能来自网络线程；
            // Godot UI/node operations must run on the main thread, while this event may arrive from a network thread;
            // CallDeferred 把刷新延后到主线程帧，失败（如场景树未启动）时退回当前线程直接执行。
            // CallDeferred postpones the refresh to a main-thread frame, and on failure (e.g. scene tree not started) falls back to executing directly on the current thread.
            Callable.From(ApplyAll).CallDeferred();
        }
        catch (Exception e)
        {
            Log.Warn($"[Sts2CompatBridge] CallDeferred failed, applying directly: {e}");
            ApplyAll();
        }
    }

    // 遍历当前场景树中的所有角色选择按钮与选择界面，统一应用过滤与远端占位同步。
    // Walks all character select buttons and select screens in the current scene tree to uniformly apply filtering and remote placeholder sync.
    public static void ApplyAll()
    {
        try
        {
            EnsureInitialized();
            // 取主场景树；中途场景切换/退出时可能拿不到 Root，直接返回即可。
            // Grab the main scene tree; during a scene switch/exit Root may be unavailable, in which case just return.
            SceneTree? tree = Engine.GetMainLoop() as SceneTree;
            if (tree?.Root == null)
            {
                return;
            }
            // 递归查找（含内部子节点）场景树下的所有节点，按类型分发处理。
            // Recursively find all nodes (including internal children) under the scene tree and dispatch by type.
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

    // 刷新单个角色选择界面：先让游戏自身重新计算随机按钮可见性，再由我们强制约束。
    // Refreshes a single character select screen: first lets the game recompute random-button visibility, then enforces our constraint.
    private static void RefreshScreen(NCharacterSelectScreen screen)
    {
        try
        {
            // 反射调用游戏私有方法，让随机按钮可见性基于当前（被过滤后的）角色列表重算。
            // Invokes the game's private method via reflection so random-button visibility is recomputed from the current (filtered) character list.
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

    // 当本端可用的角色数少于游戏全部角色时，强制隐藏随机角色按钮，
    // When the number of locally allowed characters is less than all game characters, force-hide the random character button;
    // 否则随机可能选中对方未安装的角色导致联机失败。
    // otherwise random could pick a character the other player lacks, causing multiplayer failure.
    public static void EnforceRandomVisibility(NCharacterSelectScreen screen)
    {
        try
        {
            if (screen == null || !GodotObject.IsInstanceValid(screen))
            {
                return;
            }
            List<CharacterModel> allowed = BridgeSession.AllowedCharacters();
            // 全部角色都可用（没有跨端差异）时无需干预随机按钮。
            // When all characters are allowed (no cross-peer difference), there is no need to touch the random button.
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

    // 随机角色/轮换角色不是具体某个可选角色，不参与桥接锁定。
    // Random/rotating characters are not a specific selectable character and do not participate in bridge locking.
    private static bool IsBridgeBlockedTarget(CharacterModel? character)
    {
        return character != null && character is not RandomCharacter && character is not RotatingCharacter;
    }

    // 对单个角色按钮应用跨端可用性状态：
    // Applys cross-peer availability state to a single character button:
    // 不可用则锁定并记录原始解锁状态；重新可用则恢复原始样式。
    // if unavailable, lock it and record the original unlock state; if available again, restore the original visuals.
    // _bridgeBlocked 用于区分「游戏自身锁定」与「我们临时锁定」，避免错误解锁。
    // _bridgeBlocked distinguishes "locked by the game itself" from "temporarily locked by us" to avoid unlocking by mistake.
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
            // wasBlocked 表示该按钮之前已被我们标记为桥接锁定。
            // wasBlocked indicates this button was previously marked as bridge-locked by us.
            bool wasBlocked = _bridgeBlocked.TryGetValue(button, out object? originalState);
            if (!allowed)
            {
                if (!wasBlocked)
                {
                    Log.Info($"[Sts2CompatBridge] Disabled character {BridgeSession.ModelKey(character.Id)}: not present on every peer");
                    bool originallyUnlocked = true;
                    try
                    {
                    // 记录原始解锁状态：恢复时若原本就是锁定的，不应被我们解锁。
                    // Records the original unlock state: if it was locked originally, we must not unlock it when restoring.
                    // 读取失败时按 true 处理（保守地恢复为可解锁状态）。
                    // Treats read failure as true (conservatively restoring it to the unlockable state).
                        originallyUnlocked = SaveManager.Instance.GenerateUnlockStateFromProgress().Characters.Contains(character);
                    }
                    catch (Exception)
                    {
                    }
                    _bridgeBlocked.Remove(button);
                    _bridgeBlocked.Add(button, originallyUnlocked);
                }
                // 应用锁定外观（同时会刷新按钮内部状态）。
                // Applies locked visuals (which also refreshes the button's internal state).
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

    // 标记按钮被桥接锁定，并记录它原本的解锁状态（远端占位按钮也会走这里）。
    // Marks a button as bridge-locked and records its original unlock state (remote placeholder buttons also go through here).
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

    // 把按钮外观改为锁定：设置 _isLocked、锁图标、锁覆盖图并刷新状态。
    // Changes the button visuals to locked: sets _isLocked, the lock icon, the lock overlay, and refreshes state.
    // 远端占位角色额外绘制 "?" 符号。
    // Remote placeholder characters additionally draw a "?" symbol.
    public static void ApplyLockedVisuals(NCharacterSelectButton button, CharacterModel character)
    {
        try
        {
            // 反射写入游戏私有锁定标记，使按钮的点击/选中逻辑认为它处于锁定状态。
            // Writes the game's private locked flag via reflection so the button's click/select logic treats it as locked.
            _fIsLocked?.SetValue(button, true);
            if (_fIcon?.GetValue(button) is TextureRect icon)
            {
                icon.Texture = character.CharacterSelectLockedIcon;
            }
            if (_fLock?.GetValue(button) is TextureRect lockRect)
            {
                lockRect.Visible = true;
            }
            // 远端占位角色使用特殊 "?" 视觉，覆盖默认锁定图标。
            // Remote placeholder characters use a special "?" visual that overrides the default locked icon.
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

    // 恢复按钮外观到被桥接锁定前的状态（依据 originallyUnlocked）。
    // Restores the button visuals to the state before bridge locking (based on originallyUnlocked).
    private static void RestoreVisuals(NCharacterSelectButton button, CharacterModel character, bool originallyUnlocked)
    {
        try
        {
            // 反射写入 _isLocked：若原本未解锁则保持锁定。
            // Writes _isLocked via reflection: keeps it locked if it was not unlocked originally.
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
            // 原本已解锁的按钮恢复后需要重新启用交互；原本锁定的保持禁用。
            // Originally unlocked buttons need interaction re-enabled after restore; originally locked ones stay disabled.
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

    // 反射调用按钮的 RefreshState 刷新交互/高亮状态。
    // Calls the button's RefreshState via reflection to refresh interaction/highlight state.
    private static void RefreshState(NCharacterSelectButton button)
    {
        try
        {
            _mRefreshState?.Invoke(button, null);
        }
        catch (Exception)
        {
            // 中文：构造角色选择按钮时 lobby 尚未就绪，RefreshState 内会解引用空 lobby；
            // 此时视觉字段已经写好，忽略异常即可，等到 lobby 就绪后的后续刷新会再校正。
            // RefreshPlayerIcons touches _delegate.Lobby which is null while the screen is still
            // being constructed (InitCharacterButtons runs before the lobby exists). The visual
            // lock fields are already applied before this call, so silently ignore it.
        }
    }

    // 格式化 mod 展示名：有独立名称且与 id 不同则显示「名称（id）」，否则只显示 id。
    // Formats the mod display name: shows "name (id)" when a distinct name differs from the id, otherwise only the id.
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

    // 列出已安装指定 mod 的玩家名，多个用顿号连接；无人时显示「（无）」。
    // Lists player names that have the given mod installed, joined by a Chinese enumeration comma; shows "(none)" when nobody has it.
    public static string PlayersText(string? modId)
    {
        List<string> players = BridgeSession.PlayersWithMod(modId);
        return players.Count > 0 ? string.Join("、", players) : "（无）";
    }

    // 生成被禁角色的本地化说明 LocString：知道 modId 时用带 mod/玩家信息的模板，
    // Builds the localized description LocString for a blocked character: uses the template with mod/player info when modId is known,
    // 不知道归属 mod 时用通用模板。
    // and the generic template when the owning mod is unknown.
    public static LocString BuildBlockedLocString(CharacterUiInfo info)
    {
        EnsureLoc();
        string desc = info.Description ?? "";
        // 无 ModId：该角色可能来自基础游戏/未知来源，仅展示通用原因。
        // No ModId: the character may come from the base game/an unknown source, so only the generic reason is shown.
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

    // 获取被禁角色说明的最终文本；LocString 格式化失败时兜底拼接纯文本。
    // Gets the final text of the blocked character description; falls back to concatenating plain text if LocString formatting fails.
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

    // 对外查询：该角色是否因跨端不可用而被桥接过滤（随机/轮换角色永不视为被禁）。
    // Public query: whether the character is filtered by the bridge due to cross-peer unavailability (random/rotating characters are never considered blocked).
    public static bool IsBlockedByBridge(CharacterModel? character)
    {
        if (!IsBridgeBlockedTarget(character))
        {
            return false;
        }
        return !BridgeSession.IsCharacterAllowed(character!.Id);
    }
}

// Harmony 补丁：NCharacterSelectButton.Init（角色选择按钮初始化）。
// Harmony patch: NCharacterSelectButton.Init (character select button initialization).
// Postfix 在游戏创建按钮并绑定角色后，若该角色被跨端过滤则标记并立即套用锁定外观。
// The postfix marks the character and immediately applies locked visuals if cross-peer filtering blocks it, after the game creates the button and binds the character.
[HarmonyPatch(typeof(NCharacterSelectButton), nameof(NCharacterSelectButton.Init))]
internal static class CharacterSelectButtonInitPatch
{
    // Postfix：接收 Init 的参数 character 与按钮实例，阻断逻辑看到的是已初始化的按钮。
    // Postfix: receives Init's character argument and the button instance; blocking logic sees the initialized button.
    [HarmonyPostfix]
    private static void Postfix(NCharacterSelectButton __instance, CharacterModel character)
    {
        try
        {
            // 首次初始化桥接（订阅事件/注入本地化），保证过滤配置生效。
            // Initializes the bridge on first use (subscribes to events/injects localization) so filtering configuration takes effect.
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

// Harmony 补丁：CharacterModel.GetUnlockText（角色解锁条件/锁定提示文本）。
// Harmony patch: CharacterModel.GetUnlockText (character unlock condition/locked hint text).
// Prefix 拦截并替换被过滤角色及远端占位角色的提示文案，说明缺少哪个 mod。
// The prefix intercepts and replaces the hint text for filtered characters and remote placeholder characters, explaining which mod is missing.
[HarmonyPatch(typeof(CharacterModel), nameof(CharacterModel.GetUnlockText))]
internal static class CharacterModelGetUnlockTextPatch
{
    [HarmonyPrefix]
    // Prefix：返回 false 表示跳过原方法，直接用 __result 作为结果。
    // Prefix: returning false skips the original method and uses __result directly as the result.
    private static bool Prefix(CharacterModel __instance, ref LocString __result)
    {
        try
        {
            if (__instance is RandomCharacter || __instance is RotatingCharacter)
            {
                return true;
            }
            CharacterFilterPatches.EnsureInitialized();
            // 远端占位角色（本端未安装）一律展示被禁说明；普通角色仅在不可用时拦截。
            // Remote placeholder characters (not installed locally) always show the blocked explanation; normal characters are intercepted only when unavailable.
            bool placeholder = __instance is RemotePlaceholderCharacter;
            if (!placeholder && BridgeSession.IsCharacterAllowed(__instance.Id))
            {
                return true;
            }
            // 本地化表还没就绪时退回游戏自带的「未解锁」标题，避免出现空文本/异常。
            // When the localization table is not ready, fall back to the game's built-in "locked" title to avoid empty text/exceptions.
            if (!CharacterFilterPatches.EnsureLoc())
            {
                __result = new LocString("main_menu_ui", "CHARACTER_SELECT.locked.title");
                return false;
            }
            // 优先用角色 UI 信息生成详细说明（含 mod 名与已安装玩家）。
            // Prefers generating the detailed explanation from character UI info (including mod name and players who installed it).
            CharacterUiInfo? info = BridgeSession.GetCharacterInfo(BridgeSession.ModelKey(__instance.Id));
            if (info != null)
            {
                __result = CharacterFilterPatches.BuildBlockedLocString(info);
                return false;
            }
            // 拿不到角色 UI 信息时，退化为只有 modId 的简版提示。
            // When character UI info is unavailable, degrades to a brief hint containing only the modId.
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
            // 任何异常都放行原方法，避免因提示文本问题影响游戏正常流程。
        // Any exception lets the original method run, avoiding hint-text issues affecting normal game flow.
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] CharacterModel.GetUnlockText prefix failed: {e}");
            return true;
        }
    }
}

// Harmony 补丁：NCharacterSelectScreen.InitCharacterButtons（构建角色选择按钮列表）。
// Harmony patch: NCharacterSelectScreen.InitCharacterButtons (builds the character select button list).
// Postfix 在游戏创建完所有按钮后立刻应用跨端过滤与远端占位同步。
// The postfix immediately applies cross-peer filtering and remote placeholder sync after the game creates all buttons.
[HarmonyPatch(typeof(NCharacterSelectScreen), "InitCharacterButtons")]
internal static class CharacterSelectScreenInitButtonsPatch
{
    // Postfix：按钮已由游戏初始化，ApplyAll 会逐个覆盖其锁定状态。
    // Postfix: buttons are already initialized by the game, and ApplyAll overrides each one's locked state.
    [HarmonyPostfix]
    private static void Postfix(NCharacterSelectScreen __instance)
    {
        CharacterFilterPatches.EnsureInitialized();
        CharacterFilterPatches.ApplyAll();
    }
}

// Harmony 补丁：NCharacterSelectScreen.OnSubmenuOpened（子菜单打开/界面显示）。
// Harmony patch: NCharacterSelectScreen.OnSubmenuOpened (submenu opened/screen shown).
// Postfix 在界面重新显示时刷新过滤状态，覆盖 lobby 信息变化后的场景。
// The postfix refreshes filtering state when the screen is shown again, covering cases after lobby information changes.
[HarmonyPatch(typeof(NCharacterSelectScreen), nameof(NCharacterSelectScreen.OnSubmenuOpened))]
internal static class CharacterSelectScreenSubmenuOpenedPatch
{
    [HarmonyPostfix]
    private static void Postfix(NCharacterSelectScreen __instance)
    {
        CharacterFilterPatches.ApplyAll();
    }
}

// Harmony 补丁：NCharacterSelectScreen.UpdateRandomCharacterVisibility。
// Harmony patch: NCharacterSelectScreen.UpdateRandomCharacterVisibility.
// Postfix 在游戏计算随机按钮可见性之后，再强制隐藏不满足跨端条件的随机按钮。
// After the game computes random-button visibility, the postfix force-hides the random button when cross-peer conditions are not met.
[HarmonyPatch(typeof(NCharacterSelectScreen), "UpdateRandomCharacterVisibility")]
internal static class CharacterSelectScreenRandomVisibilityPatch
{
    [HarmonyPostfix]
    private static void Postfix(NCharacterSelectScreen __instance)
    {
        CharacterFilterPatches.EnforceRandomVisibility(__instance);
    }
}

// Harmony 补丁：StartRunLobby.BeginRunLocally（开始游戏时的随机角色/角色处理）。
// Harmony patch: StartRunLobby.BeginRunLocally (random character/character handling when starting a run).
// Transpiler 将游戏或 BaseLib 的角色池来源替换为跨端可用的角色集合，
// The transpiler replaces the game's or BaseLib's character pool source with the cross-peer available character set,
// 防止随机选到其他玩家没有的角色。
// preventing a random pick of a character other players do not have.
[HarmonyPatch(typeof(StartRunLobby), "BeginRunLocally")]
internal static class StartRunLobbyBeginRunLocallyPatch
{
    // 中文：直接替换：把无参的 ModelDb.AllCharacters getter 调用换成我们的无参枚举源。
    // Direct swap: replaces the no-arg ModelDb.AllCharacters getter call with our no-arg enumeration source.
    private static readonly MethodInfo? FromMethod = AccessTools.PropertyGetter(typeof(ModelDb), nameof(ModelDb.AllCharacters));
    // Direct swap: replaces the no-arg ModelDb.AllCharacters getter call with our no-arg source.
    // 中文：包装：对栈上已有的 IEnumerable<CharacterModel>（BaseLib 的候选池）再过滤一次。
    // Wrap: filters an existing IEnumerable<CharacterModel> already on the stack (BaseLib's candidate pool) one more time.
    private static readonly MethodInfo? DirectToMethod = AccessTools.Method(typeof(CharacterFilterPatches), nameof(CharacterFilterPatches.AllowedCharactersAsEnumerable));
    // Wrap: filters an existing IEnumerable<CharacterModel> already on the stack (BaseLib's GetRandomEligibleCharacters).
    private static readonly MethodInfo? ToMethod = AccessTools.Method(typeof(CharacterFilterPatches), nameof(CharacterFilterPatches.FilterAllowedCharacters));

    // Transpiler：扫描 IL 中与角色池相关的方法调用并改写；任何异常都返回原始指令以保证游戏可启动。
    // Transpiler: scans IL for character-pool-related method calls and rewrites them; on any exception returns the original instructions so the game can still start.
    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        try
        {
            // 复制成 List 便于在遍历时插入新指令。
            // Copies to a List to allow inserting new instructions during traversal.
            List<CodeInstruction> list = instructions.ToList();
            MethodInfo? from = FromMethod;
            MethodInfo? to = ToMethod;
            MethodInfo? directTo = DirectToMethod;
            // 反射目标缺失（游戏版本变更）时放弃改写，只记录错误。
            // Abandons rewriting when a reflection target is missing (game version change), logging only the error.
            if (from == null || to == null || directTo == null)
            {
                Log.Error("[Sts2CompatBridge] BeginRunLocally transpiler: method lookup failed; skipping");
                return list;
            }
            int replacedDirect = 0;
            int wrapped = 0;
            // 按顺序扫描所有 Call/Callvirt 指令，匹配角色池来源。
            // Scans all Call/Callvirt instructions in order to match character pool sources.
            for (int i = 0; i < list.Count; i++)
            {
                CodeInstruction ins = list[i];
                if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt) && ins.operand is MethodInfo mi)
                {
                        // 用名称+声明类型兜底匹配：跨程序集/不同加载上下文时 MethodInfo 引用可能不相等。
                        // Fallback match by name + declaring type: MethodInfo references may differ across assemblies/load contexts.
                    if (mi == from || (mi.Name == from.Name && mi.DeclaringType?.FullName == from.DeclaringType?.FullName))
                    {
                        // No previous transpiler touched the getter: swap the no-arg getter with our no-arg source.
                        ins.operand = directTo;
                        replacedDirect++;
                    }
                        // BaseLib 已经把 ModelDb.AllCharacters 换成了 GetRandomEligibleCharacters()，
                        // BaseLib has already replaced ModelDb.AllCharacters with GetRandomEligibleCharacters(),
                        // 这里保留它的调用结果，再在后面插入一次我们的过滤调用。
                        // so keep its call result and insert our filter call after it.
                    else if (mi.Name == "GetRandomEligibleCharacters" && mi.DeclaringType?.FullName?.StartsWith("BaseLib.") == true)
                    {
                        // BaseLib already swapped ModelDb.AllCharacters -> GetRandomEligibleCharacters().
                        // Keep its call, then funnel the result through our cross-peer filter.
                        // 在调用之后插入 Call to：栈顶的枚举结果作为参数传给 FilterAllowedCharacters。
                        // Inserts Call to after the call: the enumeration result on the stack top is passed as the argument to FilterAllowedCharacters.
                        list.Insert(i + 1, new CodeInstruction(OpCodes.Call, to));
                        wrapped++;
                        i++;
                    }
                }
            }
            Log.Info($"[Sts2CompatBridge] BeginRunLocally transpiler: swapped {replacedDirect}, wrapped BaseLib pool {wrapped}");
            return list;
        }
            // 改写失败时返回原始指令序列，宁可不过滤也不能破坏 BeginRunLocally。
        // On rewrite failure returns the original instruction sequence; better to skip filtering than break BeginRunLocally.
        catch (Exception e)
        {
            Log.Error($"[Sts2CompatBridge] BeginRunLocally transpiler failed: {e}");
            return instructions;
        }
    }
}

// Harmony 补丁：StartRunLobby.SetLocalCharacter（本地玩家选择/确认角色）。
// Harmony patch: StartRunLobby.SetLocalCharacter (local player selects/confirms a character).
// Prefix 在真正写入前拦截被跨端过滤的角色，直接返回 false 拒绝设置。
// The prefix intercepts cross-peer-filtered characters before they are actually written and returns false to reject the selection.
[HarmonyPatch(typeof(StartRunLobby), nameof(StartRunLobby.SetLocalCharacter))]
internal static class StartRunLobbySetLocalCharacterPatch
{
    [HarmonyPrefix]
    private static bool Prefix(CharacterModel character)
    {
        try
        {
            // 被桥接禁用的角色不允许设为本地角色（防止 UI 之外的其他路径绕过过滤）。
            // Characters disabled by the bridge cannot be set as the local character (prevents non-UI paths from bypassing filtering).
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

// Harmony 补丁：StartRunLobby.ChangeCharacter（更改某玩家角色，可能由网络消息触发）。
// Harmony patch: StartRunLobby.ChangeCharacter (changes a player's character, possibly triggered by a network message).
// Prefix 拒绝把任何玩家改成跨端不可用的角色，返回 false 阻止原方法执行。
// The prefix rejects changing any player to a cross-peer-unavailable character, returning false to stop the original method.
[HarmonyPatch(typeof(StartRunLobby), "ChangeCharacter")]
internal static class StartRunLobbyChangeCharacterPatch
{
    [HarmonyPrefix]
    private static bool Prefix(ulong playerId, CharacterModel character)
    {
        try
        {
            // 远端/本地变更请求同样校验角色可用性，避免其他玩家同步来一个本地不存在的角色。
            // Remote/local change requests also validate character availability, preventing another player from syncing a character absent locally.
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
