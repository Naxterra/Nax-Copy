using System.ComponentModel;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using NaxCopy.Core.Native;

namespace NaxCopy.Core;

/// <summary>
/// Permanent delete: what Explorer hands over for Shift+Del and for folders too big for the Recycle Bin.
/// Plans first (one enumeration pass; junctions and symbolic links are removed themselves, never followed), then deletes
/// all files on parallel workers and the folders level by level, deepest first. Each delete is one open with DELETE
/// access and a POSIX delete that ignores the read-only attribute.
/// Progress counts items (files and folders): a delete costs the same per item whatever the size.
/// </summary>
public sealed unsafe partial class CopyJob
{
    private readonly List<string> _notes = [];

    private readonly record struct DeleteEntry(string Path, long Size, FileAttributes Attributes)
    {
        public bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;

        /// <summary>A real folder whose contents go first; a junction or directory link is deleted like a file.</summary>
        public bool IsContainer => IsDirectory && (Attributes & FileAttributes.ReparsePoint) == 0;
    }

    /// <summary>Total size of the files a delete removes, known after planning.</summary>
    public long DeleteBytes { get; private set; }

    private void RunDelete(CancellationToken cancellationToken)
    {
        var request = Request!;
        var files = new List<DeleteEntry>();
        var folders = new List<DeleteEntry>();
        foreach (var source in request.Sources)
            CollectForDelete(source, files, folders, cancellationToken);

        Progress.TotalFiles = files.Count + folders.Count;
        DeleteBytes = files.Sum(static f => f.Size);
        Progress.State = IsPaused ? JobState.Paused : JobState.Running;

        var workers = Options.Tuning?.SmallFileWorkers ?? DeleteWorkers(request.Sources[0]);
        Progress.Copying.Enter(); // the rate of a delete is measured against the time spent deleting
        try
        {
            RunDeleteWorkers(files, workers);
            // All subfolders of a folder are on deeper levels, so the folders of one level can go at the same time.
            foreach (var level in folders.GroupBy(static f => Depth(f.Path)).OrderByDescending(static g => g.Key))
            {
                if (cancellationToken.IsCancellationRequested)
                    return;
                RunDeleteWorkers([.. level], workers);
            }
        }
        finally
        {
            Progress.Copying.Exit();
        }

        if (cancellationToken.IsCancellationRequested)
            return;
        if (request.Destination.Length > 0)
            RemoveFolderLeftByExplorer(request.Destination, cancellationToken);

        // A retry's parent folders: removed only if nothing is left in them. Something still there failed again and
        // is listed already, or isn't part of this delete.
        foreach (var folder in request.RemoveIfEmpty.OrderByDescending(Depth))
        {
            if (!Directory.Exists(folder) || Directory.EnumerateFileSystemEntries(folder).Any())
                continue;
            var code = DeleteOnce(new DeleteEntry(Path.GetFullPath(folder), 0, FileAttributes.Directory));
            if (code is not (0 or Win32.ErrorFileNotFound or Win32.ErrorPathNotFound))
                AddFailure(new ItemFailure(folder, "", new Win32Exception(code).Message, code, Detail: ItemFailure.SystemText(code)));
        }

        // Recycle Bin items: once the content ($R…) is gone, its record ($I…) goes too, or it stays as an orphan.
        foreach (var source in request.Sources.Concat(request.RemoveIfEmpty))
        {
            if (RecycleBinRecord(source) is { } record && !Path.Exists(source) && File.Exists(record))
            {
                var code = DeleteOnce(new DeleteEntry(record, 0, FileAttributes.Normal));
                if (code is not (0 or Win32.ErrorFileNotFound))
                    AddFailure(new ItemFailure(record, "", $"Could not remove the Recycle Bin record: {new Win32Exception(code).Message}", code,
                        Kind: FailureKind.BinRecordLeft, Detail: ItemFailure.SystemText(code)));
            }
        }
    }

    /// <summary>X:\$RECYCLE.BIN\&lt;SID&gt;\$Ixxxxxx for the content folder X:\$RECYCLE.BIN\&lt;SID&gt;\$Rxxxxxx, else null.</summary>
    public static string? RecycleBinRecord(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\'));
        var parent = Path.GetDirectoryName(path.TrimEnd('\\'));
        if (!name.StartsWith("$R", StringComparison.OrdinalIgnoreCase) || parent is null
            || !string.Equals(Path.GetFileName(Path.GetDirectoryName(parent)), "$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase))
            return null;
        return Path.Combine(parent, "$I" + name[2..]);
    }

    /// <summary>
    /// Measured 2026-10-02 on D: SSD, 10,000 files of 1-32 KB created by another program, Bitdefender active: Explorer's
    /// engine 2,000-2,400 items/s; an unsigned program 370-450 whatever the worker count, because Bitdefender checks
    /// every file it opens for deletion, one at a time for the whole PC. Excluded as a process, Nax-Copy.exe deleted
    /// 10,000 originals of a move in no measurable extra time. Spinning disks are not measured yet.
    /// </summary>
    private static int DeleteWorkers(string path)
    {
        try
        {
            return VolumeProbe.Probe(path).Kind == MediaKind.Hdd ? 8 : 16;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return 8;
        }
    }

    private void CollectForDelete(string source, List<DeleteEntry> files, List<DeleteEntry> folders, CancellationToken cancellationToken)
    {
        Progress.CurrentFile = source;
        string full;
        FileAttributes attributes;
        try
        {
            full = Path.GetFullPath(source);
            if (string.Equals(Path.GetPathRoot(full)?.TrimEnd('\\'), full.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                AddFailure(new ItemFailure(source, "", "A drive's root folder is never deleted.", Win32.ErrorAccessDenied, Kind: FailureKind.DriveRoot));
                return;
            }
            attributes = File.GetAttributes(full);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return; // already gone
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            AddFailure(new ItemFailure(source, "", ex.Message, ex.HResult & 0xFFFF, Detail: ItemFailure.SystemText(ex)));
            return;
        }

        var root = new DeleteEntry(full, (attributes & FileAttributes.Directory) == 0 ? new FileInfo(full).Length : 0, attributes);
        if (!root.IsContainer)
        {
            files.Add(root);
            return;
        }
        folders.Add(root);

        // One folder at a time, so a folder that can't be read is reported as itself ("access denied") instead of
        // being skipped silently and showing up later as its parent's "directory not empty".
        var options = new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0, IgnoreInaccessible = false };
        var pending = new Stack<string>();
        pending.Push(full);
        var count = 0;
        while (pending.Count > 0)
        {
            var folder = pending.Pop();
            try
            {
                foreach (var entry in new FileSystemEnumerable<DeleteEntry>(folder,
                             static (ref FileSystemEntry e) => new DeleteEntry(e.ToFullPath(), e.IsDirectory ? 0 : e.Length, e.Attributes), options))
                {
                    if ((++count & 4095) == 0)
                        cancellationToken.ThrowIfCancellationRequested();
                    if (entry.IsContainer)
                    {
                        folders.Add(entry);
                        pending.Push(entry.Path); // junctions and links are deleted themselves, never followed
                    }
                    else
                    {
                        files.Add(entry);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AddFailure(new ItemFailure(folder, "", ex.Message, ex is UnauthorizedAccessException ? Win32.ErrorAccessDenied : ex.HResult & 0xFFFF,
                    Detail: ex is UnauthorizedAccessException ? ItemFailure.SystemText(Win32.ErrorAccessDenied) : ItemFailure.SystemText(ex)));
            }
        }
    }

    private static int Depth(string path) => path.AsSpan().Count('\\');

    /// <summary>
    /// Items a worker takes at once. The list is in enumeration order, so a chunk is (mostly) one folder: the workers
    /// spread over different folders instead of all queuing on one folder's lock. Measured on 10,000 files: 16 workers
    /// taking single items interleaved 890 items/s, contiguous ranges 2,400.
    /// </summary>
    private const int DeleteChunk = 32;

    private void RunDeleteWorkers(List<DeleteEntry> list, int workers)
    {
        if (list.Count == 0)
            return;
        var next = 0;
        var threads = new List<Thread>();
        for (var t = 0; t < Math.Clamp(workers, 1, (list.Count + DeleteChunk - 1) / DeleteChunk); t++)
        {
            var thread = new Thread(() =>
            {
                while (!_cancellation.IsCancellationRequested)
                {
                    var start = Interlocked.Add(ref next, DeleteChunk) - DeleteChunk;
                    if (start >= list.Count)
                        return;
                    for (var index = start; index < Math.Min(start + DeleteChunk, list.Count); index++)
                    {
                        try
                        {
                            _running.Wait(_cancellation);
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }
                        try
                        {
                            DeleteItem(list[index]);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // Anything unexpected fails this item only; a worker thread must never take the process down.
                            _failures.Enqueue(new ItemFailure(list[index].Path, "", ex.Message, ex.HResult & 0xFFFF, Detail: ItemFailure.SystemText(ex)));
                            Interlocked.Increment(ref Progress.FilesFailed);
                            Interlocked.Increment(ref Progress.FilesDone);
                        }
                    }
                }
            }) { IsBackground = true, Name = "NaxCopy delete worker" };
            threads.Add(thread);
            thread.Start();
        }
        foreach (var thread in threads)
            thread.Join();
    }

    private void DeleteItem(DeleteEntry entry)
    {
        Progress.CurrentFile = entry.Path;
        var attempt = 0;
        int code;
        while ((code = DeleteOnce(entry)) is Win32.ErrorSharingViolation or Win32.ErrorLockViolation && attempt++ < Options.Retries)
            Thread.Sleep(Options.RetryDelay);

        Interlocked.Increment(ref Progress.FilesDone);
        if (code is 0 or Win32.ErrorFileNotFound or Win32.ErrorPathNotFound)
        {
            Interlocked.Increment(ref Progress.FilesCopied);
            Interlocked.Add(ref Progress.BytesCopied, entry.Size);
            return;
        }
        // A folder that kept an item which couldn't be deleted (or couldn't be read itself): that is the error already listed.
        if (code == Win32.ErrorDirNotEmpty && _failures.Any(f => IsInsideFolder(f.Source, entry.Path) || string.Equals(f.Source, entry.Path, StringComparison.OrdinalIgnoreCase)))
            return;
        _failures.Enqueue(new ItemFailure(entry.Path, "", new Win32Exception(code).Message, code, Detail: ItemFailure.SystemText(code)));
        Interlocked.Increment(ref Progress.FilesFailed);
    }

    private static bool IsInsideFolder(string path, string folder) =>
        path.Length > folder.Length + 1 && path[folder.Length] == '\\' && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase);

    /// <summary>0 or a Win32 error code.</summary>
    private static int DeleteOnce(DeleteEntry entry)
    {
        const uint delete = 0x00010000;
        const uint shareAll = 0x7;
        const uint openExisting = 3;
        const uint backupSemantics = 0x02000000;  // needed to open a folder
        const uint openReparsePoint = 0x00200000; // the link itself, not what it points to

        var path = Win32.Extended(entry.Path);
        using (var handle = Win32.CreateFile(path, delete, shareAll, 0, openExisting, openReparsePoint | (entry.IsDirectory ? backupSemantics : 0), 0))
        {
            if (handle.IsInvalid)
                return Marshal.GetLastPInvokeError();
            var flags = Win32.FileDispositionDelete | Win32.FileDispositionPosixSemantics | Win32.FileDispositionIgnoreReadOnlyAttribute;
            if (Win32.SetFileInformationByHandle(handle, Win32.FileDispositionInfoEx, &flags, sizeof(uint)))
                return 0;
            var error = Marshal.GetLastPInvokeError();
            if (error is not (Win32.ErrorInvalidParameter or Win32.ErrorNotSupported or Win32.ErrorInvalidFunction))
                return error;
        }

        // File systems without the extended form (FAT32, exFAT): clear read-only, then the classic call.
        Win32.SetFileAttributes(path, (uint)FileAttributes.Normal);
        var deleted = entry.IsDirectory ? Win32.RemoveDirectory(path) : Win32.DeleteFile(path);
        return deleted ? 0 : Marshal.GetLastPInvokeError();
    }

    /// <summary>
    /// A folder too big for the Recycle Bin: Explorer deletes its loose files itself and hands over the subfolders, so
    /// the folder is left behind, empty once both are done. Only an empty folder is removed.
    /// </summary>
    /// <remarks>
    /// Explorer may still be deleting the folder's own files, for minutes with many of them. Nax-Copy waits as long as
    /// the folder keeps changing; once nothing has changed for <see cref="CopyOptions.ExplorerIdleTimeout"/> while it
    /// still has content (Explorer was cancelled, or a file is in use), the folder is reported as left over, so the job
    /// doesn't look complete. Retrying it deletes the folder with what is left in it.
    /// </remarks>
    private void RemoveFolderLeftByExplorer(string folder, CancellationToken cancellationToken)
    {
        var entry = new DeleteEntry(Path.GetFullPath(folder), 0, FileAttributes.Directory);
        var lastCount = -1;
        var lastChange = System.Diagnostics.Stopwatch.StartNew();
        while (!cancellationToken.IsCancellationRequested)
        {
            if (!Directory.Exists(entry.Path))
                return;
            var code = DeleteOnce(entry);
            if (code is 0 or Win32.ErrorFileNotFound or Win32.ErrorPathNotFound)
                return;
            if (code != Win32.ErrorDirNotEmpty)
            {
                AddFailure(new ItemFailure(entry.Path, "", new Win32Exception(code).Message, code, Detail: ItemFailure.SystemText(code)));
                return;
            }
            int left;
            try
            {
                // Explorer deletes the folder's own files (Nax-Copy's subfolders are done by now): counting them shows its progress.
                left = Directory.EnumerateFileSystemEntries(entry.Path, "*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true }).Count();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                left = lastCount;
            }
            if (left != lastCount)
            {
                lastCount = left;
                lastChange.Restart();
            }
            else if (lastChange.Elapsed >= Options.ExplorerIdleTimeout)
            {
                AddFailure(new ItemFailure(entry.Path, "", $"The folder was left in place: it still contains {left:N0} item(s) that Explorer didn't delete.", Win32.ErrorDirNotEmpty,
                    Kind: FailureKind.FolderLeftByExplorer, Detail: left.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                return;
            }
            Thread.Sleep(500);
        }
    }
}
