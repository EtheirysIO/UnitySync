using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace UnitySync.Health;

internal enum DriveKind
{
    Unknown,
    Ssd,
    Hdd,
    Network,
    Removable,
}

/// <summary>
/// What kind of drive a folder is on. Windows reports whether a volume "incurs a seek penalty" (spinning platters):
/// no penalty = SSD/NVMe, penalty = HDD. Asking needs no admin rights (the volume is opened with no access). Under Wine,
/// or for odd setups (RAID, some USB enclosures), the answer may be missing: then it's Unknown and nothing is warned.
/// </summary>
internal static class StorageProbe
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DriveKind> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static DriveKind KindOf(string folder)
    {
        string? root;
        try
        {
            root = Path.GetPathRoot(Path.GetFullPath(folder));
        }
        catch
        {
            return DriveKind.Unknown;
        }
        if (string.IsNullOrEmpty(root))
            return DriveKind.Unknown;
        if (root.StartsWith(@"\\", StringComparison.Ordinal))
            return DriveKind.Network; // UNC share
        if (Cache.TryGetValue(root, out var known))
            return known;
        var kind = Probe(root);
        Cache[root] = kind;
        return kind;
    }

    private static DriveKind Probe(string root)
    {
        try
        {
            var drive = new DriveInfo(root);
            switch (drive.DriveType)
            {
                case DriveType.Network:
                    return DriveKind.Network;
                case DriveType.Removable:
                    return DriveKind.Removable;
                case DriveType.Fixed:
                    break;
                default:
                    return DriveKind.Unknown;
            }
            return SeekPenalty(root) switch
            {
                true => DriveKind.Hdd,
                false => DriveKind.Ssd,
                null => DriveKind.Unknown,
            };
        }
        catch
        {
            return DriveKind.Unknown;
        }
    }

    // ---------------------------------------------------------------- IOCTL_STORAGE_QUERY_PROPERTY

    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const int StorageDeviceSeekPenaltyProperty = 7;
    private const int PropertyStandardQuery = 0;
    private const uint FileShareReadWrite = 0x1 | 0x2;
    private const uint OpenExisting = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct StoragePropertyQuery
    {
        public int PropertyId;
        public int QueryType;
        public byte AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceSeekPenaltyDescriptor
    {
        public uint Version;
        public uint Size;
        public byte IncursSeekPenalty;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
                                                     uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint ioControlCode, ref StoragePropertyQuery inBuffer, int inBufferSize,
                                               out DeviceSeekPenaltyDescriptor outBuffer, int outBufferSize, out int bytesReturned,
                                               IntPtr overlapped);

    /// <summary>True for a spinning disk, false for solid state, null when Windows won't say.</summary>
    private static bool? SeekPenalty(string root)
    {
        // "G:\" → "\\.\G:" (the volume itself).
        var volume = @"\\.\" + root.TrimEnd('\\', '/');
        using var handle = CreateFileW(volume, 0, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
            return null;
        var query = new StoragePropertyQuery { PropertyId = StorageDeviceSeekPenaltyProperty, QueryType = PropertyStandardQuery };
        if (!DeviceIoControl(handle, IoctlStorageQueryProperty, ref query, Marshal.SizeOf<StoragePropertyQuery>(),
                             out var result, Marshal.SizeOf<DeviceSeekPenaltyDescriptor>(), out var returned, IntPtr.Zero) ||
            returned < 9) // Version + Size + the flag byte

            return null;
        return result.IncursSeekPenalty != 0;
    }
}
