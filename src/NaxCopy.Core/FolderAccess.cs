using Microsoft.Win32.SafeHandles;
using NaxCopy.Core.Native;

namespace NaxCopy.Core;

/// <summary>
/// Whether the current (normally non-elevated) user may create entries in a folder. Asks Windows for exactly that
/// right on the folder, so the answer matches what a copy would get — e.g. no for C:\Program Files, where Explorer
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
        return !handle.IsInvalid;
    }
}
