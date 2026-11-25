using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace NaxCopy.Core;

/// <summary>
/// A scheduled one-way sync: the sources are copied into the destination folder at the given time on the given days.
/// A single source folder's contents go straight into the destination, which becomes the copy of that folder. With
/// several sources (folders and files), each goes into the destination under its own name.
/// Only new and changed files are copied (<see cref="ConflictPolicy.OverwriteIfChanged"/>), and nothing at the
/// destination is ever deleted, so a file deleted by mistake in a source survives in the copy. (A file changed or
/// damaged in a source is copied over the destination's copy at the next run, as any change is.)
/// </summary>
public sealed class SyncSchedule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    // The lists treat null as empty: a hand-edited "Sources": null made the checks throw (review 2026-10-30).
    public List<string> Sources { get; set => field = value ?? []; } = [];
    public string Destination { get; set; } = "";

    /// <summary>
    /// Whether the single source folder's contents go straight into the destination (see <see cref="ScheduledSync.IntoDestination"/>).
    /// Decided when the schedule is created or gets a new destination, and kept afterwards, so that adding or removing
    /// a source never moves where the existing copy lands. Null in schedules saved before it was stored.
    /// </summary>
    public bool? ContentsOnly { get; set; }

    /// <summary>Folder names (with * and ? as wildcards) left out at any depth below the source folders, such as $Temp.</summary>
    public List<string> ExcludedFolders { get; set => field = value ?? []; } = [];
    public TimeOnly Time { get; set; } = new(20, 0);
    public List<DayOfWeek> Days { get; set => field = value ?? []; } = [.. Enum.GetValues<DayOfWeek>()];
    public bool Enabled { get; set; } = true;
}

public enum ScheduleProblem { NoName, NoSources, SourceNotFullPath, NoDestination, DestinationInsideSource, SourceInsideDestination, NoDays, SourceInsideSource, SameName, InvalidExcludedFolder, SingleFolderLayout }

/// <summary>The schedules of this user, in %LOCALAPPDATA%\NaxCopy\schedules.json.</summary>
public static class ScheduleStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string FilePath { get; set; } = Path.Combine(SettingsStore.DataDirectory, "schedules.json");

    /// <summary>The schedules; an empty list when there is no file yet. Null when the file exists but can't be read.</summary>
    /// <remarks>
    /// A file that can't be read (locked for a moment by a virus scan or a backup, damaged, or written by a newer
    /// Nax-Copy) must not look like "no schedules": saving after that would have replaced every schedule with the new
    /// one (review 2026-10-30). A lock is tried again a few times first.
    /// </remarks>
    public static List<SyncSchedule>? TryLoad()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (!File.Exists(FilePath))
                    return [];
                var schedules = JsonSerializer.Deserialize<List<SyncSchedule>>(File.ReadAllText(FilePath), Json);
                return schedules is not null && schedules.All(static schedule => schedule is not null) ? schedules : null;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(250);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return null;
            }
        }
    }

    /// <summary><see cref="TryLoad"/>, with an unreadable file treated as empty (only for reading, never before a save).</summary>
    public static List<SyncSchedule> Load() => TryLoad() ?? [];

    /// <summary>Through a temporary file, so a crash never leaves a half-written list.</summary>
    public static void Save(IReadOnlyList<SyncSchedule> schedules)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temporary = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(schedules, Json));
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(temporary); // only left when writing or renaming failed
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A leftover temporary file is harmless.
            }
        }
    }
}

public static class ScheduledSync
{
    /// <summary>What a schedule needs before it can be saved, or null when it is complete.</summary>
    public static ScheduleProblem? Problem(SyncSchedule schedule)
    {
        if (string.IsNullOrWhiteSpace(schedule.Name))
            return ScheduleProblem.NoName;
        if (schedule.Sources.Count == 0)
            return ScheduleProblem.NoSources;
        var sources = schedule.Sources.Select(NormalizePath).ToList();
        if (sources.Any(static source => source is null))
            return ScheduleProblem.SourceNotFullPath;
        var destination = NormalizePath(schedule.Destination);
        if (destination is null)
            return ScheduleProblem.NoDestination;
        var resolvedSources = sources.Select(static source => ResolveNormalizedPath(source!)).ToList();
        var resolvedDestination = ResolveNormalizedPath(destination);
        // A copy into its own source would grow with every run; one whose source is inside the copy would copy the copy.
        if (sources.Where((source, index) => CopyPlanner.IsSameOrInside(destination, source!) || CopyPlanner.IsSameOrInside(resolvedDestination, resolvedSources[index])).Any())
            return ScheduleProblem.DestinationInsideSource;
        if (sources.Where((source, index) => CopyPlanner.IsSameOrInside(source!, destination) || CopyPlanner.IsSameOrInside(resolvedSources[index], resolvedDestination)).Any())
            return ScheduleProblem.SourceInsideDestination;
        if (schedule.Days.Count == 0 || schedule.Days.Any(static day => !Enum.IsDefined(day)))
            return ScheduleProblem.NoDays;
        // A schedule that copies one folder's contents straight into the destination can't take a second source: the
        // existing copy would move into a subfolder and the new source would land on top of the old copy's subfolders.
        if (IntoDestination(schedule) && schedule.Sources.Count > 1)
            return ScheduleProblem.SingleFolderLayout;
        // A source chosen twice, or inside another chosen folder, would be copied twice, once of them to a second place.
        for (var i = 0; i < sources.Count; i++)
            for (var j = 0; j < sources.Count; j++)
                if (i != j && (CopyPlanner.IsSameOrInside(sources[i]!, sources[j]!) || CopyPlanner.IsSameOrInside(resolvedSources[i], resolvedSources[j])))
                    return ScheduleProblem.SourceInsideSource;
        // Several sources go into the destination under their names, so two of the same name would land in one place
        // and the second would overwrite the first's files.
        if (sources.Count > 1 && sources.Select(static source => CopyPlanner.ItemName(source!)).Distinct(StringComparer.OrdinalIgnoreCase).Count() < sources.Count)
            return ScheduleProblem.SameName;
        if (!schedule.ExcludedFolders.All(IsValidFolderPattern))
            return ScheduleProblem.InvalidExcludedFolder;
        return null;
    }

    /// <summary>A folder name, optionally with * and ? as wildcards; no path, and nothing that matches every folder by accident.</summary>
    public static bool IsValidFolderPattern(string? pattern) =>
        !string.IsNullOrWhiteSpace(pattern) && pattern == pattern.Trim() && pattern.Any(static c => c is not ('*' or '?' or '.'))
        && pattern.All(static c => c is '*' or '?' || !Path.GetInvalidFileNameChars().Contains(c));

    // Compare the paths Windows will use, so separators and dot segments cannot hide overlapping sources or targets.
    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    private static string ResolveNormalizedPath(string path) =>
        Path.TrimEndingDirectorySeparator(FileIdentity.ResolvedPath(path));

    /// <summary>
    /// A single folder becomes the destination's copy: its files and subfolders go straight into it, not into a
    /// subfolder with the folder's name (the owner's request of 2026-10-30, as robocopy does it). Several sources each
    /// go in under their own name (the owner's choice of 2026-10-30). A schedule saved before the layout was stored
    /// keeps the layout it ran with: contents only for one source, as since 2026-10-30, and under their names for two,
    /// as the first build ran them.
    /// </summary>
    public static bool IntoDestination(SyncSchedule schedule) => schedule.ContentsOnly ?? schedule.Sources.Count == 1;

    public static CopyRequest Request(SyncSchedule schedule) => new([.. schedule.Sources], schedule.Destination, CopyMode.Copy)
    {
        ContentsOnly = IntoDestination(schedule),
        ExcludedFolderNames = [.. schedule.ExcludedFolders],
    };

    /// <summary>Only new and changed files, never a question: nobody is there to answer it.</summary>
    public static CopyOptions CreateOptions(AppSettings settings) => new() { Conflict = ConflictPolicy.OverwriteIfChanged, Verify = settings.Verify };

    public const string RunSwitch = "--run-schedule";
    public const string RemoveAllSwitch = "--remove-schedules";
    private const string TaskPrefix = "Nax-Copy Sync ";

    private static bool IsTaskId(string? id) => id is { Length: 32 } && id.All(char.IsAsciiHexDigit);

    public static string TaskName(SyncSchedule schedule) => IsTaskId(schedule.Id)
        ? TaskPrefix + schedule.Id
        : throw new ArgumentException("A sync schedule ID must contain 32 hexadecimal digits.", nameof(schedule));

    /// <summary>
    /// The task for the Windows Task Scheduler: this user only, without administrator rights, only while the user is
    /// signed in, and a run missed while the PC was off or asleep is done as soon as possible afterwards.
    /// </summary>
    public static string TaskXml(SyncSchedule schedule, string exePath, DateTime? today = null)
    {
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        var start = (today ?? DateTime.Today).Date + schedule.Time.ToTimeSpan();
        var days = new XElement(ns + "DaysOfWeek", schedule.Days.Distinct().OrderBy(static d => d).Select(d => new XElement(ns + d.ToString())));
        var task = new XElement(ns + "Task", new XAttribute("version", "1.2"),
            new XElement(ns + "RegistrationInfo",
                new XElement(ns + "Description", $"Nax-Copy: {new string([.. schedule.Name.Where(System.Xml.XmlConvert.IsXmlChar)])}"), // a pasted control character would break the XML
                new XElement(ns + "URI", "\\" + TaskName(schedule))),
            new XElement(ns + "Triggers",
                new XElement(ns + "CalendarTrigger",
                    new XElement(ns + "StartBoundary", start.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)),
                    new XElement(ns + "Enabled", "true"),
                    new XElement(ns + "ScheduleByWeek", days, new XElement(ns + "WeeksInterval", "1")))),
            new XElement(ns + "Principals",
                new XElement(ns + "Principal", new XAttribute("id", "Author"),
                    new XElement(ns + "LogonType", "InteractiveToken"),
                    new XElement(ns + "RunLevel", "LeastPrivilege"))),
            new XElement(ns + "Settings",
                new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(ns + "DisallowStartIfOnBatteries", "false"),
                new XElement(ns + "StopIfGoingOnBatteries", "false"),
                new XElement(ns + "StartWhenAvailable", "true"),
                new XElement(ns + "ExecutionTimeLimit", "PT0S"),
                new XElement(ns + "Enabled", schedule.Enabled ? "true" : "false"),
                new XElement(ns + "Priority", "7")),
            new XElement(ns + "Actions", new XAttribute("Context", "Author"),
                new XElement(ns + "Exec",
                    new XElement(ns + "Command", $"\"{exePath}\""),
                    new XElement(ns + "Arguments", $"{RunSwitch} {schedule.Id}"))));
        return new XDocument(new XDeclaration("1.0", "UTF-16", null), task).ToString();
    }

    /// <summary>Creates or replaces the schedule's task. Null when it worked, else schtasks' message.</summary>
    public static string? Register(SyncSchedule schedule, string exePath)
    {
        if (!IsTaskId(schedule.Id)) return "The sync schedule ID is invalid.";
        var file = Path.Combine(Path.GetTempPath(), $"naxcopy-task-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(file, TaskXml(schedule, exePath), Encoding.Unicode); // schtasks reads UTF-16 with a byte order mark
            return RunSchtasks(["/Create", "/TN", TaskName(schedule), "/XML", file, "/F"]);
        }
        finally
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A temporary task file left in %TEMP% is harmless.
            }
        }
    }

    /// <summary>Removes the schedule's task. Null when it is gone (or was never there), else schtasks' message.</summary>
    public static string? Unregister(SyncSchedule schedule)
    {
        if (!IsTaskId(schedule.Id)) return "The sync schedule ID is invalid.";
        var error = RunSchtasks(["/Delete", "/TN", TaskName(schedule), "/F"]);
        return error is null || RunSchtasks(["/Query", "/TN", TaskName(schedule)]) is not null ? null : error;
    }

    /// <summary>Every Nax-Copy sync task of this user, for the uninstall. Only names with the Nax-Copy prefix are touched.</summary>
    public static void UnregisterAll()
    {
        var output = new StringBuilder();
        if (RunSchtasks(["/Query", "/FO", "CSV", "/NH"], output) is not null)
            return;
        foreach (var line in output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = line.Split(',')[0].Trim().Trim('"').TrimStart('\\');
            if (name.StartsWith(TaskPrefix, StringComparison.Ordinal) && IsTaskId(name[TaskPrefix.Length..]))
                RunSchtasks(["/Delete", "/TN", name, "/F"]);
        }
    }

    /// <summary>Null when schtasks succeeded, else its output (in the Windows language).</summary>
    private static string? RunSchtasks(IEnumerable<string> arguments, StringBuilder? output = null)
    {
        var encoding = OemEncoding();
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = encoding,
            StandardErrorEncoding = encoding,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start)!;
            // Both streams asynchronously, so the timeout holds even if schtasks hangs (the uninstall waits for this).
            var standardOutput = process.StandardOutput.ReadToEndAsync();
            var standardError = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30_000))
            {
                process.Kill();
                return "schtasks did not answer.";
            }
            output?.Append(standardOutput.Result);
            return process.ExitCode == 0 ? null : (standardError.Result + standardOutput.Result).Trim();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return ex.Message;
        }
    }

    private static Encoding OemEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try
        {
            return Encoding.GetEncoding((int)Native.Win32.GetOEMCP());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return Encoding.UTF8;
        }
    }
}
