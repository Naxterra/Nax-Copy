using System.IO.Enumeration;

namespace NaxCopy.Core;

public sealed record PlannedDirectory(string Source, string Target, FileAttributes Attributes, DateTime CreationUtc, DateTime LastWriteUtc);

/// <param name="Rename">Same-volume move: the item is renamed with MoveFileEx instead of copied. Also used for whole top-level folders.</param>
public sealed record PlannedFile(string Source, string Target, long Size, DateTime LastWriteUtc, bool Rename = false, bool IsDirectory = false);

public sealed class CopyPlan
{
    public required CopyMode Mode { get; init; }
    public required string Destination { get; init; }

    /// <summary>Directories to create, parents before children.</summary>
    public List<PlannedDirectory> Directories { get; } = [];
    public List<PlannedFile> Files { get; } = [];

    /// <summary>Problems found while planning (unreadable folders, a folder copied into itself). They count as failures.</summary>
    public List<ItemFailure> Problems { get; } = [];

    /// <summary>Things left out on purpose, e.g. junctions and directory symlinks, which are not followed.</summary>
    public List<string> Notes { get; } = [];

    public long TotalBytes => Files.Where(static f => !f.Rename).Sum(static f => f.Size);

    /// <summary>Source folders to remove after a move, deepest first. Only removed when empty.</summary>
    public List<string> SourceDirectoriesToRemove { get; } = [];

    /// <summary>Plan for re-running only the files that failed in an earlier job.</summary>
    public static CopyPlan ForRetry(CopyPlan original, IEnumerable<ItemFailure> failures)
    {
        var failed = new HashSet<string>(failures.Select(static f => f.Source), StringComparer.OrdinalIgnoreCase);
        var retry = new CopyPlan { Mode = original.Mode, Destination = original.Destination };
        retry.Directories.AddRange(original.Directories);
        retry.Files.AddRange(original.Files.Where(f => failed.Contains(f.Source)));
        retry.SourceDirectoriesToRemove.AddRange(original.SourceDirectoriesToRemove);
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
        var destination = Normalize(request.Destination);
        var plan = new CopyPlan { Mode = request.Mode, Destination = destination };
        var rename = request.Mode == CopyMode.Move
            && request.Sources.Count > 0
            && VolumeProbe.SameVolume(request.Sources[0], ExistingAncestor(destination));

        foreach (var rawSource in request.Sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = Normalize(rawSource);
            var info = new DirectoryInfo(source);
            var isDirectory = info.Exists;
            if (!isDirectory && !File.Exists(source))
            {
                plan.Problems.Add(new ItemFailure(source, "", "The source no longer exists.", 2));
                continue;
            }

            var name = Path.GetFileName(source);
            if (string.IsNullOrEmpty(name))
                name = source.TrimEnd('\\', ':'); // a drive root such as E:\ becomes a folder named E
            var target = Path.Combine(destination, name);

            if (isDirectory && IsSameOrInside(destination, source))
            {
                plan.Problems.Add(new ItemFailure(source, target, "A folder cannot be copied or moved into itself.", 0));
                continue;
            }

            if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
            {
                if (request.Mode == CopyMode.Move)
                    continue; // moving onto itself is a no-op
                target = PathNames.Unique(target); // pasting into the same folder makes a numbered copy
            }

            if (rename && !(isDirectory && Directory.Exists(target)))
            {
                // Cheapest possible move: one rename for the whole item. Existing target files go through conflict handling.
                plan.Files.Add(new PlannedFile(source, target, isDirectory ? 0 : new FileInfo(source).Length,
                    isDirectory ? info.LastWriteTimeUtc : File.GetLastWriteTimeUtc(source), Rename: true, IsDirectory: isDirectory));
                continue;
            }

            if (!isDirectory)
            {
                var file = new FileInfo(source);
                plan.Files.Add(new PlannedFile(source, target, file.Length, file.LastWriteTimeUtc, Rename: rename));
                continue;
            }

            Walk(plan, info, target, rename, cancellationToken);
        }

        return plan;
    }

    private static void Walk(CopyPlan plan, DirectoryInfo root, string rootTarget, bool rename, CancellationToken cancellationToken)
    {
        var pending = new Stack<(string Source, string Target, FileAttributes Attributes, DateTime Created, DateTime Modified)>();
        pending.Push((root.FullName, rootTarget, root.Attributes, root.CreationTimeUtc, root.LastWriteTimeUtc));
        var visited = new List<string>();

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (source, target, attributes, created, modified) = pending.Pop();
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
                plan.Problems.Add(new ItemFailure(source, target, ex.Message, ex.HResult & 0xFFFF));
                continue;
            }

            // Reverse so the stack pops subfolders in directory order.
            for (var i = entries.Count - 1; i >= 0; i--)
            {
                var entry = entries[i];
                var entryTarget = Path.Combine(target, entry.Name);
                if (!entry.IsDirectory)
                {
                    plan.Files.Add(new PlannedFile(entry.Path, entryTarget, entry.Length, entry.LastWriteUtc, Rename: rename));
                    continue;
                }

                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 && new DirectoryInfo(entry.Path).LinkTarget is { } linkTarget)
                {
                    // Junctions and directory symlinks are not followed (loops, content outside the selection). Cloud placeholders have no LinkTarget and are copied normally.
                    plan.Notes.Add($"Skipped link {entry.Path} -> {linkTarget}");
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

    private static string Normalize(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        return full.Length > (root?.Length ?? 0) ? full.TrimEnd('\\', '/') : full;
    }

    private static bool IsSameOrInside(string path, string folder) =>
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
