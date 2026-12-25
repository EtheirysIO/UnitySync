# Changelog

## 1.0.3.1

- "Always allow" works again with PlayerSync 1.15.6.12 (testing), which moved its never-auto-pause lists into
  per-server settings. Older PlayerSync releases keep working as before.

## 1.0.3.0

- Sphene support, as a fourth client. It goes first in the order (Sphene, Lightless, PlayerSync, Snowcloak): Sphene
  redraws people it thinks look wrong, so when another client also loads them they flicker in and out. Now the other
  client's copy is paused and Sphene keeps them.
- Sphene shares the auto-pause limits, warnings, "always allow" list, notes and cache compression. It has no height
  limit or texture options, and doesn't record whom it auto-paused, so those show as paused by you.
- New Sphene releases are checked automatically, like the other clients.

## 1.0.2.1

- No more stutter once a second: the clients are read a little per frame instead of all at once, and settings are
  saved and cache folders checked in the background. The worst frame went from 10-18 ms (with 50-85 ms spikes) to
  about 7 ms.
- Muting no longer touches the disk every second.

## 1.0.2.0

- Sounds page (`/usync sounds`): who near you is playing a long custom sound (music, a modded emote), which sound and
  how long it is, with an optional chat line. Short sounds (footsteps, spell effects) are ignored.
- Mute sounds: silences someone's long sounds without pausing them; everything else of theirs stays loaded. Unmute
  from the Muted list on the Sounds page.
- Duplicate files: the result counts files, not reads, and shows how many each client's cache listed. First scans are
  faster (files are identified without being opened for reading).

## 1.0.1.0

- Duplicate files: scans remember what they read, so a scan after the first only reads new files (seconds instead of
  minutes). Linking no longer reads every file again. "Already shared" now counts every linked file.
- Clients page: a Self-test button per client, and a note when a client is newer than UnitySync was checked against.
- Every new PlayerSync, Lightless and Snowcloak release is now checked automatically against what UnitySync uses.
- Settings: the accent colors wrap on a narrow window, and the scrollbar stays inside the window.

## 1.0.0.0

First release.

- One list of everyone you're paired with on PlayerSync, Lightless and Snowcloak, merged per person.
- Each person is loaded by one client: duplicates paused, failover when a client drops, stops loading or is paused.
- Paused view with reasons and one-click unpause.
- Shared performance and height limits, warnings, always-allow list, notes, lighter textures and cache compression.
- Cache folder checks and duplicate-file cleanup across the caches.
- Compress the uncompressed textures in your own mods, with backups.
