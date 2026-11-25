using Microsoft.Win32.SafeHandles;
using NaxCopy.Core.Native;
using System.IO.Enumeration;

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
    private const uint FileDeleteChild = 0x0040;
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
    /// A recycled folder can be deletable through its parent's delete-child right while files inside still retain
    /// protected permissions. Check the contents before handing the whole job to the non-elevated delete engine.
    /// Junctions and directory links are inspected only as entries, never followed.
    /// </summary>
    private static bool DeleteNeedsElevation(string source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!CanDelete(source))
            return true;
        var pending = new Stack<(string Path, FileAttributes? Attributes)>();
        pending.Push((source, null));
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false };
        var count = 0;
        while (pending.TryPop(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = current.Path;
            try
            {
                var attributes = current.Attributes ?? File.GetAttributes(Win32.Extended(folder));
                if ((attributes & FileAttributes.Directory) == 0 || IsDirectoryLink(folder, attributes))
                    continue;

                // On ordinary writable trees this avoids opening every file just to check its DELETE permission.
                // A folder's delete-child right already permits deleting its immediate children.
                using var handle = Win32.CreateFile(Win32.Extended(folder), FileDeleteChild | Win32.FileListDirectory,
                    ShareAll, 0, OpenExisting, BackupSemantics | Win32.FlagOpenReparsePoint, 0);
                var canDeleteChildren = !handle.IsInvalid;
                var entries = new FileSystemEnumerable<(string Path, FileAttributes Attributes)>(folder,
                    static (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.Attributes), options);
                if (canDeleteChildren)
                    entries.ShouldIncludePredicate = static (ref FileSystemEntry entry) => entry.IsDirectory;
                foreach (var entry in entries)
                {
                    if ((++count & 4095) == 0)
                        cancellationToken.ThrowIfCancellationRequested();
                    if (!canDeleteChildren && !CanDelete(entry.Path))
                        return true;
                    if ((entry.Attributes & FileAttributes.Directory) != 0 && !IsDirectoryLink(entry.Path, entry.Attributes))
                        pending.Push((entry.Path, entry.Attributes));
                }
            }
            catch (UnauthorizedAccessException)
            {
                return true;
            }
            catch (IOException ex)
            {
                if ((ex.HResult & 0xFFFF) == Win32.ErrorAccessDenied)
                    return true;
                // Gone, locked or unavailable: administrator rights do not resolve these; the job reports them.
            }
        }
        return false;
    }

    private static bool IsDirectoryLink(string path, FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReparsePoint) == 0)
            return false;
        try
        {
            return new DirectoryInfo(path).LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true; // An unreadable link is never traversed, as in the delete engine.
        }
    }

    /// <summary>
    /// A job that only an elevated Nax-Copy can do: the target isn't writable, a move's originals can't be deleted,
    /// or the items of a delete can't be.
    /// </summary>
    public static bool NeedsElevation(CopyRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Mode == CopyMode.Delete)
        {
            return request.Sources.Any(source => DeleteNeedsElevation(source, cancellationToken))
                || request.RemoveIfEmpty.Any(static folder => Path.Exists(folder) && !CanDelete(folder));
        }
        if (!CanCreateIn(request.Destination))
            return true;
        if (request.Mode != CopyMode.Move)
            return false;

        var destinationAncestor = ExistingAncestor(request.Destination);
        var sources = request.RetrySources.Count > 0 ? request.RetrySources : request.Sources;
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PathNames.IsDriveRelative(source))
                continue;
            var fullSource = Path.GetFullPath(source);
            var target = request.ContentsOnly && Directory.Exists(fullSource)
                ? request.Destination
                : Path.Combine(request.Destination, CopyPlanner.ItemName(fullSource));
            if (VolumeProbe.SameVolume(fullSource, destinationAncestor) && !Directory.Exists(target))
            {
                if (!CanDelete(fullSource))
                    return true;
            }
            else if (DeleteNeedsElevation(fullSource, cancellationToken))
            {
                return true;
            }
        }
        return false;
    }

    private static string ExistingAncestor(string path)
    {
        var current = Path.GetFullPath(path);
        while (!Directory.Exists(current) && Path.GetDirectoryName(current) is { } parent)
            current = parent;
        return current;
    }
}
