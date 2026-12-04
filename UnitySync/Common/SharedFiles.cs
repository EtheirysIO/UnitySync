using System;
using System.Collections.Generic;
using System.IO;

namespace UnitySync.Common;

/// <summary>File access that never gets in the way of the clients or Penumbra, which keep writing while we read.</summary>
internal static class SharedFiles
{
    /// <summary>Opens for reading while others may write, rename or delete it.</summary>
    public static FileStream OpenRead(string path, int bufferSize = 4096, FileOptions options = FileOptions.None) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize, options);

    /// <summary>
    /// Every file below <paramref name="root"/>, skipping dot folders (tools' own data), links, unreadable folders, and
    /// any folder <paramref name="skipFolder"/> rejects.
    /// </summary>
    public static IEnumerable<FileInfo> Walk(string root, Func<DirectoryInfo, bool>? skipFolder = null, string pattern = "*")
    {
        var start = new DirectoryInfo(root);
        if (!start.Exists)
            yield break;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(start);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            DirectoryInfo[] subs;
            FileInfo[] files;
            try
            {
                subs = dir.GetDirectories();
                files = dir.GetFiles(pattern);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var sub in subs)
            {
                if (!sub.Name.StartsWith('.') && (sub.Attributes & FileAttributes.ReparsePoint) == 0 && skipFolder?.Invoke(sub) != true)
                    pending.Push(sub);
            }
            foreach (var file in files)
                yield return file;
        }
    }

    /// <summary>A folder as a full path without a trailing separator (as given when it isn't a valid path).</summary>
    public static string NormalizeFolder(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd('\\', '/');
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.TrimEnd('\\', '/');
        }
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> itself or below it.</summary>
    public static bool IsInside(string path, string folder)
    {
        var p = NormalizeFolder(path);
        var f = NormalizeFolder(folder);
        return p.Equals(f, StringComparison.OrdinalIgnoreCase) ||
               p.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Free bytes on the drive holding this path, or -1 when unknown.</summary>
    public static long FreeSpace(string path)
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return -1;
        }
    }
}
