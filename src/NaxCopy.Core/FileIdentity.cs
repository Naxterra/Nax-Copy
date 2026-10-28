using Microsoft.Win32.SafeHandles;
using NaxCopy.Core.Native;

namespace NaxCopy.Core;

/// <summary>
/// Which file or folder a path really is: the volume serial number plus the 128-bit file ID. Two different paths can
/// lead to the same file (a SUBST drive letter, a junction, a second mount point), and path text alone can't tell.
/// </summary>
public readonly record struct FileIdentity(ulong Volume, ulong IdLow, ulong IdHigh)
{
    /// <summary>The identity of what the path leads to now (links on the way are followed, the last part is not), or null.</summary>
    public static FileIdentity? Of(string path)
    {
        using var handle = Win32.CreateFile(Win32.Extended(Path.GetFullPath(path)), Win32.FileReadAttributes, Win32.ShareAll, 0, Win32.OpenExisting,
            Win32.FlagBackupSemantics | Win32.FlagOpenReparsePoint, 0);
        return handle.IsInvalid ? null : Of(handle);
    }

    /// <summary>Null when the file system gives no usable ID: some network servers report 0 (or all ones, "unknown") for every file, which would make all files "the same".</summary>
    public static unsafe FileIdentity? Of(SafeFileHandle handle)
    {
        Win32.FileIdInformation info;
        return Win32.GetFileInformationByHandleEx(handle, Win32.FileIdInfo, &info, (uint)sizeof(Win32.FileIdInformation))
                && (info.FileIdLow | info.FileIdHigh) != 0 && ~(info.FileIdLow & info.FileIdHigh) != 0
            ? new FileIdentity(info.VolumeSerialNumber, info.FileIdLow, info.FileIdHigh)
            : null;
    }

    /// <summary>True when both paths lead to the very same file or folder.</summary>
    public static bool Same(string a, string b) => Of(a) is { } first && Of(b) is { } second && first == second;

    /// <summary>
    /// The path Windows really uses for an existing item, with SUBST letters, junctions and mount points resolved
    /// (for example C:\data\file for P:\file when P: is a SUBST of C:\data), or null when it can't be resolved.
    /// With <paramref name="volumeGuid"/>, the volume is named \\?\Volume{…}\ so two letters of one volume compare equal.
    /// </summary>
    public static unsafe string? FinalPath(string path, bool volumeGuid = false)
    {
        using var handle = Win32.CreateFile(Win32.Extended(Path.GetFullPath(path)), 0, Win32.ShareAll, 0, Win32.OpenExisting, Win32.FlagBackupSemantics, 0);
        if (handle.IsInvalid)
            return null;
        const int capacity = 32768;
        var buffer = new char[capacity];
        uint length;
        fixed (char* pointer = buffer)
            length = Win32.GetFinalPathNameByHandle(handle, pointer, capacity, volumeGuid ? Win32.VolumeNameGuid : Win32.VolumeNameDos);
        if (length == 0 || length >= capacity)
            return null;
        var text = new string(buffer, 0, (int)length);
        if (volumeGuid)
            return text;
        if (text.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
            return @"\\" + text[8..];
        return text.StartsWith(@"\\?\", StringComparison.Ordinal) ? text[4..] : text;
    }

    /// <summary>
    /// <see cref="FinalPath"/> for a path that may not exist yet: its nearest existing ancestor is resolved and the
    /// rest is appended. Falls back to the full path as written.
    /// </summary>
    public static string ResolvedPath(string path, bool volumeGuid = false)
    {
        var full = Path.GetFullPath(path);
        var existing = full;
        while (!Path.Exists(existing) && Path.GetDirectoryName(existing) is { } parent)
            existing = parent;
        if (FinalPath(existing, volumeGuid) is not { } resolved)
            return full;
        var rest = full.Length > existing.Length ? full[existing.Length..].TrimStart('\\') : "";
        return rest.Length == 0 ? resolved : Path.Join(resolved, rest);
    }
}
