using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using UnitySync.Common;

namespace UnitySync.Health;

/// <summary>Which file on which volume a path is (two hard links to one file share it).</summary>
internal readonly record struct FileId(uint Volume, ulong Index)
{
    public bool SameFile(FileId other) => Volume == other.Volume && Index == other.Index;

    public static FileId? Of(string path)
    {
        try
        {
            using var stream = SharedFiles.OpenRead(path);
            return Of(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The identity, size and last write time of a file, without opening its contents: the handle asks for attributes
    /// only, so it's cheap and antivirus doesn't scan the file for it. Null when it's gone or can't be opened.
    /// </summary>
    public static FileId? Of(string path, out long size, out DateTime writeUtc)
    {
        size = 0;
        writeUtc = default;
        using var handle = NativeFiles.OpenAttributes(path);
        if (handle.IsInvalid || !NativeFiles.GetFileInformationByHandle(handle, out var info))
            return null;
        size = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
        writeUtc = DateTime.FromFileTimeUtc(info.LastWriteTime);
        return new FileId(info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow);
    }

    /// <summary>The identity of an open file.</summary>
    public static FileId? Of(FileStream stream) => Of(stream, out _, out _);

    /// <summary>
    /// The identity, size and last write time of an open file, from the file itself (a folder listing can show a stale
    /// size or time for one of a file's hard links).
    /// </summary>
    public static FileId? Of(FileStream stream, out long size, out DateTime writeUtc)
    {
        size = 0;
        writeUtc = default;
        if (!NativeFiles.GetFileInformationByHandle(stream.SafeFileHandle, out var info))
            return null;
        size = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
        writeUtc = DateTime.FromFileTimeUtc(info.LastWriteTime);
        return new FileId(info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow);
    }
}

/// <summary>The Win32 file calls .NET doesn't wrap: hard links and file identity.</summary>
internal static class NativeFiles
{
    /// <summary>Creates <paramref name="link"/> as another name for the existing file <paramref name="target"/>.</summary>
    public static bool CreateHardLink(string link, string target) => CreateHardLinkW(link, target, IntPtr.Zero);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string newFileName, string existingFileName, IntPtr securityAttributes);

    // FILETIMEs are two 4-byte halves: Pack = 4 keeps the longs from being padded to 8.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    private const uint FileReadAttributes = 0x80;
    private const uint ShareAll = 0x7; // read, write, delete
    private const uint OpenExisting = 3;

    /// <summary>A handle that can read a file's attributes and identity, not its contents. Check IsInvalid.</summary>
    internal static SafeFileHandle OpenAttributes(string path) =>
        CreateFileW(path, FileReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
                                                     uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation info);
}
