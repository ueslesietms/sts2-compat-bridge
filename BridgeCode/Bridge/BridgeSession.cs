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
public sealed class CharacterUiInfo
{
    public string Key = "";
    public string Title = "";
    public string Description = "";
    public string ModId = "";
    public string ModName = "";
}

public static class BridgeSession
{
    public const string ModId = "Sts2CompatBridge";
    public const int FixedHash = 0x53743242;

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

    private static readonly object _lock = new();
    private static readonly Dictionary<ulong, PeerContent> _peers = new();

    /// <summary>Raised when the set of allowed characters may have changed (UI should refresh).</summary>
    public static event Action? AvailabilityChanged;

    public static string ModelKey(ModelId id) => id.Category + "." + id.Entry;

    // ---------------- local character metadata ----------------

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

    public static HashSet<string> LocalCharacterKeys()
    {
        return LocalCharactersUnfiltered().Select(c => ModelKey(c.Id)).ToHashSet();
    }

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
            applier(allowed);
        }
        catch
        {
            // never let reconciliation break networking
        }
    }

    public static int PeerCount
    {
        get { lock (_lock) { return _peers.Count; } }
    }

    /// <summary>
    /// True if every connected peer reported having this character. With no peers (singleplayer)
    /// everything is allowed.
    /// </summary>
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

    private static Dictionary<Assembly, string?>? _assemblyModMap;
    private static readonly object _asmLock = new();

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

    public static bool IsTypeAllowed(Type? type)
    {
        if (type == null)
        {
            return true;
        }
        string? modId = GetOwningModId(type.Assembly);
        return IsModAllowed(modId);
    }

    public static bool IsModelAllowed(AbstractModel? model)
    {
        return model == null || IsTypeAllowed(model.GetType());
    }

    private static readonly object _idTypeLock = new();
    private static Dictionary<ModelId, Type>? _modelIdToType;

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
