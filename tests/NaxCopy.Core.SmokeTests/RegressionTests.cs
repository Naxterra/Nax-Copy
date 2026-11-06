using NaxCopy.Core;

internal static class RegressionTests
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "regressions");
        var source = Path.Combine(folder, "source");
        var target = Path.Combine(folder, "target");
        Directory.CreateDirectory(Path.Combine(source, "$Temp"));
        File.WriteAllText(Path.Combine(source, "keep.txt"), "keep");
        File.WriteAllText(Path.Combine(source, "$Temp", "skip.txt"), "skip");

        void Problem(SyncSchedule schedule, ScheduleProblem expected, string description)
        {
            try
            {
                check(ScheduledSync.Problem(schedule) == expected, description);
            }
            catch (Exception ex)
            {
                check(false, $"{description} ({ex.GetType().Name})");
            }
        }

        SyncSchedule Schedule() => new() { Name = "test", Sources = [source], Destination = target };
        var schedule = Schedule();
        schedule.Sources = [null!];
        Problem(schedule, ScheduleProblem.SourceNotFullPath, "schedule regression: a null source is rejected without throwing");
        schedule = Schedule();
        schedule.Sources = [source + "\0"];
        Problem(schedule, ScheduleProblem.SourceNotFullPath, "schedule regression: an invalid source path is rejected");
        schedule = Schedule();
        schedule.Destination = target + "\0";
        Problem(schedule, ScheduleProblem.NoDestination, "schedule regression: an invalid destination path is rejected");
        schedule = Schedule();
        schedule.ExcludedFolders = [null!];
        Problem(schedule, ScheduleProblem.InvalidExcludedFolder, "schedule regression: a null exclusion is rejected without throwing");
        schedule = Schedule();
        schedule.Days = [(DayOfWeek)99];
        Problem(schedule, ScheduleProblem.NoDays, "schedule regression: an invalid weekday is rejected before task registration");
        schedule = Schedule();
        schedule.Destination = Path.Combine(target, "..", "source", "backup");
        Problem(schedule, ScheduleProblem.DestinationInsideSource, "schedule regression: dot segments cannot hide a destination inside a source");
        schedule = Schedule();
        schedule.Sources = [Path.Combine(target, "inner").Replace('\\', '/')];
        Problem(schedule, ScheduleProblem.SourceInsideDestination, "schedule regression: forward slashes cannot hide a source inside its destination");
        schedule = Schedule();
        schedule.ContentsOnly = false;
        schedule.Sources = [source, Path.Combine(folder, "unused", "..", "source")];
        Problem(schedule, ScheduleProblem.SourceInsideSource, "schedule regression: alternative spellings of a source cannot be scheduled twice");

        var oldPath = ScheduleStore.FilePath;
        try
        {
            ScheduleStore.FilePath = Path.Combine(folder, "schedules.json");
            File.WriteAllText(ScheduleStore.FilePath, "null");
            check(ScheduleStore.TryLoad() is null, "schedule regression: a null document is unreadable rather than an empty schedule list");
            File.WriteAllText(ScheduleStore.FilePath, "[null]");
            check(ScheduleStore.TryLoad() is null, "schedule regression: a null schedule entry is unreadable rather than reaching the UI");
            File.WriteAllText(ScheduleStore.FilePath, "[]");
            check(ScheduleStore.TryLoad() is { Count: 0 }, "schedule regression: an explicitly empty schedule list remains valid");
        }
        finally
        {
            ScheduleStore.FilePath = oldPath;
        }

        var oldHistoryPath = JobHistory.FilePath;
        try
        {
            JobHistory.FilePath = Path.Combine(folder, "locked-history.jsonl");
            Task append;
            using (File.Open(JobHistory.FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
            {
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                append = Task.Run(() =>
                {
                    started.SetResult();
                    JobHistory.Append(new HistoryEntry(DateTimeOffset.Now, CopyMode.Copy, JobState.Completed, false,
                        target, [source], 1, 1, 0, 0, 0, 1, 0.1, []));
                });
                await started.Task;
                await Task.WhenAny(append, Task.Delay(5000));
            }
            await append;
            check(JobHistory.Load().Count == 1,
                "history regression: a writer lock lasting more than two seconds does not silently lose the entry");
        }
        finally
        {
            JobHistory.FilePath = oldHistoryPath;
        }

        var jobs = Path.Combine(folder, "jobs");
        CopyRequest? LoadPayload(string json)
        {
            Directory.CreateDirectory(jobs);
            var file = Path.Combine(jobs, $"{Guid.NewGuid():N}.json");
            var bytes = System.Text.Encoding.UTF8.GetBytes(json);
            File.WriteAllBytes(file, bytes);
            return ElevatedJob.Load([ElevatedJob.Switch, "--job", file, "--sha256",
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))], jobs);
        }
        var legacy = System.Text.Json.JsonSerializer.Serialize(new { Mode = CopyMode.Copy, Destination = target, Sources = new[] { source } });
        check(LoadPayload(legacy) is { ContentsOnly: false, ExcludedFolderNames.Count: 0 },
            "elevated job regression: older job files keep their default layout and no exclusions");
        var invalidJobs = new[]
        {
            new { Mode = 0, Destination = (string?)target, Sources = (string[]?)null },
            new { Mode = 2, Destination = (string?)null, Sources = (string[]?)new[] { source } },
            new { Mode = 99, Destination = (string?)target, Sources = (string[]?)new[] { source } },
            new { Mode = 0, Destination = (string?)target, Sources = (string[]?)new[] { (string)null! } },
        };
        foreach (var invalid in invalidJobs)
        {
            check(LoadPayload(System.Text.Json.JsonSerializer.Serialize(invalid)) is null,
                $"elevated job regression: malformed job is refused (mode {invalid.Mode}, destination present {invalid.Destination is not null}, sources present {invalid.Sources is not null})");
        }
        var request = new CopyRequest([source], target, CopyMode.Copy)
        {
            ContentsOnly = true,
            ExcludedFolderNames = ["$Temp"],
        };
        var loaded = ElevatedJob.Load(ElevatedJob.Prepare(request, jobs), jobs);
        check(loaded is { ContentsOnly: true, ExcludedFolderNames: ["$Temp"] },
            "elevated job regression: the approved folder layout and exclusions survive the handoff");
        if (loaded is not null)
        {
            var result = await new CopyJob(loaded).RunAsync();
            check(result.Failures.Count == 0 && File.Exists(Path.Combine(target, "keep.txt"))
                  && !Directory.Exists(Path.Combine(target, "$Temp")) && !Directory.Exists(Path.Combine(target, "source")),
                "elevated job regression: the loaded copy uses the selected layout and skips excluded content");
        }
    }
}
