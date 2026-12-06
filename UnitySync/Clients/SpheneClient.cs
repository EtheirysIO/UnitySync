using UnitySync.Interop;

namespace UnitySync.Clients;

/// <summary>
/// Sphene (InternalName Sphene). Host: <c>Plugin._host</c>. Closest to PlayerSync: <c>Pair.Ident</c> is the character
/// key, the character's address comes from <c>GetPlayerCharacterAddress()</c>, and its never-auto-pause list is
/// <c>UIDsToIgnore</c> in its performance settings. It doesn't record whom it auto-paused, so those pauses can't be told
/// apart from a hand-made one.
/// </summary>
internal sealed class SpheneClient() : SyncClient(SyncClientKind.Sphene)
{
    protected override string? GetCharacterKey(object pair) =>
        Reflect.GetString(pair, "Ident") is { Length: > 0 } ident ? ident : null;

    protected override nint GetAddress(object pair) =>
        Reflect.TryCall(pair, "GetPlayerCharacterAddress", out var a) && a is nint address ? address : 0;

    protected override string[] AllowLists => ["UIDsToIgnore"];
}
