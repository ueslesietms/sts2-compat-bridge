# STS2 Compat Bridge

English | [简体中文](README.md)

A Harmony patch mod that lets players with **different mods installed** play Slay the Spire 2 multiplayer together.

> Tested version: game v0.115.0 (a two-player session on Linux and Windows with different mod lists works).
> **Both sides must use the same bridge protocol version** (`BridgeManifestMessage.CurrentProtocolVersion`, currently v3): with matching protocol numbers, DLLs from different builds / commits can still connect; mismatched protocol numbers produce `protocol version mismatch` in the log and the other side's lists are ignored. Old builds from before protocol fields were added are not compatible with the current protocol — use DLLs with the same protocol version.

## Installation

Copy the two files below into `<game dir>/mods/Sts2CompatBridge/`, then restart the game:

```
Sts2CompatBridge.dll
Sts2CompatBridge.json
```

(If you build from source, `dotnet build` copies them there automatically; see "Building" below.)

Example locations:

- Linux: `~/.local/share/Steam/steamapps/common/Slay the Spire 2/mods/Sts2CompatBridge/` (or wherever your Steam library actually keeps `steamapps/common/Slay the Spire 2/mods/Sts2CompatBridge/`)
- Windows: `C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2\mods\Sts2CompatBridge\`
  (if `mods` is a junction pointing elsewhere, write into the real target directory)

If the log shows `[Sts2CompatBridge] initialized`, the mod loaded successfully.

## Building

Requires the .NET 9 SDK (the first build restores NuGet packages such as `Godot.NET.Sdk 4.5.1` and `Krafs.Publicizer`, so it needs network access).

```bash
# Specify the game directory (three ways: command-line property, env var, or default Steam path)
dotnet build -p:Sts2Path="/path/to/Slay the Spire 2"
# or
STS2_PATH="/path/to/Slay the Spire 2" dotnet build
```

By default the build looks for the game under each platform's usual Steam path; if `sts2.dll` is not found it fails with an error telling you to pass `-p:Sts2Path`. No path is hardcoded in the project. If the game is in a non-default location, you can also create a `local.props` in the project root (gitignored) with `<Sts2Path>...</Sts2Path>`; both IDEs and the CLI pick it up.

After building, `Sts2CompatBridge.dll` + `Sts2CompatBridge.json` are copied to `<Sts2Path>/mods/Sts2CompatBridge/` by default (pass `-p:AutoInstallMod=false` to disable the auto install). Build output:

```
.godot/mono/temp/bin/Debug/Sts2CompatBridge.dll
```

## What it does

During the handshake the game checks versions, the mod list (`id-version`) and the model database hash; during a run it keeps comparing combat state checksums, and many tables are numbered by "position after sorting installed mods". Different mod sets either fail to connect or deserialize into garbage. The bridge handles these layers:

1. **Content-hash addressing** (`MappingPatches`)
   In `ModelIdSerializationCache`, netIds for category / entry / property / epoch change from "sorted position" to "32-bit content hash of the name", with bit width forced to 32 bits, independent of which mods are installed; unknown ids fall back to `NONE`/`__unknown`. BaseLib's `SavedSpireField` injects property names only after `Init`, so the bridge registers and syncs them dynamically by hash.

2. **Handshake bypass and list masquerading** (`BridgeNetPatches`)
   `PeerVersionInfo.LocalDefault` clears the mod list and sets the hash to a constant; `HandshakeManager.TryReadHandshakeMessage` lets `VersionMismatch` / `ModMismatch` through. After connecting, both sides exchange a custom message `BridgeManifestMessage` (id 54) carrying: protocol version, character list, mod list and BaseLib extended-save entry list; a mismatched protocol version logs `protocol version mismatch` and ignores that peer's lists. The host forwards each client's manifest (supports 3+ players).

3. **Content filtering (by the intersection of mods shared by everyone)** (`ContentFilterPatches`, `ContentFilterListsPatches`, `ContentFilterGapPatches`)
   Any mod not present on every peer has its content filtered out of the run, so both sides share the same pools/RNG:
   - `ModelDb` collections (characters, shared events/ancients/pools, Acts/ActsByIndex, AllCards/Relics/Potions, AllEvents/Encounters/Ancients, the various Pools, Modifiers, etc.)
   - `CardPoolModel.AllCards` / `RelicPoolModel.AllRelics` / `PotionPoolModel.AllPotions`
   - `ActModel` encounters/events/ancients (replaced with filtered versions inside `GenerateRooms`)
   - `UnlockState.Characters` / `SharedAncients`, `RestSiteOption.Generate`, `ModelDb.AllPowers` / `Monsters`
   - BaseLib `CustomContentDictionary` custom character/encounter/ancient/event/act lists, the three shared-pool patch lists, `ModHelper._moddedContentForPools`
   - Lobby and run-start `ModifierModel` lists (`StartRunLobby.BeginRunForAllPlayers/BeginRunLocally`, `RunState.CreateForNewRun/CreateShared`) — some mods' prefixes inject their own modifiers too, and those get filtered as well
   - BaseLib `ModHelper` run/combat hook subscribers filtered by declaring assembly (e.g. run/combat hook subscribers registered by some mods)
   - `MessageTypes` / `ActionTypes`: vanilla types keep their fixed ids 0..N, bridge types follow right after, and types from other mods are only included if the mod is shared by everyone, sorted by (mod id, FullName); the list is rebuilt when the set changes (fields are replaced atomically)

4. **Character disabling and hints** (`CharacterFilterPatches`)
   Characters from non-shared mods are locked on the character select screen with a hint text (runtime-injected `STS2BRIDGE.CHARACTER_UNAVAILABLE*` into `main_menu_ui`); the random character pool excludes disabled characters; `StartRunLobby.SetLocalCharacter` / `ChangeCharacter` are intercepted to block bypasses.

5. **BaseLib extended-save reconciliation** (`ExtendedSaveReconciler`)
   `ExtendedSaveHandlers<,>.RegisteredSaves` is a stream of "bool + payload" written in entry order. The bridge exchanges registered entry ids in the manifest, trims each side to the global intersection, and restores them after a disconnect.
   Before sending load-join / rejoin responses (`ClientLoadJoinResponseMessage` / `ClientRejoinResponseMessage`) and lobby join responses, the bridge unicasts the local manifest to the peer first (`LoadRunLobbyManifestFirstPatch` etc. prefixes), so the peer has already pruned its extended-save list to the intersection before deserializing the packet carrying the `SerializableRun`. Otherwise the two sides' list lengths differ and the stream misaligns (`Unknown ModelId` + `OutOfMemoryException` dropped packet → load-join timeout).

6. **Other safety nets**
   - `ChecksumPatches`: skip `ChecksumTracker` comparison when bridged peers are connected (serialized bytes can differ because of one-sided properties, which would falsely report divergence and kick the client); singleplayer is untouched.
   - `EnumWidthPatch`: pre-fill `MaxEnumValueCache` with `int.MaxValue` for all int enums so `WriteEnum/ReadEnum` are always 32-bit and BaseLib CustomEnum's large hash values are not truncated.
   - `NetworkSafetyPatches`: add a Finalizer to `NetMessageBus.TryDeserializeMessage` (drop the packet on exception instead of crashing); BaseLib `CustomMessageWrapper` no longer throws `KeyNotFoundException` on unknown custom keys.

7. **Mod compatibility**: the bridge's manifest sets `affects_gameplay: false` and registers no models; with no peers (singleplayer) all filters pass through, leaving vanilla behavior untouched.

8. **Force-trying to join friends** (`ForceJoinPatches`)
   The "Multiplayer → Join Friends" list adds three kinds of extra friends on top of the open-lobby friends reported by Steam: ① friends currently playing StS2 but with no joinable lobby (private/closed/in-progress lobbies); ② friends shown as offline (some may be invisible/offline-mode online with an open room — Steam hides game/lobby info for invisible friends and doesn't let you query their game library/inventory, so they can only be listed for a forced attempt); ③ all remaining Steam friends (online but not playing StS2, etc.), collapsed into a "＋ Show all friends (N)" row. Offline friends and remaining friends are collapsed by default (with "＋ Show offline friends (N)" and "＋ Show all friends (N)" rows respectively; click to expand, click again to collapse). These buttons (offline/invisible names shown in gray) carry a small yellow "!" badge in the top-right corner with a hover tooltip; clicking skips the Steam lobby and connects P2P directly to the friend's Steam ID. The host accepts direct connections from Steam friends (even outside a lobby), and players already in a run can use it to reconnect directly after a disconnect. Direct connections without a lobby no longer throw due to a null `LeaveLobby`.

9. **Character-select button sync and placeholder characters** (`CharacterSyncPatches`)
   The manifest (protocol v3) also includes each character's localized name, description, owning mod, and player names. The character select screen adds a placeholder button with a "?" symbol for characters the other side has but whose mod is missing locally: clicking shows the character's real name and description, the required mod (name + id), and the list of players in the lobby who have that mod installed (local player marked "（你）"). Characters installed locally but locked because the other side lacks the mod show the same info. Placeholder buttons cannot be selected / started, preventing non-local characters from entering the lobby or save.

## Not guaranteed / Known limitations

- Only **content models** are filtered. If the other side installs Harmony patch mods that directly change **vanilla logic/numbers** (e.g. card damage, reward generation), the bridge can't do anything about it and state divergence may occur.
- Loading old saves / rejoining a run requires the save to contain no mod-exclusive content the other side lacks; if it does (cards/relics from a mod the other side doesn't have), unknown entries fall back to `NONE` and correct operation is not guaranteed.
- Character select, combat, etc. are patched on top of the vanilla UI; game updates may require adaptation.
- Only v0.115.0 has been tested so far.

## Source layout

```
BridgeCode/
  MainFile.cs                       [ModInitializer] entry point: init components + Harmony.PatchAll
  Util/StableHash.cs                FNV-1a 32-bit deterministic hash
  Bridge/BridgeSession.cs           Session state: peer list, content permissions, events
  Bridge/BridgeManifestMessage.cs   manifest network message
  Patches/MappingPatches.cs         ModelId content-hash addressing + dynamic property registration + bit width
  Patches/BridgeNetPatches.cs       handshake, manifest exchange, LocalDefault masquerading
  Patches/MessageTypePatches.cs     MessageTypes / ActionTypes rebuild (by shared mods)
  Patches/CharacterFilterPatches.cs character disabling, hints, random pool, selection guard
  Patches/ContentFilterPatches.cs   ModelDb / pools / acts / UnlockState getter filtering
  Patches/ContentFilterListsPatches.cs  BaseLib list trimming + lobby modifier filtering
  Patches/ContentFilterGapPatches.cs    gap-filling filter points + hook subscribers + CreateForNewRun
  Patches/ExtendedSaveReconciler.cs BaseLib extended-save entry intersection trimming
  Patches/ChecksumPatches.cs        skip checksum comparison in multiplayer
  Patches/EnumWidthPatch.cs         force enum width to 32 bits
  Patches/NetworkSafetyPatches.cs   deserialization + custom message fault tolerance
  Patches/ForceJoinPatches.cs       force-try joining friends: friend list completion + direct P2P + host allowance
  Patches/CharacterSyncPatches.cs   placeholder buttons for the other side's mod characters + name/desc/mod/installed-players display
```

## Troubleshooting

Log locations:

- Linux: `~/.local/share/SlayTheSpire2/logs/godot.log`
- Windows: `%APPDATA%\SlayTheSpire2\logs\godot.log`

Key log lines:

- `[Sts2CompatBridge] initialized` — bridge loaded successfully
- `[Sts2CompatBridge] content-hash addressing enabled. Categories: .. Entries: ..` — hash addressing enabled
- `[Sts2CompatBridge] manifest from peer <id>: N characters, M mods, K ext-save entries` — manifest exchange succeeded
- `[Sts2CompatBridge] content filtering active (peers=N)` — content filtering active
- `[Sts2CompatBridge] Disabled character CHARACTER.XXX` — a character was disabled because the other side lacks its mod
- `[Sts2CompatBridge] force-join patches applied` — force-join patches applied
- `[Sts2CompatBridge] force-join: showing friend <id> in the Join Friends list` — a friend without an open lobby was added to the list
- `[Sts2CompatBridge] force-join: direct P2P connected to host <id>` — direct P2P connection without a lobby succeeded
- `protocol version mismatch from peer ...` — bridge protocol versions differ; switch to a DLL with the same protocol version (currently v3)

If the game reports "initialization failed / mod initialization exception", search the log for `Exception thrown when calling mod initializer of type Sts2CompatBridge.MainFile`; the specific Harmony patch exception is usually right before it.

## Credits

- [Alchyr/ModTemplate-StS2](https://github.com/Alchyr/ModTemplate-StS2): project template and mod integration reference.
- BaseLib (Alchyr): the runtime-compatible mod extension framework; the bridge's save reconciliation, network messages and content filtering all depend on it.
- The friends who took part in cross-mod multiplayer testing, and all mod authors who blazed these trails.

## Disclaimer

- This mod is an unofficial third-party tool, not affiliated with or endorsed by MegaCrit Games (developer of Slay the Spire 2), BaseLib, or any other mod authors.
- This repository contains no game files and no third-party mod code or assets; building requires that you own the game and reference assemblies from your local game directory.
- This mod works by modifying in-memory handshake checks, serialization mappings and content filtering so players with different mods can play together. Game or mod (e.g. BaseLib) updates may break it, crash it, or cause state desync.
- Use it only for private multiplayer among friends who are all aware and consenting; do not use it for cheating, ruining others' experience, or violating any game terms of service. You bear all consequences of using this mod.

## License

[MIT](LICENSE)
