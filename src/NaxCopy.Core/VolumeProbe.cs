using System.Runtime.InteropServices;
using NaxCopy.Core.Native;

namespace NaxCopy.Core;

public enum MediaKind { Unknown, Ssd, Hdd }

/// <summary>What the copy engine needs to know about the volume a path lives on.</summary>
public sealed record VolumeMedia(string Root, string? VolumeId, MediaKind Kind, bool IsUsb, IReadOnlyList<uint> Disks)
{
    public bool SharesDiskWith(VolumeMedia other) =>
        (VolumeId is not null && string.Equals(VolumeId, other.VolumeId, StringComparison.OrdinalIgnoreCase)) || Disks.Intersect(other.Disks).Any();
}

public static unsafe class VolumeProbe
{
    public static string GetVolumeRoot(string path)
    {
        var full = Path.GetFullPath(path);
        var extended = Win32.Extended(full);
        var capacity = Math.Max(1024, extended.Length + 2);
        var buffer = capacity <= 2048 ? stackalloc char[capacity] : new char[capacity];
        fixed (char* pointer = buffer)
        {
            if (!Win32.GetVolumePathName(extended, pointer, (uint)capacity))
                return Path.GetPathRoot(full) ?? path;
            var root = new string(pointer);
            return root.Length >= 7 && root.StartsWith(@"\\?\", StringComparison.Ordinal) && root[5] == ':' ? root[4..] : root;
        }
    }

    /// <summary>Stable \\?\Volume{GUID}\ name of the volume, so two drive letters or mount points of one volume compare equal.</summary>
    public static string? GetVolumeId(string root)
    {
        var buffer = stackalloc char[64];
        return Win32.GetVolumeNameForVolumeMountPoint(root, buffer, 64) ? new string(buffer) : null;
    }

    /// <summary>
    /// Whether both paths are on one volume. Drive letters and mount points are compared by volume GUID, and SUBST
    /// letters and junctions are resolved to where they really lead (a SUBST P: of C:\data is on C:'s volume).
    /// </summary>
    public static bool SameVolume(string a, string b)
    {
        var rootA = GetVolumeRoot(a);
        var rootB = GetVolumeRoot(b);
        if (string.Equals(rootA, rootB, StringComparison.OrdinalIgnoreCase))
            return true;
        var idA = GetVolumeId(rootA);
        if (idA is not null && string.Equals(idA, GetVolumeId(rootB), StringComparison.OrdinalIgnoreCase))
            return true;
        return VolumeOfResolved(a) is { } resolvedA && string.Equals(resolvedA, VolumeOfResolved(b), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The \\?\Volume{…}\ a path really lies on after SUBST letters and links are resolved, or null.</summary>
    private static string? VolumeOfResolved(string path)
    {
        var resolved = FileIdentity.ResolvedPath(path, volumeGuid: true);
        if (!resolved.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
            return null;
        var end = resolved.IndexOf("}\\", StringComparison.Ordinal);
        return end < 0 ? null : resolved[..(end + 2)];
    }

    public static long? GetFreeBytes(string path) =>
        Win32.GetDiskFreeSpaceEx(GetVolumeRoot(path), out var free, out _, out _) ? (long)free : null;

    public static VolumeMedia Probe(string path)
    {
        var root = GetVolumeRoot(path);
        var id = GetVolumeId(root);
        if (id is null)
            return new VolumeMedia(root, null, MediaKind.Unknown, false, []);

        // CreateFile wants the volume device without the trailing backslash; zero access is enough for these queries.
        using var volume = Win32.CreateFile(id.TrimEnd('\\'), 0, 3 /* read|write share */, 0, 3 /* OPEN_EXISTING */, 0, 0);
        if (volume.IsInvalid)
            return new VolumeMedia(root, id, MediaKind.Unknown, false, []);

        var kind = MediaKind.Unknown;
        var query = new Win32.StoragePropertyQuery { PropertyId = 7 };
        Win32.DeviceSeekPenaltyDescriptor seek;
        if (Win32.DeviceIoControl(volume, Win32.IoctlStorageQueryProperty, &query, (uint)sizeof(Win32.StoragePropertyQuery),
                &seek, (uint)sizeof(Win32.DeviceSeekPenaltyDescriptor), out var returned, 0) && returned >= 9)
            kind = seek.IncursSeekPenalty != 0 ? MediaKind.Hdd : MediaKind.Ssd;

        var isUsb = false;
        query = new Win32.StoragePropertyQuery { PropertyId = 0 };
        var descriptor = stackalloc byte[1024];
        if (Win32.DeviceIoControl(volume, Win32.IoctlStorageQueryProperty, &query, (uint)sizeof(Win32.StoragePropertyQuery),
                descriptor, 1024, out returned, 0) && returned >= sizeof(Win32.StorageDeviceDescriptorHeader))
            isUsb = ((Win32.StorageDeviceDescriptorHeader*)descriptor)->BusType == 7;

        var disks = new List<uint>();
        const int extentsBufferSize = 8 + 24 * 16;
        var extents = stackalloc byte[extentsBufferSize];
        if (Win32.DeviceIoControl(volume, Win32.IoctlVolumeGetVolumeDiskExtents, null, 0, extents, extentsBufferSize, out _, 0))
        {
            var count = *(uint*)extents;
            var first = (Win32.DiskExtent*)(extents + 8);
            for (var i = 0; i < Math.Min(count, 16u); i++)
                disks.Add(first[i].DiskNumber);
        }

        return new VolumeMedia(root, id, kind, isUsb, disks);
    }
}

/// <summary>How many files are copied at once. Small files are latency-bound and gain from parallelism; large files are throughput-bound.</summary>
public sealed record CopyTuning(int SmallFileWorkers, int LargeFileWorkers, long LargeFileThreshold, bool LargeFilesAfterSmall)
{
    public const long DefaultLargeFileThreshold = 16L * 1024 * 1024;

    public static CopyTuning For(VolumeMedia source, VolumeMedia destination)
    {
        // Measured 2026-09-27, 20,000 files of 1-32 KB: NVMe -> SSD array 780 files/s at 1 worker, 2,600 at 16 (robocopy /MT:16 2,726);
        // NVMe -> USB HDD 331 at 1, 656 at 8, 736 at 16. Small-file writes gain from parallelism even on a spinning disk
        // (write-back cache). Reads from an HDD, measured 2026-10-17 with a cold cache (standby list purged before each
        // run), 20,000 files of 1-32 KB, USB HDD -> NVMe: 1 worker 579-634 files/s, 2: 915-1,103, 4: 1,463-1,585,
        // 8: 1,710-1,822, 16: 1,566-1,804. Eight is the best for reading too. Large files stay sequential so heads don't thrash.
        if (source.Kind == MediaKind.Hdd || destination.Kind == MediaKind.Hdd)
            return new CopyTuning(8, 1, DefaultLargeFileThreshold, LargeFilesAfterSmall: true);
        return new CopyTuning(16, 2, DefaultLargeFileThreshold, LargeFilesAfterSmall: false);
    }
}
