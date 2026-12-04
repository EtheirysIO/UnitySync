using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Interface;
using phys1ksUI;
using UnitySync.Audio;
using UnitySync.Clients;
using UnitySync.Sync;

namespace UnitySync.Windows;

/// <summary>Sounds: who played long custom sounds (music) near you, newest first, with a way to find them and make it stop.</summary>
internal sealed partial class MainWindow
{
    private void DrawSounds()
    {
        using (W.FoldCard("soundopts", "Options", config.SoundWatch ? null : "off", out var open, defaultOpen: false))
        {
            if (open)
                DrawSoundOptions();
        }
        W.Spacer();
        DrawMuted();

        if (!config.SoundWatch)
        {
            W.TextWrapped("Watching sounds is off.", Theme.Faint);
            return;
        }

        var shown = hub.Sounds.Sounds;
        if (shown.Count == 0)
        {
            W.TextWrapped($"Nothing yet. When someone near you plays a custom sound of {config.SoundMinSeconds} seconds or more " +
                          "(music, a modded emote), it shows up here: who, which sound, how long it is.", Theme.Faint);
            return;
        }

        for (var i = 0; i < shown.Count; i++)
        {
            ImGui.PushID(i);
            DrawSound(shown[i]);
            ImGui.PopID();
            ImGui.Dummy(new Vector2(0f, Theme.S(6f)));
        }
        if (W.CompactButton("Clear the list"))
            hub.Sounds.Clear();
    }

    private void DrawSoundOptions()
    {
        if (ToggleRow("Watch for long sounds##soundwatch", config.SoundWatch, v => config.SoundWatch = v,
                      tooltip: "Notes who plays a long custom sound near you (a mod's sound in place of the game's)."))
            hub.MarkDirty();
        if (NumberRow("Long means at least", "##soundmin", config.SoundMinSeconds, 5, 600, 5, "s",
                      v => config.SoundMinSeconds = v, config.SoundWatch))
            hub.MarkDirty();
        if (ToggleRow("Tell me in chat##soundchat", config.SoundChat, v => config.SoundChat = v, enabled: config.SoundWatch,
                      tooltip: "A chat line when someone starts a long sound (once per person and sound every 10 minutes)."))
            hub.MarkDirty();
        W.TextWrapped("Shorter sounds (footsteps, spell effects) are ignored, and the game's own sounds never show up: only " +
                      "mods' sounds. A sound is noted when it starts loading, so one replayed right away may not count again.",
                      Theme.Faint);
    }

    /// <summary>Everyone muted, with Unmute: their sounds are silent now, so they'd drop out of the list below.</summary>
    private void DrawMuted()
    {
        if (config.MutedSounds.Count == 0)
            return;
        using (W.Card("muted", "Muted", $"{config.MutedSounds.Count}"))
        {
            foreach (var (key, muted) in config.MutedSounds.ToList())
            {
                ImGui.PushID(key);
                var name = hub.Find(key)?.DisplayName ?? muted.Name;
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(Theme.Ink, name);
                ImGui.SameLine();
                ImGui.TextColored(Theme.Faint, $"{muted.Sounds.Count} {(muted.Sounds.Count == 1 ? "sound" : "sounds")}");
                ImGui.SameLine();
                if (W.CompactButton("Unmute"))
                    hub.Mute.Unmute(key);
                var state = hub.Mute.StatusOf(key);
                W.TextWrapped(state, state.StartsWith("Muted") ? Theme.Dim : Theme.Warning);
                ImGui.PopID();
            }
        }
        W.Spacer();
    }

    private void DrawSound(HeardSound sound)
    {
        var person = sound.PersonKey != null ? hub.Find(sound.PersonKey) : null;
        var playing = sound.MaybePlaying;

        W.StatusDot(playing ? Theme.Accent : Theme.Faint, playing);
        ImGui.SameLine();
        ImGui.TextColored(sound.Self ? Theme.Dim : Theme.Ink, sound.Who);
        using (Fonts.Small.Push())
        {
            var tags = person != null ? string.Join(" ", person.Entries.Keys.Select(k => k.Letter())) : sound.Self ? string.Empty : "not paired";
            var extra = string.Join(" · ", new[] { tags, sound.Count > 1 ? $"{sound.Count}x" : null, Ago(sound.Last) }
                                              .Where(t => !string.IsNullOrEmpty(t)));
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Faint, extra);
        }

        var info = sound.Info;
        var length = $"{SoundWatch.Length(info)}{(info.Loops ? ", loops" : string.Empty)}" +
                     (playing ? (info.Loops ? " · may still be playing" : " · playing") : string.Empty);
        W.TextWrapped($"{sound.Name} · {length}", Theme.Dim);
        if (ImGui.IsItemHovered())
            W.Tooltip($"Replaces: {sound.GamePath}\nFile: {sound.File}");

        if (sound.Self)
            return;
        var target = FindCharacter(sound, person);
        if (W.CompactButton("Target", enabled: target != null, tooltip: target != null ? "Target them, to see who it is." : "Not in range right now."))
            Plugin.Targets.Target = target;
        if (person != null)
        {
            ImGui.SameLine();
            if (hub.Mute.IsMuted(person.Key))
            {
                if (W.CompactButton("Unmute", tooltip: "Lets their sounds play again."))
                    hub.Mute.Unmute(person.Key);
            }
            else if (W.CompactButton("Mute sounds", accent: true,
                                     tooltip: "Silences their long sounds (this one and any they play later). They stay loaded: " +
                                              "everything else of theirs is unchanged."))
                hub.Mute.Mute(person, hub.Sounds.Sounds.Where(s => s.PersonKey == person.Key));
            ImGui.SameLine();
            var canPause = person.Entries.Any(e => !e.Value.WePaused && hub.Get(e.Key).CanDo(ClientFeature.Pause));
            if (W.CompactButton("Pause them", enabled: canPause,
                                tooltip: canPause ? "Pauses them on every client: their mods (and sounds) are gone for you. Unpause on the People page."
                                                  : "Already paused, or no client can pause them right now."))
                hub.PauseEverywhere(person);
        }
    }

    /// <summary>The character to target: the pair's character if loaded, otherwise someone nearby with that name.</summary>
    private static IPlayerCharacter? FindCharacter(HeardSound sound, Person? person)
    {
        if (person != null)
        {
            foreach (var entry in person.Entries.Values)
            {
                if (entry.Address != 0 && Plugin.Objects.CreateObjectReference(entry.Address) is IPlayerCharacter pc)
                    return pc;
            }
        }
        return Plugin.Objects.OfType<IPlayerCharacter>().FirstOrDefault(p => p.Name.TextValue == sound.Who);
    }

    private static string Ago(DateTime time)
    {
        var ago = DateTime.Now - time;
        return ago.TotalSeconds < 60 ? "just now"
             : ago.TotalMinutes < 60 ? $"{(int)ago.TotalMinutes} min ago"
             : time.ToString("t");
    }
}
