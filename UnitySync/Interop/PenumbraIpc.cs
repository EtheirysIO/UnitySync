using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dalamud.Plugin.Ipc;

namespace UnitySync.Interop;

/// <summary>
/// The Penumbra IPC calls UnitySync uses (labels from Penumbra.Api; no compile-time dependency). Call on the framework
/// thread; <see cref="ConvertTexture"/> marshals itself there and can be awaited from anywhere.
/// </summary>
internal static class PenumbraIpc
{
    private const int Bc7Tex = 7;       // Penumbra.Api.Enums.TextureType.Bc7Tex
    private const int RedrawNormal = 0; // Penumbra.Api.Enums.RedrawType.Redraw

    private static readonly ICallGateSubscriber<string> ModDirectorySub =
        Plugin.PluginInterface.GetIpcSubscriber<string>("Penumbra.GetModDirectory");
    private static readonly ICallGateSubscriber<ushort[], Dictionary<string, HashSet<string>>?[]> ResourcePathsSub =
        Plugin.PluginInterface.GetIpcSubscriber<ushort[], Dictionary<string, HashSet<string>>?[]>("Penumbra.GetGameObjectResourcePaths.V5");
    private static readonly ICallGateSubscriber<string, string, int, bool, Task> ConvertSub =
        Plugin.PluginInterface.GetIpcSubscriber<string, string, int, bool, Task>("Penumbra.ConvertTextureFile");
    private static readonly ICallGateSubscriber<int, int, object> RedrawSub =
        Plugin.PluginInterface.GetIpcSubscriber<int, int, object>("Penumbra.RedrawObject.V5");

    /// <summary>Penumbra's mod folder, or null when Penumbra isn't available or has none set.</summary>
    public static string? ModDirectory()
    {
        try
        {
            return ModDirectorySub.InvokeFunc() is { Length: > 0 } dir ? dir : null;
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug(ex, "[UnitySync] Penumbra IPC");
            return null;
        }
    }

    /// <summary>The files your own character uses (on-disk path → game paths), or null when Penumbra can't say.</summary>
    public static Dictionary<string, HashSet<string>>? OwnResourcePaths()
    {
        try
        {
            return ResourcePathsSub.InvokeFunc([0])?.FirstOrDefault();
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug(ex, "[UnitySync] Penumbra IPC");
            return null;
        }
    }

    /// <summary>Converts a .tex in place to BC7 with mipmaps. Safe to call off the framework thread.</summary>
    public static Task ConvertTexture(string path) =>
        Plugin.Framework.RunOnFrameworkThread<Task>(() => ConvertSub.InvokeFunc(path, path, Bc7Tex, true)).Unwrap();

    /// <summary>Redraws your own character (shows changed files). Safe to call from any thread.</summary>
    public static void RedrawSelf() => Plugin.Framework.RunOnFrameworkThread(() =>
    {
        try
        {
            RedrawSub.InvokeAction(0, RedrawNormal);
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug(ex, "[UnitySync] Penumbra redraw"); // Penumbra gone: the change shows on the next redraw
        }
    });
}
