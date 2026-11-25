using System.IO.Enumeration;

namespace NaxCopy.Core;

/// <param name="KeepTarget">
/// The target is a folder the user chose (the destination of a <see cref="CopyRequest.ContentsOnly"/> copy): it is
/// created if needed, but it never takes over the source folder's attributes or times. A drive root as the source
/// would otherwise make the destination hidden and system (review 2026-10-30).
/// </param>
public sealed record PlannedDirectory(string Source, string Target, FileAttributes Attributes, DateTime CreationUtc, DateTime LastWriteUtc, bool KeepTarget = false);

/// <param name="Rename">Same-volume move: the item is renamed with MoveFileEx instead of copied. Also used for whole top-level folders.</param>
/// <param name="CreationUtc">Restored on the copy of a move, as Windows' own move between drives does (a copy gets a new one).</param>
public sealed record PlannedFile(string Source, string Target, long Size, DateTime LastWriteUtc, bool Rename = false, bool IsDirectory = false, DateTime CreationUtc = default);

public sealed class CopyPlan
{
    public required CopyMode Mode { get; init; }
    public required string Destination { get; init; }

    /// <summary>The request's <see cref="CopyRequest.ExcludedFolderNames"/>, kept so that a folder read again on retry skips them too.</summary>
    public IReadOnlyList<string> ExcludedFolderNames { get; init; } = [];

    /// <summary>Directories to create, parents before children.</summary>
    public List<PlannedDirectory> Directories { get; } = [];
    public List<PlannedFile> Files { get; } = [];

    /// <summary>Problems found while planning (unreadable folders, a folder copied into itself). They count as failures.</summary>
    public List<ItemFailure> Problems { get; } = [];

    /// <summary>
    /// A move's source folders as they were when the move was planned (volume and file ID of each folder that holds an
    /// original). Originals are deleted only relative to a handle on that very folder. A retry keeps the identities of
    /// the first run, so a folder swapped for a junction in between can't redirect its deletes either.
    /// </summary>
    public Dictionary<string, FileIdentity> SourceFolders { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Source items an earlier run of this move left in place on purpose or by failure (skipped, failed, refused), and
    /// that this retry doesn't touch. A source folder kept by one of them is already accounted for.
    /// </summary>
    public HashSet<string> LeftByEarlierRun { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Minor things that don't change what was copied (a folder's attributes that couldn't be set).</summary>
    public List<string> Notes { get; } = [];

    public long TotalBytes => Files.Where(static f => !f.Rename).Sum(static f => f.Size);

    /// <summary>Source folders to remove after a move, deepest first. Only removed when empty.</summary>
    public List<string> SourceDirectoriesToRemove { get; } = [];

    /// <summary>
    /// Plan for re-running only what failed in an earlier job: the failed files, and folders that couldn't be read
    /// while planning, which are read again now (their files were never in the plan).
    /// </summary>
    public static CopyPlan ForRetry(CopyPlan original, IEnumerable<ItemFailure> failures)
    {
        var failureList = failures.ToList();
        var failed = new HashSet<string>(failureList.Select(static f => f.Source), StringComparer.OrdinalIgnoreCase);
        var retry = new CopyPlan { Mode = original.Mode, Destination = original.Destination, ExcludedFolderNames = original.ExcludedFolderNames };
        var noSpace = failureList.Any(static f => f.Kind == FailureKind.NoSpace);
        if (noSpace)
        {
            retry.Directories.AddRange(original.Directories);
            retry.Files.AddRange(original.Files);
        }
        else
        {
            retry.Files.AddRange(original.Files.Where(f => failed.Contains(f.Source)));
        }

        var planned = new HashSet<string>(original.Files.Select(static f => f.Source), StringComparer.OrdinalIgnoreCase);
        // Read errors carry a Windows error code; "into itself" and refused links don't, and are not retried.
        var retryProblems = failureList.Where(f => f.ErrorCode != 0 && f.Source.Length > 0 && f.Kind != FailureKind.SourceFolderLeft
            && !planned.Contains(f.Source) && !CopyPlanner.IsSameOrInside(original.Destination, f.Source)).ToList();

        if (!noSpace)
        {
            var neededTargets = retry.Files.Select(static f => f.Target)
                .Concat(retryProblems.Select(f => f.Target.Length > 0 ? f.Target : Path.Combine(original.Destination, CopyPlanner.ItemName(f.Source))))
                .ToList();
            foreach (var directory in original.Directories)
            {
                if (neededTargets.Any(target => CopyPlanner.IsSameOrInside(target, directory.Target)))
                    retry.Directories.Add(directory);
            }
        }

        foreach (var failure in retryProblems)
        {
            var target = failure.Target.Length > 0 ? failure.Target : Path.Combine(original.Destination, CopyPlanner.ItemName(failure.Source));
            if (Directory.Exists(failure.Source))
                CopyPlanner.AddFolder(retry, failure.Source, target);
            else if (File.Exists(failure.Source))
                CopyPlanner.AddFile(retry, failure.Source, target);
            else
                retry.Problems.Add(CopyPlanner.DescribeMissingOrInaccessible(failure.Source, target));
        }

        var unique = retry.Files.DistinctBy(static f => f.Source, StringComparer.OrdinalIgnoreCase).ToList();
        retry.Files.Clear();
        retry.Files.AddRange(unique);
        retry.SourceDirectoriesToRemove.AddRange(original.SourceDirectoriesToRemove);
        foreach (var (folder, identity) in original.SourceFolders)
            retry.SourceFolders[folder] = identity;
        var ordered = retry.SourceDirectoriesToRemove.Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(static d => d.Count(static c => c == '\\')).ToList();
        retry.SourceDirectoriesToRemove.Clear();
        retry.SourceDirectoriesToRemove.AddRange(ordered);
        return retry;
    }
}

public static class CopyPlanner
{
    private static readonly EnumerationOptions EnumerateAll = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
    };

    private readonly record struct Entry(string Path, string Name, FileAttributes Attributes, long Length, DateTime CreationUtc, DateTime LastWriteUtc, bool IsDirectory);

    public static CopyPlan Plan(CopyRequest request, CancellationToken cancellationToken = default)
    {
        if (PathNames.IsDriveRelative(request.Destination))
            throw new ArgumentException($"\"{request.Destination}\" is not a full path.", nameof(request));
        // A move with skipped folders would leave every source folder that holds one behind, half moved.
        if (request.Mode != CopyMode.Copy && request.ExcludedFolderNames.Count > 0)
            throw new ArgumentException("Folders can only be left out of a copy.", nameof(request));
        var destination = Normalize(request.Destination);
        var plan = new CopyPlan { Mode = request.Mode, Destination = destination, ExcludedFolderNames = request.ExcludedFolderNames };
        var destinationAncestor = ExistingAncestor(destination);
        // What the destination really is, with SUBST letters, junctions and mount points resolved: P:\ for a SUBST of
        // C:\data must count as C:\data, or a move "between drives" copies a file onto itself and then deletes it.
        var resolvedDestination = FileIdentity.ResolvedPath(destination);
        // Rename or copy is decided per item: a move from C: and D: to D: renames the D: items and copies the C: ones.
        // Items of one selection share their folder, so the volume lookup is done once per folder.
        var sameVolumeByFolder = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var retrySources = request.RetrySources.Where(static s => !PathNames.IsDriveRelative(s)).Select(Normalize).ToList();

        foreach (var rawSource in request.Sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PathNames.IsDriveRelative(rawSource))
            {
                plan.Problems.Add(new ItemFailure(rawSource, "", $"\"{rawSource}\" is not a full path, so it was not copied or moved.", 0, Kind: FailureKind.NotFullPath));
                continue;
            }
            var source = Normalize(rawSource);
            if (retrySources.Count > 0 && !retrySources.Any(r => IsSameOrInside(r, source) || IsSameOrInside(source, r)))
                continue;
            var folderKey = Path.GetDirectoryName(source) ?? source;
            if (request.Mode == CopyMode.Move && !sameVolumeByFolder.ContainsKey(folderKey))
                sameVolumeByFolder[folderKey] = VolumeProbe.SameVolume(source, destinationAncestor);
            var rename = request.Mode == CopyMode.Move && sameVolumeByFolder[folderKey];
            var info = new DirectoryInfo(source);
            var isDirectory = info.Exists;
            var name = ItemName(source);
            // A folder's contents straight into the destination, or the folder itself under its own name.
            var contentsOnly = request.ContentsOnly && isDirectory;
            var target = contentsOnly ? destination : Path.Combine(destination, name);
            if (!isDirectory && !File.Exists(source))
            {
                plan.Problems.Add(DescribeMissingOrInaccessible(source, target));
                continue;
            }

            var resolvedSource = FileIdentity.FinalPath(source) ?? source;
            var resolvedTarget = contentsOnly ? resolvedDestination : Path.Combine(resolvedDestination, name);

            if (isDirectory && (IsSameOrInside(destination, source) || IsSameOrInside(resolvedDestination, resolvedSource)))
            {
                plan.Problems.Add(new ItemFailure(source, target, "A folder cannot be copied or moved into itself.", 0, Kind: FailureKind.IntoItself));
                continue;
            }

            if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase) || string.Equals(resolvedSource, resolvedTarget, StringComparison.OrdinalIgnoreCase))
            {
                if (request.Mode == CopyMode.Move)
                    continue; // moving onto itself is a no-op
                target = PathNames.Unique(target); // pasting into the same folder makes a numbered copy
            }

            // A selected junction or directory symlink: a copy follows it (what Explorer does, and the user picked it),
            // but a move other than a plain rename would copy its target's files and then delete them through the link.
            if (isDirectory && request.Mode == CopyMode.Move && (info.Attributes & FileAttributes.ReparsePoint) != 0
                && DirectoryLinkTargetOf(source) is { } linkTarget && !(rename && !Directory.Exists(target)))
            {
                plan.Problems.Add(new ItemFailure(source, target,
                    $"{source} is a link to {linkTarget}. Links are only moved within one drive; nothing was copied or deleted.", 0,
                    Kind: FailureKind.LinkNotMoved, Detail: linkTarget));
                continue;
            }

            if (isDirectory && rename && !Directory.Exists(target) && (retrySources.Count == 0 || retrySources.Any(r => IsSameOrInside(source, r))))
            {
                plan.Files.Add(new PlannedFile(source, target, 0, info.LastWriteTimeUtc, Rename: true, IsDirectory: true));
                continue;
            }

            if (!isDirectory)
            {
                try
                {
                    var file = new FileInfo(source);
                    plan.Files.Add(new PlannedFile(source, target, file.Length, file.LastWriteTimeUtc, Rename: rename, CreationUtc: file.CreationTimeUtc));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    plan.Problems.Add(new ItemFailure(source, target, ex.Message, ex.HResult & 0xFFFF, Detail: ItemFailure.SystemText(ex)));
                }
                continue;
            }

            var firstDirectory = plan.Directories.Count;
            Walk(plan, info, target, rename, retrySources, cancellationToken);
            if (contentsOnly && plan.Directories.Count > firstDirectory)
                plan.Directories[firstDirectory] = plan.Directories[firstDirectory] with { KeepTarget = true }; // the walk's root is the destination itself
        }

        return plan;
    }

    /// <summary>Adds a single file, as planning does (used to retry a top-level file that couldn't be read during planning).</summary>
    internal static void AddFile(CopyPlan plan, string source, string target)
    {
        var rename = plan.Mode == CopyMode.Move && VolumeProbe.SameVolume(source, ExistingAncestor(plan.Destination));
        try
        {
            var file = new FileInfo(source);
            plan.Files.Add(new PlannedFile(source, target, file.Length, file.LastWriteTimeUtc, Rename: rename, CreationUtc: file.CreationTimeUtc));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            plan.Problems.Add(new ItemFailure(source, target, ex.Message, ex.HResult & 0xFFFF, Detail: ItemFailure.SystemText(ex)));
        }
    }

    internal static ItemFailure DescribeMissingOrInaccessible(string source, string target)
    {
        using var handle = Native.Win32.CreateFile(Native.Win32.Extended(source), Native.Win32.FileReadAttributes, Native.Win32.ShareAll, 0,
            Native.Win32.OpenExisting, Native.Win32.FlagBackupSemantics | Native.Win32.FlagOpenReparsePoint, 0);
        if (handle.IsInvalid)
        {
            var error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
            if (error is not (0 or Native.Win32.ErrorFileNotFound or Native.Win32.ErrorPathNotFound))
            {
                var systemText = ItemFailure.SystemText(error);
                return new ItemFailure(source, target, systemText, error, Detail: systemText);
            }
        }
        return new ItemFailure(source, target, "The source no longer exists.", Native.Win32.ErrorFileNotFound, Kind: FailureKind.SourceGone);
    }

    /// <summary>Adds a folder and everything below it, as planning does (used to read a folder again on retry).</summary>
    internal static void AddFolder(CopyPlan plan, string source, string target)
    {
        var rename = plan.Mode == CopyMode.Move && VolumeProbe.SameVolume(source, ExistingAncestor(plan.Destination));
        var firstDirectory = plan.Directories.Count;
        Walk(plan, new DirectoryInfo(source), target, rename, [], CancellationToken.None);
        // Only a contents-only copy's root has the destination itself as its target. Read again on retry, it must
        // still keep the destination's own attributes (review 2026-10-30).
        if (plan.Directories.Count > firstDirectory && string.Equals(target, plan.Destination, StringComparison.OrdinalIgnoreCase))
            plan.Directories[firstDirectory] = plan.Directories[firstDirectory] with { KeepTarget = true };
    }

    private static void Walk(CopyPlan plan, DirectoryInfo root, string rootTarget, bool rename, IReadOnlyList<string> retrySources, CancellationToken cancellationToken)
    {
        var pending = new Stack<(string Source, string Target, FileAttributes Attributes, DateTime Created, DateTime Modified)>();
        pending.Push((root.FullName, rootTarget, root.Attributes, root.CreationTimeUtc, root.LastWriteTimeUtc));
        var visited = new List<string>();

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (source, target, attributes, created, modified) = pending.Pop();
            if (retrySources.Count > 0 && !retrySources.Any(r => IsSameOrInside(source, r) || IsSameOrInside(r, source)))
                continue;
            plan.Directories.Add(new PlannedDirectory(source, target, attributes, created, modified));
            visited.Add(source);

            List<Entry> entries;
            try
            {
                entries = [.. new FileSystemEnumerable<Entry>(source, static (ref FileSystemEntry e) => new Entry(
                    e.ToFullPath(), e.FileName.ToString(), e.Attributes, e.Length, e.CreationTimeUtc.UtcDateTime, e.LastWriteTimeUtc.UtcDateTime, e.IsDirectory), EnumerateAll)];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                plan.Problems.Add(new ItemFailure(source, target, ex.Message, ex.HResult & 0xFFFF, Detail: ItemFailure.SystemText(ex)));
                continue;
            }

            // Reverse so the stack pops subfolders in directory order.
            for (var i = entries.Count - 1; i >= 0; i--)
            {
                var entry = entries[i];
                var entryTarget = Path.Combine(target, entry.Name);
                if (!entry.IsDirectory)
                {
                    if (retrySources.Count > 0 && !retrySources.Any(r => IsSameOrInside(entry.Path, r)))
                        continue;
                    // A file symbolic link inside a folder is not followed either: CopyFile2 would copy what it points
                    // to, which can be outside the selection (review 2026-10-28). Cloud and deduplicated files are
                    // reparse points too, but they have no link target and are copied normally.
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 && LinkTargetOf(entry.Path) is { } fileLinkTarget)
                    {
                        plan.Problems.Add(new ItemFailure(entry.Path, entryTarget,
                            $"{entry.Path} is a link to {fileLinkTarget}. Links inside a folder are not followed, so it was not copied.", 0,
                            Kind: FailureKind.LinkSkipped, Detail: fileLinkTarget));
                        continue;
                    }
                    plan.Files.Add(new PlannedFile(entry.Path, entryTarget, entry.Length, entry.LastWriteUtc, Rename: rename, CreationUtc: entry.CreationUtc));
                    continue;
                }

                // Left out on purpose, with everything in it: not a failure, also when it is a link (review 2026-10-30).
                if (IsExcluded(plan.ExcludedFolderNames, entry.Name))
                    continue;

                if (retrySources.Count > 0 && !retrySources.Any(r => IsSameOrInside(entry.Path, r) || IsSameOrInside(r, entry.Path)))
                    continue;

                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 && DirectoryLinkTargetOf(entry.Path) is { } linkTarget)
                {
                    // Junctions and directory symlinks are not followed (loops, content outside the selection). Cloud
                    // placeholders have no LinkTarget and are copied normally. A skipped link is a failure the card
                    // shows: as a note, a move left the source folder behind and still said "done" (review 2026-10-28).
                    plan.Problems.Add(new ItemFailure(entry.Path, entryTarget,
                        $"{entry.Path} is a link to {linkTarget}. Links inside a folder are not followed, so it was not copied.", 0,
                        Kind: FailureKind.LinkSkipped, Detail: linkTarget));
                    continue;
                }

                pending.Push((entry.Path, entryTarget, entry.Attributes, entry.CreationUtc, entry.LastWriteUtc));
            }
        }

        if (plan.Mode == CopyMode.Move)
        {
            visited.Reverse();
            plan.SourceDirectoriesToRemove.AddRange(visited);
        }
    }

    /// <summary>Where a file symbolic link points; null for a plain file or a reparse point that isn't a link. Unreadable counts as a link.</summary>
    private static string? LinkTargetOf(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "?";
        }
    }

    /// <summary>Where a directory junction or symbolic link points; null for a cloud placeholder. Unreadable counts as a link.</summary>
    private static string? DirectoryLinkTargetOf(string path)
    {
        try
        {
            return new DirectoryInfo(path).LinkTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "?";
        }
    }

    /// <summary>The name an item gets in the destination: its own name, or E for a drive root such as E:\.</summary>
    public static string ItemName(string source)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(source));
        if (!string.IsNullOrEmpty(name))
            return name;
        // A root has no file name: E:\ becomes E, and a share root \\server\share becomes share (its full path would
        // have made Path.Combine target the source itself, review 2026-10-30).
        var trimmed = source.TrimEnd('\\', '/');
        return trimmed[(trimmed.LastIndexOfAny(['\\', '/']) + 1)..].TrimEnd(':');
    }

    /// <summary>Whether a folder name matches one of the left-out names, ignoring case, with * and ? as wildcards.</summary>
    public static bool IsExcluded(IReadOnlyList<string> excludedNames, string folderName) =>
        excludedNames.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, folderName, ignoreCase: true));

    private static string Normalize(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        return full.Length > (root?.Length ?? 0) ? full.TrimEnd('\\', '/') : full;
    }

    internal static bool IsSameOrInside(string path, string folder) =>
        string.Equals(path, folder, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(folder.EndsWith('\\') ? folder : folder + "\\", StringComparison.OrdinalIgnoreCase);

    private static string ExistingAncestor(string path)
    {
        var current = path;
        while (!Directory.Exists(current) && Path.GetDirectoryName(current) is { } parent)
            current = parent;
        return current;
    }
}

public static class PathNames
{
    /// <summary>
    /// "D:" or "D:folder": a path relative to the current folder that the process keeps for drive D:, which is
    /// invisible to the user ("Nax-Copy.exe delete D:" deleted the content of that folder, review 2026-10-28).
    /// </summary>
    public static bool IsDriveRelative(string path) =>
        path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path.Length == 2 || path[2] is not ('\\' or '/'));

    /// <summary>First free "name (n).ext" next to <paramref name="path"/>.</summary>
    public static string Unique(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return path;
        var folder = Path.GetDirectoryName(path)!;
        var isFolder = Directory.Exists(path);
        var stem = isFolder ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path);
        var extension = isFolder ? "" : Path.GetExtension(path);
        for (var n = 2; ; n++)
        {
            var candidate = Path.Combine(folder, $"{stem} ({n}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
                return candidate;
        }
    }
}
