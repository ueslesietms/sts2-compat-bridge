// 本文件是联机兼容桥的全局会话状态中心（BridgeSession）。
// 职责：
// 1. 采集本机已加载的角色/模组/扩展存档条目，组装成 BridgeManifestMessage 广播给其他 peer；
// 2. 接收并缓存每个 peer 上报的清单（PeerContent），从而判断“双方共有”的角色、模组与扩展存档；
// 3. 向游戏内 UI 和 Harmony 补丁提供过滤查询接口（角色是否可选、模组/模型是否允许等）。
// 联机流程中的角色：每个 peer 握手后交换清单 -> 这里维护交集 -> UI 只展示所有 peer 都拥有的内容，
// 避免选择对方未安装的角色/模组导致同步或存档异常；断线或重置时重新计算交集。
// This file is the global session-state hub of the compat bridge (BridgeSession).
// Responsibilities:
// 1. Collect locally loaded characters/mods/extended-save entries and assemble them into a BridgeManifestMessage broadcast to other peers;
// 2. Receive and cache each peer's reported manifest (PeerContent), to determine characters, mods and extended saves "shared by both sides";
// 3. Provide filter query APIs to in-game UI and Harmony patches (whether a character is selectable, whether a mod/model is allowed, etc.).
// Role in the online flow: each peer exchanges manifests after handshake -> intersections are maintained here -> UI only shows content owned by all peers,
// avoiding choosing characters/mods the other side has not installed, which would cause sync or save errors; recompute intersections on disconnect or reset.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Platform;

namespace Sts2CompatBridge;

/// <summary>
/// Shared session state for the compat bridge: which peers reported which content.
/// Thread-safe enough for the game's usage (main + network threads).
/// </summary>
// 单个角色在角色选择界面上展示所需的 UI 元数据（本地构建，或由其他 peer 的清单传入）。
// 用于在对方拥有而本地没有的角色上构造占位按钮，或显示角色标题/描述/所属模组。
// UI metadata needed to display a single character on the character-select screen (built locally, or received via another peer's manifest).
// Used to build placeholder buttons for characters the peer has but the local side does not, or to show character title/description/owning mod.
public sealed class CharacterUiInfo
{
    public string Key = "";
    public string Title = "";
    public string Description = "";
    public string ModId = "";
    public string ModName = "";
}

// 联机兼容桥的会话状态静态类：集中存放所有 peer 上报的内容清单，
// 并提供“本地内容查询”“跨 peer 交集判断”“扩展存档交集重算”等能力。
// 游戏主线程与网络线程都可能访问，共享容器统一用 _lock / 专用锁保护。
// Static session-state class of the online compat bridge: centrally stores all content manifests reported by peers,
// and provides capabilities such as "local content query", "cross-peer intersection check", and "extended-save intersection recomputation".
// Both game main thread and network threads may access it; shared containers are uniformly protected by _lock / dedicated locks.
public static class BridgeSession
{
    // 本兼容桥自身的模组 id（用于区分桥本身和第三方模组，桥自身永远允许）。
    // This compat bridge's own mod id (used to distinguish the bridge itself from third-party mods; the bridge itself is always allowed).
    public const string ModId = "Sts2CompatBridge";
    // 兼容桥使用的固定哈希标记值，用于协议/存档兼容判断（区别于动态计算的哈希）。
    // Fixed hash marker value used by the compat bridge for protocol/save compatibility checks (distinct from dynamically computed hashes).
    public const int FixedHash = 0x53743242;

    // 某个远端 peer 上报的原始内容快照；peer 重连或重发清单时整体替换。
    // Raw content snapshot reported by a remote peer; replaced wholesale when the peer reconnects or resends its manifest.
    private sealed class PeerContent
    {
        public string PlayerName = "";
        public HashSet<string> CharacterIds = new();
        public Dictionary<string, CharacterUiInfo> Characters = new();
        public HashSet<string> ModIds = new();
        public HashSet<string> ExtSaveEntries = new();
    }

    /// <summary>Set by ExtendedSaveReconciler: returns this side's BaseLib extended-save entry ids.</summary>
    public static Func<List<string>>? ExtSaveEntriesProvider;

    /// <summary>Set by ExtendedSaveReconciler: applies the cross-peer intersection of allowed entries.</summary>
    public static Action<HashSet<string>>? ExtSaveEntriesApplier;

    // 保护 _peers（以及对 peer 清单的读取/替换）的互斥锁，避免网络线程写入时主线程遍历崩溃。
    // Mutex protecting _peers (and reads/replacements of peer manifests), preventing main-thread traversal crashes while network threads write.
    private static readonly object _lock = new();
    // peerId -> 该 peer 最近一次上报的内容；peer 断开时移除。
    // peerId -> content most recently reported by that peer; removed when the peer disconnects.
    private static readonly Dictionary<ulong, PeerContent> _peers = new();

    /// <summary>Raised when the set of allowed characters may have changed (UI should refresh).</summary>
    // 注意：事件在锁外触发，避免订阅者回调里再访问 BridgeSession 造成死锁。
    // Note: events are raised outside the lock, avoiding deadlock if a subscriber callback accesses BridgeSession again.
    public static event Action? AvailabilityChanged;

    // 把 ModelId 拼成跨 peer 通用的字符串键（"category.entry"），用于清单序列化与交集比较。
    // Compose a ModelId into a cross-peer string key ("category.entry"), used for manifest serialization and intersection comparison.
    public static string ModelKey(ModelId id) => id.Category + "." + id.Entry;

    // ---------------- local character metadata ----------------

    // 本地角色列表缓存；ModelDb 的角色集合在运行期间可能被补丁过滤，因此单独缓存一份“未过滤”结果。
    // Local character list cache; the ModelDb character set may be filtered by patches at runtime, so keep a separate "unfiltered" result.
    private static List<CharacterModel>? _localCharactersCache;
    private static readonly object _localCharsLock = new();

    /// <summary>
    /// All locally installed playable characters, ignoring cross-peer filtering.
    /// Prefer this over ModelDb.AllCharacters when building the manifest or looking up local UI data,
    /// because ModelDb.AllCharacters is filtered once peers are known.
    /// </summary>
    public static List<CharacterModel> LocalCharactersUnfiltered(bool refresh = false)
    {
        lock (_localCharsLock)
        {
            if (_localCharactersCache != null && !refresh)
            {
                return _localCharactersCache;
            }
            List<CharacterModel> list = new();
            // 主路径：扫描所有已注册的 Model 子类，只保留可玩的具体角色类并排除随机类角色。
            // 这样绕开了 ModelDb.AllCharacters 被联机过滤后的结果；逐个 try/catch 防止某个坏模组拖垮整个列表。
            // Main path: scan all registered Model subclasses, keeping only concrete playable character classes and excluding random-type characters.
            // This bypasses the online-filtered ModelDb.AllCharacters; per-item try/catch prevents one bad mod from breaking the whole list.
            try
            {
                HashSet<ModelId> seen = new();
                foreach (Type t in ModelDb.AllAbstractModelSubtypes)
                {
                    try
                    {
                        if (t.IsAbstract || !typeof(CharacterModel).IsAssignableFrom(t))
                        {
                            continue;
                        }
                        ModelId id = ModelDb.GetId(t);
                        CharacterModel? c = ModelDb.GetByIdOrNull<CharacterModel>(id);
                        if (c == null || c is RandomCharacter || c is RotatingCharacter || !c.IsPlayable)
                        {
                            continue;
                        }
                        if (seen.Add(c.Id))
                        {
                            list.Add(c);
                        }
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
            // 兜底：如果反射扫描没拿到任何角色（例如游戏版本改变了注册表结构），退回 ModelDb.AllCharacters。
            // Fallback: if reflection scanning yielded no characters (e.g. a game version changed the registry structure), fall back to ModelDb.AllCharacters.
            if (list.Count == 0)
            {
                try
                {
                    foreach (CharacterModel c in ModelDb.AllCharacters)
                    {
                        if (c is not RandomCharacter && c is not RotatingCharacter)
                        {
                            list.Add(c);
                        }
                    }
                }
                catch
                {
                }
            }
            list.Sort((a, b) => string.CompareOrdinal(ModelKey(a.Id), ModelKey(b.Id)));
            _localCharactersCache = list;
            return list;
        }
    }

    // 本机所有可玩角色的 "category.entry" 键集合（未做跨 peer 过滤），供交集判断使用。
    // Set of "category.entry" keys for all locally playable characters (no cross-peer filtering), used for intersection checks.
    public static HashSet<string> LocalCharacterKeys()
    {
        return LocalCharactersUnfiltered().Select(c => ModelKey(c.Id)).ToHashSet();
    }

    // 获取本机玩家显示名：优先取平台昵称，失败则回退到系统用户名，最后兜底 "Local"。
    // 全部包在 try/catch 中，因为离线或平台初始化异常时不应影响联机清单构建。
    // Get local player display name: prefer platform nickname, fall back to OS username on failure, and finally "Local".
    // Everything is wrapped in try/catch, since offline or platform initialization errors must not affect online manifest construction.
    public static string LocalPlayerName()
    {
        try
        {
            PlatformType platform = PlatformUtil.PrimaryPlatform;
            if (platform != PlatformType.None)
            {
                string name = PlatformUtil.GetPlayerName(platform, PlatformUtil.GetLocalPlayerId(platform));
                if (!string.IsNullOrWhiteSpace(name))
                {
                    return name;
                }
            }
        }
        catch
        {
        }
        try
        {
            string? user = Environment.UserName;
            if (!string.IsNullOrWhiteSpace(user))
            {
                return user!;
            }
        }
        catch
        {
        }
        return "Local";
    }

    // 本机实际加载成功的模组 manifest id 列表（去重，过滤空 id）。
    // List of manifest ids of mods actually loaded locally (deduplicated, empty ids filtered out).
    public static List<string> LocalModIds()
    {
        return ModManager.Mods
            .Where(m => m.state == ModLoadState.Loaded)
            .Select(m => m.manifest?.id)
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .Distinct()
            .ToList();
    }

    // 根据模组 id 查本地已加载模组的显示名；查不到时直接返回 id 本身作为兜底。
    // Look up the display name of a locally loaded mod by mod id; fall back to returning the id itself when not found.
    public static string GetModDisplayName(string? modId)
    {
        if (string.IsNullOrEmpty(modId))
        {
            return "";
        }
        try
        {
            foreach (var m in ModManager.Mods)
            {
                if (m.state == ModLoadState.Loaded && m.manifest?.id == modId)
                {
                    string? name = m.manifest?.name;
                    return string.IsNullOrWhiteSpace(name) ? modId! : name!;
                }
            }
        }
        catch
        {
        }
        return modId!;
    }

    // 通过游戏本地化表读取文本，缺失或异常时回退到 fallback，防止未翻译词条导致 UI 异常。
    // Read text via the game localization table, falling back to fallback when missing or on error, preventing untranslated entries from breaking UI.
    private static string FormatLoc(string table, string key, string fallback)
    {
        try
        {
            string text = new LocString(table, key).GetFormattedText();
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }
        catch
        {
        }
        return fallback;
    }

    // 为本地角色组装 UI 元数据，包括本地化的标题/描述以及所属模组信息。
    // Assemble UI metadata for a local character, including localized title/description and owning mod info.
    public static CharacterUiInfo BuildLocalCharacterInfo(CharacterModel c)
    {
        string key = ModelKey(c.Id);
        string title = FormatLoc("characters", c.CharacterSelectTitle, c.Id.Entry);
        string desc = "";
        try
        {
            desc = new LocString("characters", c.CharacterSelectDesc).GetFormattedText();
        }
        catch
        {
            desc = "";
        }
        string modId = "";
        try
        {
            modId = GetOwningModId(c.Id) ?? "";
        }
        catch
        {
            modId = "";
        }
        return new CharacterUiInfo
        {
            Key = key,
            Title = title,
            Description = desc,
            ModId = modId,
            ModName = string.IsNullOrEmpty(modId) ? "" : GetModDisplayName(modId)
        };
    }

    // 按角色键取 UI 信息：先查本地角色，再查各 peer 上报的清单（用于渲染远端角色的占位项）。
    // Get UI info by character key: first check local characters, then each peer's reported manifest (for rendering placeholder items for remote characters).
    public static CharacterUiInfo? GetCharacterInfo(string key)
    {
        foreach (CharacterModel c in LocalCharactersUnfiltered())
        {
            if (ModelKey(c.Id) == key)
            {
                return BuildLocalCharacterInfo(c);
            }
        }
        lock (_lock)
        {
            foreach (PeerContent p in _peers.Values)
            {
                if (p.Characters.TryGetValue(key, out CharacterUiInfo? info))
                {
                    return info;
                }
            }
        }
        return null;
    }

    /// <summary>Characters some peer reported that are not installed locally (for placeholder buttons).</summary>
    public static List<CharacterUiInfo> GetRemoteOnlyCharacters()
    {
        HashSet<string> local = LocalCharacterKeys();
        Dictionary<string, CharacterUiInfo> map = new();
        lock (_lock)
        {
            foreach (PeerContent p in _peers.Values)
            {
                foreach (var kv in p.Characters)
                {
                    if (local.Contains(kv.Key))
                    {
                        continue;
                    }
                    if (!map.TryGetValue(kv.Key, out CharacterUiInfo? existing) || string.IsNullOrEmpty(existing.Title))
                    {
                        map[kv.Key] = kv.Value;
                    }
                }
            }
        }
        return map.Values.OrderBy(x => x.Key, StringComparer.Ordinal).ToList();
    }

    /// <summary>Display names of players (local + peers) that have the given mod installed.</summary>
    // 返回装有指定模组的玩家名列表（本地玩家 + 各 peer），markLocal 控制是否标注“（你）”。
    // Return player names that have the specified mod installed (local player + peers); markLocal controls whether to append "(you)".
    public static List<string> PlayersWithMod(string? modId, bool markLocal = true)
    {
        List<string> names = new();
        if (string.IsNullOrEmpty(modId))
        {
            return names;
        }
        bool localHas = false;
        try
        {
            localHas = LocalModIds().Contains(modId!);
        }
        catch
        {
        }
        if (localHas)
        {
            names.Add(markLocal ? LocalPlayerName() + "（你）" : LocalPlayerName());
        }
        lock (_lock)
        {
            foreach (var kv in _peers)
            {
                if (!kv.Value.ModIds.Contains(modId!))
                {
                    continue;
                }
                string name = string.IsNullOrWhiteSpace(kv.Value.PlayerName) ? kv.Key.ToString() : kv.Value.PlayerName;
                if (!names.Contains(name))
                {
                    names.Add(name);
                }
            }
        }
        return names;
    }

    // 构建本机对外发送的清单消息：强制刷新本地角色缓存，确保包含最新加载的角色。
    // 把并行数组按 characterIds 的下标一一对应展开，供序列化后发给其他 peer。
    // Build the manifest message sent to other peers: force-refresh the local character cache to ensure recently loaded characters are included.
    // Expand the parallel arrays positionally by characterIds index, for serialization and sending to other peers.
    public static BridgeManifestMessage BuildLocalManifest()
    {
        List<string> ext;
        try
        {
            ext = ExtSaveEntriesProvider?.Invoke() ?? new List<string>();
        }
        catch
        {
            ext = new List<string>();
        }

        List<CharacterModel> localChars = LocalCharactersUnfiltered(refresh: true);
        List<string> ids = new();
        List<string> titles = new();
        List<string> descs = new();
        List<string> modIds = new();
        List<string> modNames = new();
        foreach (CharacterModel c in localChars)
        {
            CharacterUiInfo info = BuildLocalCharacterInfo(c);
            ids.Add(info.Key);
            titles.Add(info.Title);
            descs.Add(info.Description);
            modIds.Add(info.ModId);
            modNames.Add(info.ModName);
        }

        return new BridgeManifestMessage
        {
            protocolVersion = BridgeManifestMessage.CurrentProtocolVersion,
            playerName = LocalPlayerName(),
            characterIds = ids,
            characterTitles = titles,
            characterDescriptions = descs,
            characterModIds = modIds,
            characterModNames = modNames,
            modIds = LocalModIds(),
            extSaveEntries = ext
        };
    }

    // 收到某个 peer 的清单后解析并替换其内容快照；重连/重复清单会覆盖旧值。
    // 各并行数组长度可能不一致（旧协议或异常消息），这里逐下标做越界保护，
    // 标题缺失时从 "category.entry" 中取 entry 作为显示名。
    // 更新完成后通知 UI 刷新并重算扩展存档交集（必须在锁外回调，避免死锁）。
    // After receiving a peer's manifest, parse it and replace its content snapshot; reconnections/duplicate manifests overwrite old values.
    // Parallel arrays may have inconsistent lengths (old protocol or malformed messages); bounds-check each index here,
    // and when a title is missing, take the entry from "category.entry" as the display name.
    // After the update, notify UI to refresh and recompute the extended-save intersection (callbacks must run outside the lock to avoid deadlock).
    public static void OnPeerManifest(ulong peerId, string? playerName, List<string>? characterIds,
        List<string>? characterTitles, List<string>? characterDescriptions,
        List<string>? characterModIds, List<string>? characterModNames,
        List<string>? modIds, List<string>? extSaveEntries = null)
    {
        int n = characterIds?.Count ?? 0;
        Dictionary<string, CharacterUiInfo> chars = new();
        for (int i = 0; i < n; i++)
        {
            string key = characterIds![i] ?? "";
            if (string.IsNullOrEmpty(key))
            {
                continue;
            }
            string title = characterTitles != null && i < characterTitles.Count ? (characterTitles[i] ?? "") : "";
            string desc = characterDescriptions != null && i < characterDescriptions.Count ? (characterDescriptions[i] ?? "") : "";
            string modId = characterModIds != null && i < characterModIds.Count ? (characterModIds[i] ?? "") : "";
            string modName = characterModNames != null && i < characterModNames.Count ? (characterModNames[i] ?? "") : "";
            if (string.IsNullOrEmpty(title))
            {
                title = key.Contains('.') ? key.Substring(key.IndexOf('.') + 1) : key;
            }
            chars[key] = new CharacterUiInfo
            {
                Key = key,
                Title = title,
                Description = desc,
                ModId = modId,
                ModName = string.IsNullOrEmpty(modName) && !string.IsNullOrEmpty(modId) ? modId : modName
            };
        }
        lock (_lock)
        {
            PeerContent pc = new()
            {
                PlayerName = playerName ?? "",
                CharacterIds = new HashSet<string>(chars.Keys),
                Characters = chars,
                ModIds = new HashSet<string>(modIds ?? new List<string>()),
                ExtSaveEntries = new HashSet<string>(extSaveEntries ?? new List<string>())
            };
            _peers[peerId] = pc;
        }
        AvailabilityChanged?.Invoke();
        ApplyExtSaveIntersection();
    }

    // peer 断开时移除其清单；仅当确实存在该 peer 时才触发刷新与交集重算，避免无谓通知。
    // Remove a peer's manifest on disconnect; only trigger refresh and intersection recomputation when that peer actually existed, avoiding needless notifications.
    public static void OnPeerDisconnected(ulong peerId)
    {
        bool removed;
        lock (_lock)
        {
            removed = _peers.Remove(peerId);
        }
        if (removed)
        {
            AvailabilityChanged?.Invoke();
            ApplyExtSaveIntersection();
        }
    }

    // 清空所有 peer 状态（例如返回主菜单/新开联机会话），并恢复为“仅本地”的交集结果。
    // Clear all peer state (e.g. returning to the main menu / starting a new online session), restoring the "local only" intersection result.
    public static void ResetPeers()
    {
        lock (_lock)
        {
            _peers.Clear();
        }
        AvailabilityChanged?.Invoke();
        ApplyExtSaveIntersection();
    }

    /// <summary>
    /// Intersection of BaseLib extended-save entry ids across self + all connected peers.
    /// With no peers this is the full local set (restores everything).
    /// </summary>
    private static void ApplyExtSaveIntersection()
    {
        try
        {
            var applier = ExtSaveEntriesApplier;
            var provider = ExtSaveEntriesProvider;
            if (applier == null || provider == null)
            {
                return;
            }
            HashSet<string> allowed;
            try
            {
                allowed = new HashSet<string>(provider() ?? new List<string>());
            }
            catch
            {
                return;
            }
            // 从本地全集开始逐个与 peer 求交集；某个 peer 为空时结果为空，提前退出循环。
            // 快照式读取 peer 集合在此锁内完成，避免遍历时被网络线程修改。
            // Start from the full local set and intersect with each peer in turn; if any peer set is empty the result is empty and the loop exits early.
            // Snapshot-style reads of peer sets are done inside this lock, avoiding modification by network threads during iteration.
            lock (_lock)
            {
                foreach (var p in _peers.Values)
                {
                    allowed.IntersectWith(p.ExtSaveEntries);
                    if (allowed.Count == 0)
                    {
                        break;
                    }
                }
            }
            // 在锁外调用应用器（可能触发游戏 API/事件），防止重入死锁。
            // Invoke the applier outside the lock (may trigger game APIs/events), preventing reentrant deadlock.
            applier(allowed);
        }
        catch
        {
            // never let reconciliation break networking
        }
    }

    // 当前已上报清单的 peer 数量（加锁读取，供 UI/补丁判断是否处于联机上下文）。
    // Number of peers that have reported a manifest so far (read under lock; UI/patches use it to determine whether in an online context).
    public static int PeerCount
    {
        get { lock (_lock) { return _peers.Count; } }
    }

    /// <summary>
    /// True if every connected peer reported having this character. With no peers (singleplayer)
    /// everything is allowed.
    /// </summary>
    // 角色过滤核心：必须本地拥有且所有已连接 peer 都拥有。
    // 先排除本地没有的角色（远端占位项不能被真正选中），再逐个检查 peer 的 CharacterIds。
    // Core character filter: must be owned locally AND owned by every connected peer.
    // First exclude characters not present locally (remote placeholders cannot actually be selected), then check each peer's CharacterIds.
    public static bool IsCharacterAllowed(ModelId id)
    {
        string key = ModelKey(id);
        if (!LocalCharacterKeys().Contains(key))
        {
            return false;
        }
        lock (_lock)
        {
            foreach (var p in _peers.Values)
            {
                if (!p.CharacterIds.Contains(key))
                {
                    return false;
                }
            }
        }
        return true;
    }

    /// <summary>Characters locally present AND present on every connected peer.</summary>
    public static List<CharacterModel> AllowedCharacters()
    {
        return ModelDb.AllCharacters.Where(c => IsCharacterAllowed(c.Id)).ToList();
    }

    // ---------------- content allowance (mod intersection) ----------------

    // 运行时装配体 -> 模组 id 的映射缓存：用于根据类型/模型反查它属于哪个模组。
    // 通过 ModManager.Mods 中每个已加载模组暴露的 assemblies 字段建立；基座游戏装配体映射为 null。
    // Runtime assembly -> mod id mapping cache: used to reverse-lookup which mod a type/model belongs to.
    // Built from the assemblies field exposed by each loaded mod in ModManager.Mods; the base game assembly maps to null.
    private static Dictionary<Assembly, string?>? _assemblyModMap;
    private static readonly object _asmLock = new();

    // 懒加载装配体映射表；用独立锁 _asmLock 保护初始化，避免与 _lock 交叉持锁。
    // Lazily initialized assembly mapping table; initialization is protected by dedicated lock _asmLock, avoiding cross-lock holding with _lock.
    private static Dictionary<Assembly, string?> AssemblyModMap
    {
        get
        {
            lock (_asmLock)
            {
                if (_assemblyModMap != null)
                {
                    return _assemblyModMap;
                }
                var map = new Dictionary<Assembly, string?>();
                Assembly baseAsm = typeof(ModelDb).Assembly;
                try
                {
                    foreach (var mod in ModManager.Mods)
                    {
                        if (mod.state != ModLoadState.Loaded || mod.manifest == null)
                        {
                            continue;
                        }
                        var asms = mod.assemblies;
                        if (asms != null)
                        {
                            foreach (var a in asms)
                            {
                                if (a != null && !map.ContainsKey(a))
                                {
                                    map[a] = mod.manifest.id;
                                }
                            }
                        }
                    }
                }
                catch
                {
                }
                map[baseAsm] = null;
                _assemblyModMap = map;
                return map;
            }
        }
    }

    /// <summary>Manifest id of the mod that owns an assembly, null for base game / unknown.</summary>
    // 先对兼容桥自身、基座游戏装配体走快速路径，其余再从映射表查找；
    // 未知装配体返回 null，按“基座/基础内容”处理。
    // Fast-path the compat bridge itself and the base game assembly first; look up the rest in the mapping table;
    // unknown assemblies return null and are treated as "base game / base content".
    public static string? GetOwningModId(Assembly? assembly)
    {
        if (assembly == null)
        {
            return null;
        }
        if (assembly == typeof(BridgeSession).Assembly)
        {
            return ModId;
        }
        if (assembly == typeof(ModelDb).Assembly)
        {
            return null;
        }
        return AssemblyModMap.TryGetValue(assembly, out string? id) ? id : null;
    }

    /// <summary>
    /// True when a mod is loaded by the local player AND by every connected peer.
    /// Base game (null/empty mod id) is always allowed. No peers (singleplayer) allows everything.
    /// </summary>
    // 模组交集判断：空 id（基座内容）和兼容桥自身始终允许；
    // 联机时要求每个 peer 的 ModIds 都包含该模组，单人（无 peer）则全部放行。
    // Mod intersection check: empty id (base content) and the compat bridge itself are always allowed;
    // in multiplayer every peer's ModIds must contain the mod, while singleplayer (no peers) allows everything.
    public static bool IsModAllowed(string? modId)
    {
        if (string.IsNullOrEmpty(modId))
        {
            return true;
        }
        if (modId == ModId)
        {
            return true;
        }
        lock (_lock)
        {
            if (_peers.Count == 0)
            {
                return true;
            }
            foreach (var p in _peers.Values)
            {
                if (!p.ModIds.Contains(modId))
                {
                    return false;
                }
            }
        }
        return true;
    }

    // 类型级别的允许判断：按其所在装配体归属的模组走 IsModAllowed；未知/为 null 视为允许。
    // Type-level allowance check: route through IsModAllowed based on the mod owning its assembly; unknown/null is treated as allowed.
    public static bool IsTypeAllowed(Type? type)
    {
        if (type == null)
        {
            return true;
        }
        string? modId = GetOwningModId(type.Assembly);
        return IsModAllowed(modId);
    }

    // 模型对象级别的允许判断，空模型按允许处理，其余委托给类型判断。
    // Model-object-level allowance check: a null model is allowed, others delegate to the type check.
    public static bool IsModelAllowed(AbstractModel? model)
    {
        return model == null || IsTypeAllowed(model.GetType());
    }

    // ModelId -> 具体 Type 的反查缓存，用于在只拿到 ModelId（尚未实例化模型）时判断模组归属。
    // ModelId -> concrete Type reverse-lookup cache, used to determine mod ownership when only a ModelId (not yet an instantiated model) is available.
    private static readonly object _idTypeLock = new();
    private static Dictionary<ModelId, Type>? _modelIdToType;

    // 只按 ModelId 判断是否允许：首次调用懒构建全量 ModelId->Type 映射；
    // 映射中查不到（如运行时新增或已卸载的模型）时保守放行，避免误伤基座内容。
    // Check allowance by ModelId alone: the first call lazily builds the full ModelId->Type mapping;
    // if not found in the mapping (e.g. a model added at runtime or unloaded), conservatively allow, avoiding harm to base content.
    public static bool IsModelIdAllowed(ModelId id)
    {
        if (id == ModelId.none)
        {
            return true;
        }
        lock (_idTypeLock)
        {
            if (_modelIdToType == null)
            {
                var map = new Dictionary<ModelId, Type>();
                try
                {
                    foreach (Type t in ModelDb.AllAbstractModelSubtypes)
                    {
                        try
                        {
                            map[ModelDb.GetId(t)] = t;
                        }
                        catch
                        {
                        }
                    }
                }
                catch
                {
                }
                _modelIdToType = map;
            }
            if (_modelIdToType.TryGetValue(id, out Type? type))
            {
                return IsTypeAllowed(type);
            }
            return true;
        }
    }

    /// <summary>Returns the manifest id of the mod that owns a character, or null for base game.</summary>
    // 通过遍历 ModelDb 注册子类匹配 ModelId 找到对应类型，再用 AssemblyInfo.ModForType
    // 判定是否基座游戏以及所属模组；找不到匹配类型时返回 null。
    // Traverse ModelDb registered subtypes matching the ModelId to find the corresponding type, then use AssemblyInfo.ModForType
    // to determine whether it is base game and its owning mod; return null when no matching type is found.
    public static string? GetOwningModId(ModelId id)
    {
        foreach (var t in ModelDb.AllAbstractModelSubtypes)
        {
            if (ModelDb.GetId(t) == id)
            {
                var mod = AssemblyInfo.ModForType(t, out bool isBaseGame);
                if (isBaseGame || mod?.manifest == null)
                {
                    return null;
                }
                return mod.manifest.id;
            }
        }
        return null;
    }
}
