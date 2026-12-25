# How UnitySync works

UnitySync does not sync anything. It never talks to a sync server itself and never changes the sync clients' files or
code. Everything it does goes through what the clients already expose while they run: their public IPC where there is
one, and otherwise .NET reflection into the running plugin instance, the same way a user would click buttons in each
client's UI.

This document lists every method it uses, so the clients' developers can see exactly what we touch, and so we can
replace any of it with a proper integration. If you maintain one of these clients and want to offer an API for any of
this, please reach out: a supported call is always better than reflection.

Supported clients, as installed from their own repositories:

| | PlayerSync | Lightless | Snowcloak | Sphene |
|---|---|---|---|---|
| Dalamud InternalName | `MareSempiterne` | `LightlessSync` | `Snowcloak` | `Sphene` |
| Entry class | `MareSynchronos.Plugin` | `LightlessSync.Plugin` | `Snowcloak.Plugin` | `Sphene.Plugin` |
| Path to its `IHost` | `Plugin._host` | `Plugin._lifecycle._host` | `Plugin._host` | `Plugin._host` |
| IPC prefix | `PlayerSync` | `LightlessSync` | `Snowcloak` | `Sphene` |

The installed builds are the reference, not the repositories' HEAD: member names are checked against the shipped DLLs.

## Reaching a client

1. Find the loaded plugin: Dalamud's `PluginManager` → the `LocalPlugin` whose InternalName matches → its plugin
   instance (`Interop/LoadedPlugins.cs`).
2. Read its `IHost` from the field above, then resolve **singletons only** from `host.Services`: `ApiController`,
   `PairManager`, the configuration services. Scoped services are never resolved (Lightless validates scopes and throws;
   others are disposed on logout).
3. Each client lives in its own `AssemblyLoadContext`. UnitySync never compiles against a client's types: it finds
   types by name inside that client's load context and builds DTOs and enums from them (`Interop/Reflect.cs`,
   `SyncClient.FindType`). Example: a pause is `new UserPermissionsDto(userData, permissions)` where both types come
   from the client's own API assembly.
4. When a client reloads (a new plugin instance), everything is looked up again. No client object is kept across
   refreshes.
5. All reads happen on the framework thread, once a second (`Sync/SyncHub.cs`).

### Feature checks

Every type and member UnitySync uses in each client is listed in one place, `Clients/ClientRequirements.cs`, tagged
with the feature that needs it. That list is used three ways:

- **In game, on attach.** UnitySync checks the list against the running client (`Clients/SyncClient.Features.cs`). If
  a client update renames something, only that feature turns off for that client, and the Clients page says which.
  Nothing is called blind.
- **Self-test.** The Self-test button on each client's card runs every read UnitySync does, live, and shows what worked
  (`Clients/SyncClient.SelfTest.cs`). It changes nothing and pauses nobody.
- **Every new client release, before anyone installs it.** A daily GitHub Action (`.github/workflows/client-watch.yml`)
  reads each client's public Dalamud repo feed. For every new stable or testing version it downloads the zip and runs
  `tools/ClientCheck` on it, which reads the client's DLLs as metadata only (`MetadataLoadContext`: nothing from the
  client is run). It opens an issue per version: which features break, or "all good" (closed right away). Checked
  versions are kept in `.github/client-versions.json`, which the plugin embeds, so the Clients page can say when an
  installed client is newer than anything UnitySync was checked against.

## What is read

| Data | PlayerSync | Lightless | Snowcloak | Sphene |
|---|---|---|---|---|
| Connection, your UID and name, users online | `ApiController.ServerState`, `UID`, `DisplayName`, `OnlineUsers` | same | same | same |
| Pairs and syncshells | `PairManager.DirectPairs`, `GroupPairs`, `Groups` | `PairManager.GetCollectionView()` (internal) | `PairManager.DirectPairs`, `GroupPairs`, `Groups` | `PairManager.DirectPairs`, `GroupPairs`, `Groups` |
| Permissions | `Pair.UserPair.OwnPermissions` / `OtherPermissions` | same | same (+ per-syncshell `OwnGroupUserPermissions`) | same |
| Character name | `Pair.PlayerName` | `Pair.PlayerName` | `Pair.GetPlayerName()` | `Pair.PlayerName` |
| Character address | `Pair.Address` | `Pair.PlayerCharacter` | from `Pair.ObjectIndex` | `Pair.GetPlayerCharacterAddress()` |
| Who is being loaded | IPC `PlayerSync.GetHandledAddresses` | IPC `LightlessSync.GetHandledAddresses` | IPC `Snowcloak.GetHandledAddresses` | IPC `Sphene.GetHandledAddresses` |

`GetHandledAddresses` is the ground truth for "which client is applying mods to which character right now".

### One person across clients

A person is merged across clients by their character key: SHA-256 of the content ID's decimal string, upper-case hex.
PlayerSync reports it as `Pair.HashedCID`, Lightless and Sphene as `Pair.Ident`; for Snowcloak UnitySync computes it from the
visible character's content ID. Once known, the link from each client's UID to the key is remembered, so people stay
merged while they are offline. The last character name seen for each pair is remembered for the same reason.

## Pausing and unpausing

| | Individual pair | Inside a syncshell |
|---|---|---|
| PlayerSync | `ApiController.UserSetPairPermissions(new UserPermissionsDto(user, perms))` | the individual pair pause (no per-member pause exists) |
| Lightless | same | same |
| Snowcloak | same | `GroupChangeIndividualPermissionState(new GroupPairUserPermissionDto(group, self, perms))` for syncshell-only pairs |
| Sphene | same | the individual pair pause |

`perms` is the pair's current permissions with `Paused` (1) set or cleared and `Sticky` (16) kept, so a syncshell-wide
toggle doesn't undo it. These are the calls each client's own pause button makes; the other person sees the pause, the
same as if you had clicked it.

## The autopilot (`Sync/Autopilot.cs`)

The order is fixed: **Sphene, then Lightless, then PlayerSync, then Snowcloak**. Sphene is first because it does the
most on its own (it redraws people it thinks look wrong), so it's the one left loading them. It's not a setting on purpose: two UnitySync users
always pick the same client for each other, so they never pause each other on different clients.

For each person on two or more clients ("usable" = connected there, and they haven't paused you there):

1. **Duplicates.** Syncing on two or more usable clients → pause all but the first in the order.
2. **Failover.** Nothing syncing and their character is nearby for 12 s (+0-20 s random) → unpause the next client
   UnitySync itself paused. Never done for someone a client paused for performance.
3. **Return.** A UnitySync pause sits on a client above the one in use → unpause it, so the preferred client takes them
   back (rule 1 then pauses the lower one).
4. **Stuck load.** "Syncing" on a client that hasn't loaded them (not in its `GetHandledAddresses`) for 90 s while
   another client could → switch, and skip the stuck client for that person for 30 minutes.

Guards: only pauses UnitySync made itself are ever undone automatically; pausing or unpausing someone by hand hands them
over to you. 20 s between actions per person, and more than 8 actions in an hour freezes that person for the session.
A preferred client set per person goes ahead of the usual order. The first pass waits until every loaded client has
connected (10 s quiet, 90 s at most) and is summarized in chat.

### Performance auto-pauses

Each client pauses heavy people its own way, and UnitySync reads them where it can so it can show and undo them:

- PlayerSync: a server pause whose reason (`Pair.GetPauseReason()`) mentions a threshold.
- Lightless: a server pause recorded in `PlayerPerformanceConfig.AutoPausedPlayers`.
- Snowcloak: no server pause; a local hold (`Pair.IsAutoPaused`).
- Sphene: a server pause it doesn't record, so it shows as a pause by you.

## Shared settings (`Sync/PerformanceSync.cs`, `Clients/PerformanceSettings.cs`)

Off until you turn it on; then seeded from the first client in the order, written through each client's running
configuration service and saved, and checked every 5 s so a change made in one client's own settings is put back.

- Write: PlayerSync, Lightless and Sphene `ConfigurationServiceBase<T>.Current` then `Save()`; Snowcloak `ConfigDocument<T>.Update(Action<T>)`.
- Services: `PlayerPerformanceConfigService` on every client; the main configs `MareConfigService`, `LightlessConfigService`,
  `SnowcloakConfigService`, `SpheneConfigService` for the main-config options.

| Setting | PlayerSync | Lightless | Snowcloak | Sphene |
|---|---|---|---|---|
| Auto-pause on/off, VRAM, triangles | `AutoPausePlayersExceedingThresholds`, `VRAMSizeAutoPauseThresholdMiB`, `TrisAutoPauseThresholdThousands` | same | same | same |
| Also pause preferred pairs, warnings | `AutoPausePlayersWithPreferredPermissionsExceedingThresholds`, `WarnOnExceedingThresholds`, `VRAMSizeWarningThresholdMiB`, `TrisWarningThresholdThousands` | same | n/a | same |
| Height limit | `AutoPausePlayersExceedingHeightThresholds`, `MaxHeightManual`, `MaxHeightMultiplier`, `MaxHeightAbsolute` | `AutoPausePlayersExceedingHeightThresholds`, `HeightAutoPauseUseFixedHeightThreshold`, `HeightAutoPauseThresholdPercentV2`, `HeightAutoPauseFixedHeightCentimetersV2` | on/off and mode via `NullifyHeightAboveNormalMaxPercent` / `NullifyHeightAboveEstimatedCentimeters`, `HeightNormalMaxPercent`, `HeightEstimatedCentimeters` | n/a |
| Lighter textures for others | `TextureCompressionMode` (3 always compressed / 0 source quality; unset = 3) | `EnableTextureDownscale` + `EnableUncompressedTextureCompression` | `TextureShrinkMode` (3 always / 0 never) | n/a |
| Compress the cache on disk | main config `UseCompactor` | same | same | same |
| Always allow a person | `UIDsToIgnore`, `UIDsToIgnoreForHeightPausing`; from 1.15.6.12 per server, through `PerformanceConfigurationManager.HasOverride` / `ChangeOverride` with `PairOverrideList.AutoThresholdPausing` and `AutoHeightPausing` | `UIDsToIgnore`, `HeightAutoPauseIgnoredUIDs` | `BlockListStore` whitelist (`AddWhitelistUid` / `RemoveWhitelistUid`) | `UIDsToIgnore` |

## Per-person actions

- **Note:** PlayerSync, Snowcloak and Sphene `Pair.SetNote`; Lightless `ServerConfigurationManager.SetNoteForUid(uid, note, true)`.
  Optionally copied to the person's other clients where they have none.
- **Reload:** PlayerSync `Pair.ReapplyCachedData(true)`; Lightless, Snowcloak and Sphene `Pair.ApplyLastReceivedData(true)`.
- **Add / remove pair:** each client's `ApiController.UserAddPair` / `UserRemovePair`.

## Cache checks (`Health/CacheHealth.cs`, `Health/StorageProbe.cs`)

Each client's cache folder is read from its `config.json` (`CacheFolder`). Errors: two clients sharing or nesting a
folder (each client's cleanup would delete the others' files); a cache folder that is, contains, or is inside Penumbra's
mod folder (IPC `Penumbra.GetModDirectory`). Warnings: not set, missing, network or removable drive, or a hard drive
(detected by the volume's seek penalty, `IOCTL_STORAGE_QUERY_PROPERTY` / `StorageDeviceSeekPenaltyProperty`).

## Duplicate files across caches (`Health/CacheDedupe.cs`, `Health/HashCache.cs`)

On request only. Scans the clients' cache folders (never Penumbra's), skipping dot folders, `downloads`, `*.tmp` and files
written in the last 2 minutes. The copy in the first client in the order is kept; other clients' copies on the same
drive are replaced by NTFS hard links to it. This is safe because every client writes cache files as "temp file, then
move", never in place, and a client deleting its copy only removes its own name.

The scan reads as little as it can:

1. Name, size and write time come from the directory listing alone.
2. Only sizes that two or more clients have can be duplicates; nothing else is touched.
3. What a scan learns is remembered per path (`dedupe-hashes.bin` in the plugin config folder): the file behind the
   name (volume and NTFS file index), and its hashes. While the listed size and write time are unchanged the file isn't
   opened again. A rescan with nothing new only lists the folders.
4. Hard links are one file: hashed once, and a size whose files are all one file needs nothing.
5. Files over 64 KiB are sampled first (SHA-256 of the first and last 32 KiB). Only files whose sample matches a file
   another client has are read whole (SHA-256).
6. On SSDs a few files are read at once; on a hard drive one at a time, in path order.

The file names aren't used: PlayerSync names files by SHA-1 and Lightless and Snowcloak by BLAKE3, but Lightless
rewrites some files (texture compression) without renaming them, so a name doesn't prove the content.

Linking checks, right before each link, that the kept file and the copy are still the files the scan saw (same file
index, size and write time: a client replacing a file gives the name a new file, a write in place a new write time),
links to a temporary name, then moves it over the copy in one step. Anything changed or open is skipped. Linked copies
are remembered as the kept file, so the next scan doesn't read them.

## Who is playing a sound (`Audio/SoundWatch.cs`, `Audio/SoundFile.cs`)

Penumbra's `Penumbra.GameObjectResourcePathResolved` event reports every file it swaps in for a specific character
(the character, the game path asked for, the file used instead). UnitySync keeps the `.scd` ones (sounds): a custom
sound on someone is their mod's file in place of the game's, so this catches modded music and emote sounds and who they
came from. The game's own sounds aren't swapped and never show up. A minion or mount's sound is put on its owner. The
character is matched to a person through the addresses the clients report for their pairs.

Only long sounds are kept (20 seconds or more by default: music, not footsteps or spell effects). Each sound file's
length is read once, in the background; after that a short file is dropped as soon as it's reported, before anything
else is done with it. The event comes on the thread that loaded the file: it's a suffix check there, and sounds are
queued for the framework thread. A sound is noted when it loads, so one replayed while still loaded may not be reported
again.

A sound's length comes from the `.scd` headers, without decoding: the u16 at 0x32 is the number of audio entries and the
u32 at 0x3C their offset table; each entry starts with data size, channels, sample rate, codec, loop start and loop end.
Ogg Vorbis (codec 6) lengths come from the last Ogg page's sample position, MS-ADPCM (12) and PCM (1) from the data
size. A loop end means the sound loops.

"Pause them" pauses the person on every client by hand, like a badge click on the People page.

"Mute sounds" (`Audio/SoundMute.cs`, `Audio/SilentSound.cs`) silences someone's long sounds and leaves them loaded. A
Penumbra temporary mod (`Penumbra.AddTemporaryMod.V5`, tag "UnitySync: muted sounds", priority 100, above the sync
clients' own files at 0) goes on their collection (`Penumbra.GetCollectionForObject.V5`) and redirects each of their
long sounds to a silent copy of their file. The copy is made in place: every audio entry is overwritten with one
block of silent MS-ADPCM (same channels and sample rate, no loop) and the rest of that entry's data zeroed, so the
file's size, offsets and sound tables stay exactly the same. Copies are kept in the plugin config folder, one per
source file.

It's only applied while the person is loaded by a sync client and their collection is a temporary one (not in
`Penumbra.GetCollections.V5`, which lists the installed collections: yours, the default, any you made): never on a
shared collection, where it would mute the sound for everyone. When the client gives them
a new collection, the mod goes on the new one; new long sounds from a muted person are added. Their character is
redrawn when something new is muted, which stops a sound that's playing. Unmuting, or unloading UnitySync, removes
the mod.

## Compressing your own textures (`Textures/TextureCompressor.cs`)

Through Penumbra's IPC only:

- What you wear: `Penumbra.GetGameObjectResourcePaths.V5` for your character; or every `.tex` under
  `Penumbra.GetModDirectory`. Only files inside Penumbra's mod folder are considered.
- Candidates: uncompressed 8-bit color formats (B8G8R8A8, B8G8R8X8, B4G4R4A4, B5G5R5A1), read from the `.tex` header.
  Textures under 1024x1024 and dye ID maps (`*_id`) are left out by default.
- Each original is copied to a backup in UnitySync's config folder (with a manifest) before
  `Penumbra.ConvertTextureFile(path, path, Bc7Tex, mipMaps: true)`. A result that isn't BC7 is put back from the backup.
  Then `Penumbra.RedrawObject.V5` redraws you. A backup can be restored or deleted from the window.

## What would make this less hacky

Any of these as public IPC would let UnitySync drop the matching reflection:

- Pair list with UID, character key, name, permissions, online/visible state and "auto-paused for performance".
- Pause / unpause a pair (and a syncshell member).
- Read / write the performance thresholds and the texture options.
- Set a note, reload a pair, add / remove a pair.
- An event when a pair's state changes, instead of polling once a second.
