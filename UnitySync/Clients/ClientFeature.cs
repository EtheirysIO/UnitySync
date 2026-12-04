namespace UnitySync.Clients;

/// <summary>Something UnitySync does with a client, checked on its own so a client update only switches off what it broke.</summary>
internal enum ClientFeature
{
    Pause,
    SyncshellPause,
    AddRemove,
    Performance,
    PerfDetection,
    AlwaysAllow,
    Reload,
    Notes,
}

internal static class ClientFeatures
{
    public static string Label(this ClientFeature f) => f switch
    {
        ClientFeature.Pause => "pausing people",
        ClientFeature.SyncshellPause => "pausing syncshells",
        ClientFeature.AddRemove => "adding and removing pairs",
        ClientFeature.Performance => "shared performance limits",
        ClientFeature.PerfDetection => "seeing its performance auto-pauses",
        ClientFeature.AlwaysAllow => "always allow",
        ClientFeature.Reload => "reloading a character",
        _ => "notes",
    };
}
