# Changelog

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
