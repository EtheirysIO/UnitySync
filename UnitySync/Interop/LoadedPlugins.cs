using System;
using System.Reflection;
using Dalamud.Plugin;

namespace UnitySync.Interop;

/// <summary>
/// Finds another plugin's live instance through Dalamud's internal plugin manager
/// (<c>Service&lt;PluginManager&gt;.Get().InstalledPlugins</c>, then <c>LocalPlugin.instance</c>). This is the only
/// way to reach the sync clients' services: none of them expose pairs or pausing over IPC.
/// </summary>
internal static class LoadedPlugins
{
    private static object? pluginManager;
    private static string? lastError;

    // The plugin manager is a Dalamud singleton: if it can't be reached once, it won't be later. Try once, log once.
    private static bool failed;

    /// <summary>Why the plugin manager couldn't be reached, if it couldn't.</summary>
    public static string? Error => lastError;

    /// <summary>The loaded instance of the plugin with this internal name, or null when it isn't installed or loaded.</summary>
    public static object? FindInstance(string internalName)
    {
        var manager = GetPluginManager();
        if (manager == null)
            return null;
        foreach (var local in Reflect.Values(Reflect.Get(manager, "InstalledPlugins")))
        {
            if (!string.Equals(Reflect.GetString(local, "InternalName"), internalName, StringComparison.Ordinal))
                continue;
            if (!Reflect.GetBool(local, "IsLoaded"))
                continue;
            return Reflect.Get(local, "instance");
        }
        return null;
    }

    private static object? GetPluginManager()
    {
        if (pluginManager != null || failed)
            return pluginManager;
        try
        {
            var dalamud = typeof(IDalamudPluginInterface).Assembly;
            var managerType = dalamud.GetType("Dalamud.Plugin.Internal.PluginManager", throwOnError: true)!;
            var serviceType = dalamud.GetType("Dalamud.Service`1", throwOnError: true)!.MakeGenericType(managerType);
            var get = serviceType.GetMethod("Get", BindingFlags.Public | BindingFlags.Static)
                      ?? throw new MissingMethodException(serviceType.FullName, "Get");
            pluginManager = get.Invoke(null, null);
            lastError = null;
        }
        catch (Exception ex)
        {
            failed = true;
            lastError = $"Dalamud's plugin manager couldn't be reached: {ex.GetBaseException().Message}";
            Plugin.Log.Error(ex, "[UnitySync] Couldn't reach Dalamud's PluginManager");
        }
        return pluginManager;
    }

    /// <summary>True when Dalamud lists the plugin as installed (loaded or not), through the public API.</summary>
    public static (bool Installed, bool Loaded, Version? Version) Status(IDalamudPluginInterface pi, string internalName)
    {
        foreach (var p in pi.InstalledPlugins)
        {
            if (string.Equals(p.InternalName, internalName, StringComparison.Ordinal))
                return (true, p.IsLoaded, p.Version);
        }
        return (false, false, null);
    }
}
