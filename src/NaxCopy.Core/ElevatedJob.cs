using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace NaxCopy.Core;

/// <summary>
/// Hands one job to an elevated Nax-Copy (started through UAC). The job travels as a file, and its SHA-256 on the
/// command line: the elevated process runs only the exact job the user approved, even though any process of the
/// user could write to the file in between. The elevated instance accepts nothing else (it opens no pipe), so it can't be
/// used to copy anywhere without a UAC prompt.
/// </summary>
public static unsafe class ElevatedJob
{
    public const string Switch = "--elevated";

    private sealed record Payload(CopyMode Mode, string Destination, List<string> Sources, List<string>? RemoveIfEmpty = null,
        bool ContentsOnly = false, List<string>? ExcludedFolderNames = null, List<string>? RetrySources = null, List<string>? ReplaceableTargets = null);

    /// <summary>Writes the job file and returns the arguments for the elevated process.</summary>
    public static IReadOnlyList<string> Prepare(CopyRequest request, string jobDirectory)
    {
        Directory.CreateDirectory(jobDirectory);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Payload(request.Mode, request.Destination, [.. request.Sources], [.. request.RemoveIfEmpty],
            request.ContentsOnly, [.. request.ExcludedFolderNames], [.. request.RetrySources], [.. request.ReplaceableTargets]));
        var file = Path.Combine(jobDirectory, $"{Guid.NewGuid():N}.json");
        File.WriteAllBytes(file, bytes);
        return [Switch, "--job", file, "--sha256", Convert.ToHexString(SHA256.HashData(bytes))];
    }

    /// <summary>
    /// Reads the job named in <paramref name="arguments"/> and deletes its file. Null when the switch is missing, the
    /// file isn't a plain job file directly inside a jobs folder (see <see cref="IsJobFolder"/>), or its content doesn't
    /// match the hash.
    /// </summary>
    /// <remarks>
    /// This runs with administrator rights, so it must not delete or read anything a caller merely names: until 0.1.13
    /// an elevated start with "--job &lt;any file&gt; --sha256 00" deleted that file before the hash was checked. Now the
    /// file must carry a job file's name and sit directly in a jobs folder, neither it nor the folder may be a link, the
    /// file is read and deleted through one handle that doesn't follow links, and it is deleted only when the hash matches.
    /// </remarks>
    public static CopyRequest? Load(IReadOnlyList<string> arguments, string jobDirectory)
    {
        var list = arguments.ToList();
        var jobIndex = list.IndexOf("--job");
        var hashIndex = list.IndexOf("--sha256");
        if (!list.Contains(Switch) || jobIndex < 0 || hashIndex < 0 || jobIndex + 1 >= list.Count || hashIndex + 1 >= list.Count)
            return null;

        string file;
        try
        {
            file = Path.GetFullPath(list[jobIndex + 1]);
            if (Path.GetDirectoryName(file) is not { } folder || !IsJobFolder(folder, jobDirectory, compareFinal: true) || !IsJobFileName(Path.GetFileName(file)))
                return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        byte[] bytes;
        try
        {
            // DELETE access plus "don't follow a link at the last part": a link planted under the job's name is
            // refused below, and the file that was read is the one deleted.
            using var handle = Native.Win32.CreateFile(Native.Win32.Extended(file), 0x80000000 /* GENERIC_READ */ | Native.Win32.Delete,
                0x1 /* FILE_SHARE_READ */, 0, Native.Win32.OpenExisting, Native.Win32.FlagOpenReparsePoint, 0);
            if (handle.IsInvalid)
                return null;
            uint* attributes = stackalloc uint[2];
            if (!Native.Win32.GetFileInformationByHandleEx(handle, 9 /* FileAttributeTagInfo */, attributes, 2 * sizeof(uint)) ||
                ((FileAttributes)attributes[0] & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                return null;
            var pathBuffer = new char[32_768];
            string actualFinalPath;
            fixed (char* path = pathBuffer)
            {
                uint length = Native.Win32.GetFinalPathNameByHandle(handle, path, (uint)pathBuffer.Length, 0);
                if (length == 0 || length >= pathBuffer.Length)
                    return null;
                actualFinalPath = StripExtendedPrefix(new string(pathBuffer, 0, (int)length));
            }
            if (!string.Equals(Path.GetFileName(actualFinalPath), Path.GetFileName(file), StringComparison.OrdinalIgnoreCase)
                || Path.GetDirectoryName(actualFinalPath) is not { } actualFolder
                || !IsJobFolder(actualFolder, jobDirectory, compareFinal: true))
                return null;
            var size = RandomAccess.GetLength(handle);
            if (size <= 0 || size > 16 * 1024 * 1024) return null;
            bytes = new byte[size];
            var read = RandomAccess.Read(handle, bytes, 0);
            if (read != bytes.Length)
                return null;

            // Hash the bytes that are deserialized, not the file again, so nothing can change in between.
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), list[hashIndex + 1], StringComparison.OrdinalIgnoreCase))
                return null;
            DeleteThroughHandle(handle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        try
        {
            var payload = JsonSerializer.Deserialize<Payload>(bytes);
            if (payload is null || !Enum.IsDefined(payload.Mode) || payload.Destination is null || payload.Sources is null)
                return null;
            var destinationValid = payload.Mode == CopyMode.Delete
                ? payload.Destination.Length == 0 || (Path.IsPathFullyQualified(payload.Destination) && !PathNames.IsDriveRelative(payload.Destination))
                : Path.IsPathFullyQualified(payload.Destination) && !PathNames.IsDriveRelative(payload.Destination);
            var removeIfEmpty = payload.RemoveIfEmpty ?? [];
            var excludedFolders = payload.ExcludedFolderNames ?? [];
            var retrySources = payload.RetrySources ?? [];
            var replaceableTargets = payload.ReplaceableTargets ?? [];
            static bool IsValidFullPath(string? path) => path is not null && Path.IsPathFullyQualified(path) && !PathNames.IsDriveRelative(path);
            // A delete retry may consist only of folders to remove if empty (review 2026-10-28).
            return (payload.Sources.Count == 0 && !(payload.Mode == CopyMode.Delete && removeIfEmpty.Count > 0))
                    || !destinationValid || !payload.Sources.All(IsValidFullPath)
                    || !removeIfEmpty.All(IsValidFullPath) || (removeIfEmpty.Count > 0 && payload.Mode != CopyMode.Delete)
                    || !excludedFolders.All(ScheduledSync.IsValidFolderPattern) || (excludedFolders.Count > 0 && payload.Mode != CopyMode.Copy)
                    || !retrySources.All(IsValidFullPath) || (retrySources.Count > 0 && payload.Mode == CopyMode.Delete)
                    || !retrySources.All(retrySource => payload.Sources.Any(source => CopyPlanner.IsSameOrInside(Path.TrimEndingDirectorySeparator(Path.GetFullPath(retrySource)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)))))
                    || !replaceableTargets.All(IsValidFullPath) || (replaceableTargets.Count > 0 && payload.Mode == CopyMode.Delete)
                    || (replaceableTargets.Count > 0 && !replaceableTargets.All(target => CopyPlanner.IsSameOrInside(Path.TrimEndingDirectorySeparator(Path.GetFullPath(target)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(payload.Destination)))))
                ? null
                : new CopyRequest(payload.Sources, payload.Destination, payload.Mode)
                {
                    RemoveIfEmpty = removeIfEmpty,
                    ContentsOnly = payload.ContentsOnly,
                    ExcludedFolderNames = excludedFolders,
                    RetrySources = retrySources,
                    ReplaceableTargets = replaceableTargets,
                };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string StripExtendedPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[8..];
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    /// <summary>
    /// This process's own jobs folder, or one under a registered Windows profile: when a standard user approves UAC with a
    /// separate administrator's password, the elevated process runs in that administrator's profile, while the job
    /// file was written into the standard user's. Neither the folder nor its parent may be a link.
    /// </summary>
    private static bool IsJobFolder(string folder, string jobDirectory, bool compareFinal = false)
    {
        folder = folder.TrimEnd('\\');
        if (!Directory.Exists(folder) || (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
            return false;
        var parent = Path.GetDirectoryName(folder);
        if (parent is not null && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
            return false;
        var resolvedFolder = compareFinal ? (FileIdentity.FinalPath(folder) ?? folder).TrimEnd('\\') : folder;
        if (!string.Equals(resolvedFolder, folder, StringComparison.OrdinalIgnoreCase))
        {
            if ((File.GetAttributes(resolvedFolder) & FileAttributes.ReparsePoint) != 0)
                return false;
            var resolvedParent = Path.GetDirectoryName(resolvedFolder);
            if (resolvedParent is not null && (File.GetAttributes(resolvedParent) & FileAttributes.ReparsePoint) != 0)
                return false;
        }
        var fullOwn = Path.GetFullPath(jobDirectory).TrimEnd('\\');
        var expectedOwn = compareFinal ? (FileIdentity.FinalPath(fullOwn) ?? fullOwn).TrimEnd('\\') : fullOwn;
        var own = string.Equals(resolvedFolder, expectedOwn, StringComparison.OrdinalIgnoreCase);
        return own || IsRegisteredProfileJobFolder(resolvedFolder, compareFinal);
    }

    private static bool IsRegisteredProfileJobFolder(string folder, bool compareFinal)
    {
        using var profiles = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
        if (profiles is null) return false;
        foreach (var sid in profiles.GetSubKeyNames())
        {
            using var profile = profiles.OpenSubKey(sid);
            if (profile?.GetValue("ProfileImagePath") is string path && Path.IsPathFullyQualified(path))
            {
                var candidate = Path.Combine(path, "AppData", "Local", "NaxCopy", "jobs");
                if (compareFinal && Directory.Exists(candidate))
                    candidate = (FileIdentity.FinalPath(candidate) ?? candidate).TrimEnd('\\');
                if (string.Equals(folder, candidate, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    /// <summary>The names <see cref="Prepare"/> writes: 32 hex digits and ".json".</summary>
    private static bool IsJobFileName(string name) =>
        name.Length == 37 && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && name[..32].All(char.IsAsciiHexDigit);

    private static unsafe void DeleteThroughHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        var flags = Native.Win32.FileDispositionDelete | Native.Win32.FileDispositionPosixSemantics;
        // A leftover job file is harmless (it can only ever run with its own hash), so a failure here is ignored.
        Native.Win32.SetFileInformationByHandle(handle, Native.Win32.FileDispositionInfoEx, &flags, sizeof(uint));
    }
}
