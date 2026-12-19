using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;

namespace Sts2CompatBridge;

/// <summary>
/// Shared session state for the compat bridge: which peers reported which content.
/// Thread-safe enough for the game's usage (main + network threads).
/// </summary>
public static class BridgeSession
{
    public const string ModId = "Sts2CompatBridge";
    public const int FixedHash = 0x53743242;

    private sealed class PeerContent
    {
        public HashSet<string> CharacterIds = new();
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

    public static HashSet<string> LocalCharacterKeys()
    {
        return ModelDb.AllCharacters.Select(c => ModelKey(c.Id)).ToHashSet();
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
        return new BridgeManifestMessage
        {
            protocolVersion = BridgeManifestMessage.CurrentProtocolVersion,
            characterIds = LocalCharacterKeys().ToList(),
            modIds = LocalModIds(),
            extSaveEntries = ext
        };
    }

    public static void OnPeerManifest(ulong peerId, List<string> characterIds, List<string> modIds, List<string>? extSaveEntries = null)
    {
        lock (_lock)
        {
            var pc = new PeerContent
            {
                CharacterIds = new HashSet<string>(characterIds ?? new List<string>()),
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
