# UnitySync: NASC (Not Another Sync Client)

<img src="UnitySync/images/icon-256.png" alt="UnitySync" width="128" align="right" />

A Dalamud plugin for Final Fantasy XIV that manages **PlayerSync**, **Lightless**, **Snowcloak** and **Sphene** together.

**UnitySync is not another sync client.** It doesn't connect to a sync server, doesn't upload or download anything,
and doesn't replace any of them. You keep running the clients you already use; UnitySync sits on top of them and
makes them work together instead of against each other.

## Why

Running two or three sync clients at once is common: your friends are spread across them. But the clients don't know
about each other. The same person gets loaded twice and the two fight over their character, auto-pauses on one client
go unnoticed, every client has its own performance limits, and caches end up duplicated (or worse, pointed at the same
folder).

## What it does

- **One list.** Everyone you're paired with on any client, merged per person (P, L, S, Sp badges), with filters for
  online, nearby, on several clients, paused, and per client. Your own UID and server population on each client at
  the top. Character names are remembered, so offline people still have a name.
- **One client per person.** If someone syncs on more than one client, the extras are paused. If the active one drops,
  stops loading them, or they pause it, another takes over. The order is fixed: Sphene, Lightless, PlayerSync, Snowcloak, so
  two UnitySync users always agree. You can pin a person to a client, or take them over by hand.
- **Paused people.** See who is paused where and why (by you, by UnitySync, by a client's performance limits, or by
  them), and unpause in one click.
- **Shared settings.** The same auto-pause limits (VRAM, triangles, height), warnings, "always allow" list, notes,
  lighter textures for others, and cache compression on every client (where the client has the option).
- **Cache checks.** Warns when clients share a cache folder, when a cache sits in Penumbra's mod folder, or on a hard
  drive. Can replace duplicate files across the caches with hard links.
- **Your textures.** Finds uncompressed textures in your own mods (what you wear, or everything) and compresses them
  with Penumbra, backing up every original first.
- **Who's playing that sound.** When someone near you plays custom music or a modded emote sound, the Sounds page
  (and optionally chat) shows who, which sound and how long it is, with buttons to target them, mute just their
  sounds (they stay loaded), or pause them.
- Add or remove a pair on any client, reload a person, startup report in chat.

Commands: `/unitysync` (or `/usync`) opens the window; `/unitysync config` the settings; `/unitysync activity` what it
did; `/unitysync sounds` who played custom sounds near you.

## Install

Add `https://repo.etheirys.io/repo.json` to Dalamud's custom plugin repositories (Settings → Experimental), then
install **UnitySync: NASC** from the plugin installer. You need at least one of PlayerSync, Lightless, Snowcloak or Sphene.

## Things to know

- **Pauses are real pauses.** UnitySync pauses with the same call as each client's own pause button, so the other
  person sees you paused them on that client (while you sync on another).
- **It reaches into the clients.** None of them has an API for this, so UnitySync uses their public IPC where it can
  and .NET reflection into the running plugins otherwise. It never changes their files. If a client update renames
  something, only the affected feature turns off (the Clients page says which) until UnitySync is updated.
- **Texture compression changes your mod files.** Originals are backed up and can be restored from the window.
- Not affiliated with PlayerSync, Lightless, Snowcloak, Sphene or Square Enix.

## For sync client developers

Every method UnitySync uses is documented in [docs/METHODS.md](docs/METHODS.md), along with the list of IPC calls that
would let it stop using reflection. If you'd like to offer an integration, or want UnitySync to stop touching
something, please open an issue or reach out to phys1ks: that's very welcome.

## Building

```
git clone --recursive https://github.com/EtheirysIO/UnitySync
dotnet build UnitySync/UnitySync.csproj -c Release
```

Needs the .NET 10 SDK and a Dalamud dev install (or `DALAMUD_HOME`). The UI kit,
[phys1ksUI](https://github.com/EtheirysIO/phys1ksUI), is a submodule (`git submodule update --init` if you cloned
without `--recursive`). Releases are built by GitHub Actions from a `vX.Y.Z.W` tag.

## License

AGPL-3.0-or-later. See [LICENSE](LICENSE).
