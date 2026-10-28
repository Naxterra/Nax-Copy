using Microsoft.Win32.SafeHandles;
using NaxCopy.Core.Native;

namespace NaxCopy.Core;

/// <summary>
/// Whether the current (normally non-elevated) user may create entries in a folder. Asks Windows for exactly that
/// right on the folder, so the answer matches what a copy would get: no for C:\Program Files, for example, where Explorer
/// would ask for administrator permission instead.
/// </summary>
public static class FolderAccess
{
    private const uint FileAddFile = 0x0002;
    private const uint FileAddSubdirectory = 0x0004;
    private const uint ShareAll = 0x7;           // read | write | delete
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000; // needed to open a directory

    /// <param name="folder">The destination; if it doesn't exist yet, its nearest existing parent must allow creating folders.</param>
    public static bool CanCreateIn(string folder)
    {
        var current = Path.GetFullPath(folder);
        var rights = FileAddFile | FileAddSubdirectory;
        while (!Directory.Exists(current))
        {
            if (Path.GetDirectoryName(current) is not { } parent)
                return false;
            current = parent;
            rights = FileAddSubdirectory;
        }

        using SafeFileHandle handle = Win32.CreateFile(Win32.Extended(current), rights, ShareAll, 0, OpenExisting, BackupSemantics, 0);
        return !handle.IsInvalid || !IsAccessDenied();
    }

    /// <summary>
    /// Only "access denied" means administrator rights would help. A file that another program has open answers
    /// "sharing violation"; counting that as "needs admin" put a UAC prompt in front of a move of a PDF that the browser
    /// still held (2026-10-22), and the elevated copy then failed on the same lock.
    /// </summary>
    private static bool IsAccessDenied() => System.Runtime.InteropServices.Marshal.GetLastPInvokeError() == 5;

    /// <summary>Whether a file or folder may be deleted (what a move does to its originals).</summary>
    public static bool CanDelete(string path)
    {
        const uint delete = 0x00010000;
        const uint openReparsePoint = 0x00200000;
        using SafeFileHandle handle = Win32.CreateFile(Win32.Extended(Path.GetFullPath(path)), delete, ShareAll, 0, OpenExisting, BackupSemantics | openReparsePoint, 0);
        return !handle.IsInvalid || !IsAccessDenied();
    }

    /// <summary>
    /// A job that only an elevated Nax-Copy can do: the target isn't writable, a move's originals can't be deleted,
    /// or the items of a delete can't be.
    /// </summary>
    public static bool NeedsElevation(CopyRequest request) =>
        request.Mode == CopyMode.Delete
            ? request.Sources.Concat(request.RemoveIfEmpty).Any(static source => Path.Exists(source) && !CanDelete(source))
            : !CanCreateIn(request.Destination)
        || (request.Mode == CopyMode.Move && request.Sources.Any(static source => !CanDelete(source)));
}
