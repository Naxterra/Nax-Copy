using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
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

    /// <param name="CloudFolder">A folder with a reparse point that isn't a link (OneDrive and other cloud placeholders).</param>
    private readonly record struct DeleteEntry(string Path, long Size, FileAttributes Attributes, bool CloudFolder = false)
    {
        public bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;

        /// <summary>
        /// A real folder whose contents go first. A junction or directory link is deleted like a file; a cloud folder
        /// is a real folder (it used to count as a link, wasn't entered, and failed with "not empty").
        /// </summary>
        public bool IsContainer => IsDirectory && ((Attributes & FileAttributes.ReparsePoint) == 0 || CloudFolder);

        public static DeleteEntry Of(string path, long size, FileAttributes attributes) =>
            new(path, size, attributes, (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == (FileAttributes.Directory | FileAttributes.ReparsePoint)
                && !IsLink(path));

        /// <summary>A reparse point whose data can't be read counts as a link: it is removed itself, never entered.</summary>
        public static bool IsLink(string path)
        {
            try
            {
                return new DirectoryInfo(path).LinkTarget is not null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// Every folder of the delete as it was when it was planned. Files and subfolders are deleted relative to a handle
    /// of their parent folder, opened and checked against this identity, so a folder replaced by a junction after
    /// planning can't redirect the delete outside the selection (review 2026-10-27: it deleted an outside folder's files).
    /// </summary>
    private readonly Dictionary<string, FileIdentity> _plannedFolders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Folders of the delete whose identity couldn't be read (a file system without file IDs, such as FAT on a USB
    /// stick). Their content is deleted by path, but only while neither they nor an unidentified folder above them has
    /// become a link.
    /// </summary>
    private readonly HashSet<string> _unidentifiedFolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _changedFolders = new(StringComparer.OrdinalIgnoreCase);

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

        var workers = Options.Tuning?.SmallFileWorkers ?? (request.Sources.Count > 0 ? DeleteWorkers(request.Sources[0]) : 1);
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
            if (!Directory.Exists(folder))
                continue;
            if (Directory.EnumerateFileSystemEntries(folder).Any())
            {
                // Kept for content that no failure of this run explains (added since the first delete): say so, or
                // the retry looked complete while the folder stayed (review 2026-10-28).
                if (!_failures.Any(f => IsInsideFolder(f.Source, folder) || string.Equals(f.Source, folder, StringComparison.OrdinalIgnoreCase)))
                    AddFailure(new ItemFailure(folder, "", new Win32Exception(Win32.ErrorDirNotEmpty).Message, Win32.ErrorDirNotEmpty,
                        Detail: ItemFailure.SystemText(Win32.ErrorDirNotEmpty)));
                continue;
            }
            var code = DeleteOnce(new DeleteEntry(Path.GetFullPath(folder), 0, FileAttributes.Directory));
            if (code is not (0 or Win32.ErrorFileNotFound or Win32.ErrorPathNotFound))
                AddFailure(new ItemFailure(folder, "", new Win32Exception(code).Message, code, Detail: ItemFailure.SystemText(code)));
        }

        // Recycle Bin items: once the content ($R…) is gone, its record ($I…) goes too, or it stays as an orphan.
        var touchedRecycleBin = false;
        foreach (var source in request.Sources.Concat(request.RemoveIfEmpty))
        {
            if (IsRecycleBinPath(source))
                touchedRecycleBin = true;
            if (RecycleBinRecord(source) is { } record && !Path.Exists(source) && File.Exists(record))
            {
                var code = DeleteOnce(new DeleteEntry(record, 0, FileAttributes.Normal));
                if (code is not (0 or Win32.ErrorFileNotFound))
                    AddFailure(new ItemFailure(record, "", $"Could not remove the Recycle Bin record: {new Win32Exception(code).Message}", code,
                        Kind: FailureKind.BinRecordLeft, Detail: ItemFailure.SystemText(code)));
            }
        }
        if (touchedRecycleBin)
            RefreshRecycleBinIcon();
    }

    public static void RefreshRecycleBinIcon()
    {
        try
        {
            _ = Win32.SHUpdateRecycleBinIcon();
        }
        catch (Exception ex) when (ex is SEHException or ExternalException)
        {
            // Shell icon refresh is best-effort.
        }
    }

    private static bool IsVolumeRecycleBinFolder(string? bin)
    {
        if (bin is null || !string.Equals(Path.GetFileName(bin), "$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase))
            return false;
        // Only the real Recycle Bin, at the root of its volume: a copy of a bin folder elsewhere (a backup) has files
        // with the same names, and deleting one item there must not take the $I file next to it (review 2026-10-28).
        try
        {
            var binParent = Path.GetDirectoryName(bin)?.TrimEnd('\\');
            if (string.Equals(Path.GetPathRoot(bin)?.TrimEnd('\\'), binParent, StringComparison.OrdinalIgnoreCase))
                return true;
            return string.Equals(VolumeProbe.GetVolumeRoot(bin).TrimEnd('\\'), binParent, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>True when <paramref name="path"/> is a $R or $I entry directly inside a volume's Recycle Bin SID folder.</summary>
    public static bool IsRecycleBinPath(string path)
    {
        var trimmed = path.TrimEnd('\\');
        var name = Path.GetFileName(trimmed);
        if (name.Length <= 2 || (!name.StartsWith("$R", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("$I", StringComparison.OrdinalIgnoreCase)))
            return false;
        var parent = Path.GetDirectoryName(trimmed);
        var bin = parent is null ? null : Path.GetDirectoryName(parent);
        return IsVolumeRecycleBinFolder(bin);
    }

    /// <summary>X:\$RECYCLE.BIN\&lt;SID&gt;\$Ixxxxxx for the content entry X:\$RECYCLE.BIN\&lt;SID&gt;\$Rxxxxxx, else null.</summary>
    public static string? RecycleBinRecord(string path)
    {
        var trimmed = path.TrimEnd('\\');
        var name = Path.GetFileName(trimmed);
        var parent = Path.GetDirectoryName(trimmed);
        var bin = parent is null ? null : Path.GetDirectoryName(parent);
        if (name.Length <= 2 || !name.StartsWith("$R", StringComparison.OrdinalIgnoreCase) || !IsVolumeRecycleBinFolder(bin))
            return null;
        return Path.Combine(parent!, "$I" + name[2..]);
    }

    /// <summary>
    /// Collects all direct $R content items (both files and folders) and orphan $I records in the user's Recycle Bin
    /// folders across ready fixed/removable drives (or <paramref name="roots"/> for tests). Never follows junctions on
    /// $RECYCLE.BIN or the SID folder itself.
    /// </summary>
    public static List<string> CollectRecycleBinItems(string? userSid = null, IEnumerable<string>? roots = null)
    {
        var sid = string.IsNullOrEmpty(userSid) ? WindowsIdentity.GetCurrent().User?.Value : userSid;
        if (string.IsNullOrEmpty(sid))
            return [];

        var rootList = roots ?? DriveInfo.GetDrives()
            .Where(static d => d.DriveType is DriveType.Fixed or DriveType.Removable && d.IsReady)
            .Select(static d => d.RootDirectory.FullName);

        var result = new List<string>();
        var enumerationOptions = new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0, IgnoreInaccessible = true };
        foreach (var rawRoot in rootList)
        {
            if (string.IsNullOrWhiteSpace(rawRoot))
                continue;
            var root = rawRoot.TrimEnd('\\') + "\\";
            var bin = Path.Combine(root, "$RECYCLE.BIN");
            var sidFolder = Path.Combine(bin, sid);
            try
            {
                if (!Directory.Exists(bin) || !Directory.Exists(sidFolder))
                    continue;
                if ((File.GetAttributes(bin) & FileAttributes.ReparsePoint) != 0
                    || (File.GetAttributes(sidFolder) & FileAttributes.ReparsePoint) != 0)
                    continue;

                var rSuffixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var iEntries = new List<(string Suffix, string Path)>();
                foreach (var entry in new FileSystemEnumerable<(string Name, string FullPath, bool IsDirectory)>(
                             sidFolder,
                             static (ref FileSystemEntry e) => (e.FileName.ToString(), e.ToFullPath(), e.IsDirectory),
                             enumerationOptions))
                {
                    if (entry.Name.Length <= 2)
                        continue;
                    if (entry.Name.StartsWith("$R", StringComparison.OrdinalIgnoreCase))
                    {
                        rSuffixes.Add(entry.Name[2..]);
                        result.Add(entry.FullPath);
                    }
                    else if (!entry.IsDirectory && entry.Name.StartsWith("$I", StringComparison.OrdinalIgnoreCase))
                    {
                        iEntries.Add((entry.Name[2..], entry.FullPath));
                    }
                }
                foreach (var (suffix, iPath) in iEntries)
                {
                    if (!rSuffixes.Contains(suffix))
                        result.Add(iPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Skip unreadable or vanished volume bins so the remaining drives still collect cleanly.
            }
        }
        return result;
    }

    /// <summary>Reads the original path stored inside a Recycle Bin $I record (for $R or $I paths), or null if unreadable.</summary>
    public static string? ReadRecycleBinOriginalPath(string path)
    {
        if (!IsRecycleBinPath(path))
            return null;
        var trimmed = path.TrimEnd('\\');
        var name = Path.GetFileName(trimmed);
        var recordPath = name.StartsWith("$I", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : Path.Combine(Path.GetDirectoryName(trimmed)!, "$I" + name[2..]);
        try
        {
            using var stream = File.Open(Win32.Extended(recordPath), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> buffer = stackalloc byte[8192];
            var total = 0;
            while (total < buffer.Length)
            {
                var n = stream.Read(buffer[total..]);
                if (n <= 0)
                    break;
                total += n;
            }
            if (total < 26)
                return null;
            var version = BinaryPrimitives.ReadInt64LittleEndian(buffer[..8]);
            string? decoded = null;
            if (version == 2 && total >= 28)
            {
                var chars = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(24, 4));
                if (chars > 0 && 28 + chars * 2 <= total)
                    decoded = Encoding.Unicode.GetString(buffer.Slice(28, chars * 2)).TrimEnd('\0');
            }
            else if (version == 1)
            {
                var raw = Encoding.Unicode.GetString(buffer.Slice(24, (total - 24) & ~1));
                var nul = raw.IndexOf('\0');
                decoded = nul >= 0 ? raw[..nul] : raw;
            }
            return !string.IsNullOrWhiteSpace(decoded) && !decoded.Any(char.IsControl) ? decoded : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Builds the preview lines for a delete confirmation prompt without scanning hundreds or thousands of Recycle Bin
    /// $I records on the UI thread. Shows filenames plus their shared folder when all items (up to
    /// <paramref name="maxFolderScan"/>) share one folder; otherwise shows full paths for the first
    /// <paramref name="maxShown"/> items.
    /// </summary>
    public static (IReadOnlyList<string> Lines, string? CommonFolder) BuildDeletePreview(
        IReadOnlyList<string> paths,
        int maxShown = 5,
        int maxFolderScan = 64)
    {
        if (paths.Count == 0 || maxShown <= 0)
            return ([], null);

        static string DisplayPath(string path) => ReadRecycleBinOriginalPath(path) ?? path;

        var previewCount = Math.Min(paths.Count, maxShown);
        var preview = new List<string>(previewCount);
        string? commonFolder = null;
        var singleFolder = paths.Count <= maxFolderScan;

        for (var i = 0; i < previewCount; i++)
        {
            var display = DisplayPath(paths[i]);
            preview.Add(display);
            if (!singleFolder)
                continue;
            var folder = Path.GetDirectoryName(display.TrimEnd('\\'));
            if (i == 0)
                commonFolder = folder;
            else if (!string.Equals(commonFolder, folder, StringComparison.OrdinalIgnoreCase))
                singleFolder = false;
        }

        if (singleFolder)
        {
            for (var i = previewCount; i < paths.Count; i++)
            {
                var display = DisplayPath(paths[i]);
                var folder = Path.GetDirectoryName(display.TrimEnd('\\'));
                if (!string.Equals(commonFolder, folder, StringComparison.OrdinalIgnoreCase))
                {
                    singleFolder = false;
                    break;
                }
            }
        }

        if (singleFolder && commonFolder is not null)
            return (preview.Select(static p => Path.GetFileName(p.TrimEnd('\\'))).ToList(), commonFolder);
        return (preview.Select(static p => p.TrimEnd('\\')).ToList(), null);
    }

    /// <summary>
    /// Measured 2026-10-02 on an SSD with 10,000 files of 1-32 KB created by another program, with a virus scanner
    /// active: Explorer's engine deleted 2,000-2,400 items/s, and an unsigned program 370-450 whatever the worker count,
    /// because the scanner checks every file it opens for deletion, one at a time for the whole PC. Excluded as a
    /// process, Nax-Copy.exe deleted 10,000 originals of a move in no measurable extra time. Spinning disks are not
    /// measured yet.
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
        if (PathNames.IsDriveRelative(source))
        {
            AddFailure(new ItemFailure(source, "", $"\"{source}\" is not a full path, so nothing was deleted.", Win32.ErrorInvalidName, Kind: FailureKind.NotFullPath));
            return;
        }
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

        DeleteEntry root;
        try
        {
            root = DeleteEntry.Of(full, (attributes & FileAttributes.Directory) == 0 ? new FileInfo(full).Length : 0, attributes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AddFailure(new ItemFailure(source, "", ex.Message, ex.HResult & 0xFFFF, Detail: ItemFailure.SystemText(ex)));
            return; // this item only, not the whole delete
        }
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
            if (FileIdentity.Of(folder) is { } identity)
                _plannedFolders[folder] = identity;
            else
                _unidentifiedFolders.Add(folder);
            try
            {
                foreach (var entry in new FileSystemEnumerable<DeleteEntry>(folder,
                             static (ref FileSystemEntry e) => DeleteEntry.Of(e.ToFullPath(), e.IsDirectory ? 0 : e.Length, e.Attributes), options))
                {
                    if ((++count & 4095) == 0)
                        cancellationToken.ThrowIfCancellationRequested();
                    if (entry.IsContainer)
                    {
                        folders.Add(entry);
                        pending.Push(entry.Path); // junctions and links are deleted themselves, never followed; cloud folders are entered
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
                using var parents = new ParentCache(this);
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
                            DeleteItem(list[index], parents);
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

    private void DeleteItem(DeleteEntry entry, ParentCache parents)
    {
        Progress.CurrentFile = entry.Path;
        var parent = Path.GetDirectoryName(entry.Path);
        if (parent is not null && _unidentifiedFolders.Contains(parent))
        {
            if (parents.BecameLink(parent) is { } changed)
            {
                Interlocked.Increment(ref Progress.FilesDone);
                ReportChangedFolder(changed, 0);
                return;
            }
            DeleteItemAt(entry, () => DeleteOnce(entry));
            return;
        }
        if (parent is null || !_plannedFolders.ContainsKey(parent))
        {
            // A selected item itself: its parent isn't part of the delete, so its path is what the user chose.
            DeleteItemAt(entry, () => DeleteOnce(entry));
            return;
        }
        if (parents.Open(parent) is not { } handle)
        {
            Interlocked.Increment(ref Progress.FilesDone);
            ReportChangedFolder(parent, parents.LastError);
            return;
        }
        DeleteItemAt(entry, () => DeleteInFolder(handle, entry));
    }

    private void DeleteItemAt(DeleteEntry entry, Func<int> deleteOnce)
    {
        var attempt = 0;
        int code;
        while ((code = deleteOnce()) is Win32.ErrorSharingViolation or Win32.ErrorLockViolation && attempt++ < Options.Retries)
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

    /// <summary>One failure per folder that no longer is the folder that was planned; nothing inside it is touched.</summary>
    private void ReportChangedFolder(string folder, int error)
    {
        if (!_changedFolders.TryAdd(folder, 0))
            return;
        if (error is 0 or Win32.ErrorFileNotFound or Win32.ErrorPathNotFound)
        {
            if (!Directory.Exists(Win32.Extended(folder)))
                return; // gone in the meantime (for example deleted by someone else): nothing left to delete
            _failures.Enqueue(new ItemFailure(folder, "", "The folder was replaced after planning (for example by a link); its content was not deleted.", 0,
                Kind: FailureKind.FolderChanged));
        }
        else
        {
            _failures.Enqueue(new ItemFailure(folder, "", new Win32Exception(error).Message, error, Detail: ItemFailure.SystemText(error)));
        }
        Interlocked.Increment(ref Progress.FilesFailed);
    }

    /// <summary>
    /// A worker's handle on the folder it is deleting in. Workers take 32 consecutive items, mostly from one folder,
    /// so the folder is opened and checked once per chunk rather than once per item.
    /// </summary>
    private sealed class ParentCache(CopyJob job) : IDisposable
    {
        private string? _path;
        private Microsoft.Win32.SafeHandles.SafeFileHandle? _handle;

        public int LastError { get; private set; }

        /// <summary>A handle on the planned folder, or null when the path no longer leads to it.</summary>
        public Microsoft.Win32.SafeHandles.SafeFileHandle? Open(string folder)
        {
            if (string.Equals(folder, _path, StringComparison.OrdinalIgnoreCase))
                return _handle;
            _handle?.Dispose();
            _path = folder;
            _handle = Win32.CreateFile(Win32.Extended(folder), Win32.FileListDirectory | Win32.FileTraverse | Win32.Synchronize | Win32.FileReadAttributes,
                Win32.ShareAll, 0, Win32.OpenExisting, Win32.FlagBackupSemantics, 0);
            if (_handle.IsInvalid)
            {
                LastError = Marshal.GetLastPInvokeError();
                _handle.Dispose();
                _handle = null;
                return null;
            }
            if (FileIdentity.Of(_handle) != job._plannedFolders[folder])
            {
                LastError = 0;
                _handle.Dispose();
                _handle = null;
            }
            return _handle;
        }

        private string? _checkedPath;
        private string? _checkedResult;

        /// <summary>
        /// For a folder without identity: the first folder of the delete on its way up (itself included) that is now a
        /// link, or null when none is. Checked once per chunk, like <see cref="Open"/>.
        /// </summary>
        public string? BecameLink(string folder, bool cached = true)
        {
            if (cached && string.Equals(folder, _checkedPath, StringComparison.OrdinalIgnoreCase))
                return _checkedResult;
            _checkedPath = folder;
            _checkedResult = null;
            for (var current = folder; current is not null && (job._unidentifiedFolders.Contains(current) || job._plannedFolders.ContainsKey(current) || job._moveFolders.Contains(current));
                 current = Path.GetDirectoryName(current))
            {
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(Win32.Extended(current));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    break; // gone or unreadable: the deletes by path fail on their own and are reported
                }
                if ((attributes & FileAttributes.ReparsePoint) != 0 && DeleteEntry.IsLink(Win32.Extended(current)))
                {
                    _checkedResult = current;
                    break;
                }
            }
            return _checkedResult;
        }

        public void Dispose()
        {
            _handle?.Dispose();
            _handle = null;
            _path = null;
        }
    }

    /// <summary>
    /// Deletes one entry by its name inside an already checked folder handle (NtCreateFile with RootDirectory), never
    /// following a link at the entry itself. 0 or a Win32 error code.
    /// </summary>
    private static int DeleteInFolder(Microsoft.Win32.SafeHandles.SafeFileHandle folder, DeleteEntry entry, FileIdentity? expected = null)
    {
        var name = Path.GetFileName(entry.Path);
        nint raw;
        int status;
        fixed (char* chars = name)
        {
            var unicode = new Win32.UnicodeString { Length = (ushort)(name.Length * 2), MaximumLength = (ushort)(name.Length * 2), Buffer = chars };
            var attributes = new Win32.ObjectAttributes
            {
                Length = sizeof(Win32.ObjectAttributes),
                RootDirectory = folder.DangerousGetHandle(),
                ObjectName = &unicode,
                Attributes = Win32.ObjCaseInsensitive,
            };
            Win32.IoStatusBlock io;
            status = Win32.NtCreateFile(out raw, Win32.Delete | Win32.Synchronize | Win32.FileReadAttributes, &attributes, &io, null, 0, Win32.ShareAll,
                Win32.FileOpen, Win32.FileOpenReparsePointOption | Win32.FileSynchronousIoNonAlert | Win32.FileOpenForBackupIntent, null, 0);
            if (status < 0 && expected is null && Win32.RtlNtStatusToDosError(status) == Win32.ErrorAccessDenied)
            {
                // FILE_DELETE_CHILD on the parent grants DELETE on a child even when the child's DACL omits
                // FILE_READ_ATTRIBUTES and SYNCHRONIZE; FILE_SYNCHRONOUS_IO_NONALERT requires SYNCHRONIZE.
                status = Win32.NtCreateFile(out raw, Win32.Delete, &attributes, &io, null, 0, Win32.ShareAll,
                    Win32.FileOpen, Win32.FileOpenReparsePointOption | Win32.FileOpenForBackupIntent, null, 0);
            }
        }
        if (status < 0)
            return Win32.RtlNtStatusToDosError(status);
        using (var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle(raw, ownsHandle: true))
        {
            if (expected is { } identity && FileIdentity.Of(handle) != identity)
                return Win32.ErrorAccessDenied;
            return DeleteOpenedHandle(handle);
        }
    }

    private static bool IsInsideFolder(string path, string folder) =>
        path.Length > folder.Length + 1 && path[folder.Length] == '\\' && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase);

    /// <summary>0 or a Win32 error code.</summary>
    private static int DeleteOnce(DeleteEntry entry, FileIdentity? expected = null)
    {
        const uint delete = 0x00010000;
        const uint shareAll = 0x7;
        const uint openExisting = 3;
        const uint backupSemantics = 0x02000000;  // needed to open a folder
        const uint openReparsePoint = 0x00200000; // the link itself, not what it points to

        var path = Win32.Extended(entry.Path);
        var flagsAndAttributes = openReparsePoint | (entry.IsDirectory ? backupSemantics : 0);
        var handle = Win32.CreateFile(path, delete | Win32.FileReadAttributes, shareAll, 0, openExisting, flagsAndAttributes, 0);
        if (handle.IsInvalid && expected is null && Marshal.GetLastPInvokeError() == Win32.ErrorAccessDenied)
        {
            handle.Dispose();
            handle = Win32.CreateFile(path, delete, shareAll, 0, openExisting, flagsAndAttributes, 0);
        }
        using (handle)
        {
            if (handle.IsInvalid) return Marshal.GetLastPInvokeError();
            if (expected is { } identity && FileIdentity.Of(handle) != identity) return Win32.ErrorAccessDenied;
            return DeleteOpenedHandle(handle);
        }
    }

    private static int DeleteOpenedHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        var flags = Win32.FileDispositionDelete | Win32.FileDispositionPosixSemantics | Win32.FileDispositionIgnoreReadOnlyAttribute;
        if (Win32.SetFileInformationByHandle(handle, Win32.FileDispositionInfoEx, &flags, sizeof(uint))) return 0;
        int error = Marshal.GetLastPInvokeError();
        if (error is not (Win32.ErrorInvalidParameter or Win32.ErrorNotSupported or Win32.ErrorInvalidFunction))
            return error;

        byte delete = 1;
        if (Win32.SetFileInformationByHandle(handle, Win32.FileDispositionInfo, &delete, sizeof(byte))) return 0;
        error = Marshal.GetLastPInvokeError();
        if (error != Win32.ErrorAccessDenied || ReadHandleAttributes(handle) is not { } original ||
            (original & FileAttributes.ReadOnly) == 0) return error;
        using var writable = Win32.ReOpenFile(handle, Win32.Delete | Win32.FileReadAttributes | Win32.FileWriteAttributes,
            Win32.ShareAll, Win32.FlagOpenReparsePoint | Win32.FlagBackupSemantics);
        if (writable.IsInvalid || !SetHandleAttributes(writable, original & ~FileAttributes.ReadOnly))
            return Marshal.GetLastPInvokeError();
        if (Win32.SetFileInformationByHandle(writable, Win32.FileDispositionInfo, &delete, sizeof(byte))) return 0;
        error = Marshal.GetLastPInvokeError();
        SetHandleAttributes(writable, original);
        return error;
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
