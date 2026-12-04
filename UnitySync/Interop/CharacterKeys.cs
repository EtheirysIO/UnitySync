using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;

namespace UnitySync.Interop;

/// <summary>
/// The character key that ties one person together across clients: SHA-256 of the content id's decimal string,
/// upper-case hex (what PlayerSync calls HashedCID and Lightless Ident). Framework thread only (object table).
/// </summary>
internal static class CharacterKeys
{
    private const int CacheLimit = 5000;
    private static readonly Dictionary<ulong, string> Cache = new();

    /// <summary>The key for a content id (cached: hashing every character every second adds up).</summary>
    public static string Of(ulong contentId)
    {
        if (Cache.TryGetValue(contentId, out var key))
            return key;
        if (Cache.Count > CacheLimit)
            Cache.Clear();
        return Cache[contentId] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(contentId.ToString())));
    }

    /// <summary>The content id of a player character object (0 for anything else).</summary>
    public static unsafe ulong ContentId(IGameObject obj) =>
        obj is IPlayerCharacter && obj.Address != 0
            ? ((FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)obj.Address)->ContentId
            : 0;

    /// <summary>The content id of the player character at this address in the object table (0 if there's none).</summary>
    public static ulong ContentIdAt(nint address)
    {
        if (address == 0)
            return 0;
        foreach (var obj in Plugin.Objects)
        {
            if (obj.Address == address)
                return ContentId(obj);
        }
        return 0;
    }

    /// <summary>The keys of every other player in the object table.</summary>
    public static HashSet<string> Nearby()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var self = Plugin.Objects.LocalPlayer?.Address ?? 0;
        foreach (var obj in Plugin.Objects)
        {
            if (obj.Address != self && ContentId(obj) is var cid and not 0)
                keys.Add(Of(cid));
        }
        return keys;
    }
}
