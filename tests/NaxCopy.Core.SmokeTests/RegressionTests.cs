using System.Security.AccessControl;
using System.Security.Principal;
using NaxCopy.Core;

internal static class RegressionTests
{
    public static async Task RunAsync(string root, string? otherRoot, Action<bool, string> check)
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

        await RunAuditRegressionsAsync(folder, otherRoot, check);
    }

    private static async Task RunAuditRegressionsAsync(string folder, string? otherRoot, Action<bool, string> check)
    {
        var queue = new JobQueue { QueuePerDisk = false };

        // 1. Top-level missing file retries honestly instead of succeeding with zero copied files.
        var missingSource = Path.Combine(folder, "retry-top-missing.txt");
        var missingDst = Path.Combine(folder, "retry-top-dst");
        Directory.CreateDirectory(missingDst);
        var missingJob1 = queue.Enqueue(new CopyRequest([missingSource], missingDst, CopyMode.Copy), new CopyOptions());
        await missingJob1.Completion!;
        for (var i = 0; i < 50 && !missingJob1.IsFinished; i++) await Task.Delay(20);
        var missingRetryStillGone = queue.EnqueueRetry(missingJob1, new CopyOptions())!;
        await missingRetryStillGone.Completion!;
        for (var i = 0; i < 50 && !missingRetryStillGone.IsFinished; i++) await Task.Delay(20);
        File.WriteAllText(missingSource, "present now");
        var missingRetryPresent = queue.EnqueueRetry(missingRetryStillGone, new CopyOptions())!;
        await missingRetryPresent.Completion!;
        for (var i = 0; i < 50 && !missingRetryPresent.IsFinished; i++) await Task.Delay(20);
        check(missingJob1.Result is { Failures: [{ Kind: FailureKind.SourceGone }] }
              && missingRetryStillGone.Result is { Failures: [{ Kind: FailureKind.SourceGone }], FilesCopied: 0 }
              && missingRetryPresent.Result is { Failures.Count: 0, FilesCopied: 1 }
              && File.ReadAllText(Path.Combine(missingDst, "retry-top-missing.txt")) == "present now",
            "retry regression: a top-level file missing at planning fails honestly while still gone and copies on retry once present");

        // 2. Unreadable directory reparse point skips as LinkSkipped without aborting sibling files.
        var linkPlanSrc = Path.Combine(folder, "unreadable-link-src");
        var linkPlanDst = Path.Combine(folder, "unreadable-link-dst");
        var linkTargetDir = Path.Combine(folder, "unreadable-link-target");
        Directory.CreateDirectory(linkPlanSrc);
        Directory.CreateDirectory(linkTargetDir);
        File.WriteAllText(Path.Combine(linkPlanSrc, "ok.txt"), "sibling survives");
        var blockedJunction = Path.Combine(linkPlanSrc, "blocked-junction");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{blockedJunction}\" \"{linkTargetDir}\"")
            { CreateNoWindow = true, UseShellExecute = false })!.WaitForExit();
        var me = WindowsIdentity.GetCurrent().User!;
        var junctionInfo = new DirectoryInfo(blockedJunction);
        var originalJunctionSddl = junctionInfo.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        try
        {
            var denyRead = junctionInfo.GetAccessControl();
            denyRead.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.ReadData | FileSystemRights.ReadAttributes | FileSystemRights.ReadExtendedAttributes, AccessControlType.Deny));
            junctionInfo.SetAccessControl(denyRead);
            var linkResult = await new CopyJob(new CopyRequest([linkPlanSrc], linkPlanDst, CopyMode.Copy)).RunAsync();
            check(linkResult.FilesCopied == 1
                  && linkResult.Failures is [{ Kind: FailureKind.LinkSkipped }]
                  && File.ReadAllText(Path.Combine(linkPlanDst, "unreadable-link-src", "ok.txt")) == "sibling survives",
                $"planner regression: an unreadable junction is skipped cleanly while sibling files still copy ({linkResult.FilesCopied} copied, {linkResult.Failures.FirstOrDefault()?.Kind})");
        }
        finally
        {
            var restore = new DirectorySecurity();
            restore.SetSecurityDescriptorSddlForm(originalJunctionSddl, AccessControlSections.Access);
            junctionInfo.SetAccessControl(restore);
            if (Directory.Exists(blockedJunction)) Directory.Delete(blockedJunction);
        }

        // 3. ElevatedJob.Load accepts a SUBST alias of the jobs folder and round-trips RetrySources/ReplaceableTargets.
        var substJobsRoot = Path.Combine(folder, "subst-jobs-root");
        var realJobsDir = Path.Combine(substJobsRoot, "jobs");
        Directory.CreateDirectory(realJobsDir);
        var substLetter = Enumerable.Range('M', 14).Select(static c => $"{(char)c}:").First(static d => !Directory.Exists(d + "\\"));
        void Subst(string arguments) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("subst.exe", arguments)
            { CreateNoWindow = true, UseShellExecute = false })!.WaitForExit();
        Subst($"{substLetter} \"{substJobsRoot}\"");
        try
        {
            var substJobsDir = Path.Combine(substLetter + "\\", "jobs");
            var retryTree = Path.Combine(folder, "elevated-retry-tree");
            var retryNested = Path.Combine(retryTree, "sub");
            var retryDst = Path.Combine(folder, "elevated-retry-dst");
            Directory.CreateDirectory(retryNested);
            File.WriteAllText(Path.Combine(retryTree, "skip-me.txt"), "not retried");
            File.WriteAllText(Path.Combine(retryNested, "only.txt"), "retried");
            var retryReq = new CopyRequest([retryTree], retryDst, CopyMode.Copy)
            {
                RetrySources = [Path.Combine(retryNested, "only.txt")],
                ReplaceableTargets = [Path.Combine(retryDst, "elevated-retry-tree", "sub", "only.txt")],
            };
            var preparedArgs = ElevatedJob.Prepare(retryReq, substJobsDir);
            var loadedSubst = ElevatedJob.Load(preparedArgs, realJobsDir);
            var plannedSubset = loadedSubst is not null ? CopyPlanner.Plan(loadedSubst) : null;
            check(loadedSubst is { RetrySources: [_], ReplaceableTargets: [_] }
                  && plannedSubset is { Files: [{ Target: var plannedTarget }] }
                  && string.Equals(plannedTarget, Path.Combine(retryDst, "elevated-retry-tree", "sub", "only.txt"), StringComparison.OrdinalIgnoreCase),
                "elevated job regression: SUBST alias jobs load cleanly and RetrySources plans only the failed nested target");

            var invalidRetryReq = new CopyRequest([retryTree], retryDst, CopyMode.Copy)
            {
                RetrySources = [Path.Combine(folder, "outside.txt")],
            };
            check(ElevatedJob.Load(ElevatedJob.Prepare(invalidRetryReq, realJobsDir), realJobsDir) is null,
                "elevated job regression: RetrySources outside the approved Sources are refused");
        }
        finally
        {
            Subst($"{substLetter} /D");
        }

        // 4. Deterministic VerifyMismatch & VerifyError tests (CHECKLIST.md items 1 & 3).
        var verifyDir = Path.Combine(folder, "verify-failures");
        var verifySrcRoot = otherRoot is not null ? Path.Combine(otherRoot, "verify-failures-src") : verifyDir;
        var verifyMode = otherRoot is not null ? CopyMode.Move : CopyMode.Copy;
        Directory.CreateDirectory(verifyDir);
        Directory.CreateDirectory(verifySrcRoot);
        var verifyTuning = new CopyTuning(1, 1, 64 * 1024, LargeFilesAfterSmall: false);

        // 4a. Staged overwrite VerifyMismatch on Move/Copy keeps source AND original target + attributes intact.
        var owSrc = Path.Combine(verifySrcRoot, "ow-src.txt");
        var owDstDir = Path.Combine(verifyDir, "ow-dst");
        var owDst = Path.Combine(owDstDir, "ow-src.txt");
        Directory.CreateDirectory(owDstDir);
        File.WriteAllText(owSrc, "new version");
        File.WriteAllText(owDst, "precious existing");
        File.SetAttributes(owDst, FileAttributes.ReadOnly | FileAttributes.Hidden);
        var owJob = new CopyJob(new CopyRequest([owSrc], owDstDir, verifyMode),
            new CopyOptions { Conflict = ConflictPolicy.Overwrite, Verify = true, Tuning = verifyTuning })
        {
            OnBeforeVerify = staged => File.AppendAllText(staged, "!"),
        };
        var owResult = await owJob.RunAsync();
        var owAttrs = File.GetAttributes(owDst);
        File.SetAttributes(owDst, FileAttributes.Normal);
        check(owResult.Failures is [{ Kind: FailureKind.VerifyMismatch }]
              && File.Exists(owSrc)
              && File.ReadAllText(owDst) == "precious existing"
              && owAttrs.HasFlag(FileAttributes.ReadOnly | FileAttributes.Hidden)
              && !Directory.EnumerateFiles(owDstDir, "*.naxcopy-*.tmp").Any(),
            "verify regression: staged overwrite mismatch keeps both the move source and the original target with its attributes intact");

        // 4b. Staged non-conflicting large file VerifyMismatch leaves no corrupted file under real name and keeps source.
        var bigSrc = Path.Combine(verifySrcRoot, "big-verify.bin");
        var bigDstDir = Path.Combine(verifyDir, "big-dst");
        Directory.CreateDirectory(bigDstDir);
        File.WriteAllBytes(bigSrc, new byte[128 * 1024]);
        var bigJob = new CopyJob(new CopyRequest([bigSrc], bigDstDir, verifyMode),
            new CopyOptions { Verify = true, Tuning = verifyTuning })
        {
            OnBeforeVerify = staged =>
            {
                using var s = File.OpenWrite(staged);
                s.WriteByte(0xFF);
            },
        };
        var bigResult = await bigJob.RunAsync();
        check(bigResult.Failures is [{ Kind: FailureKind.VerifyMismatch }]
              && File.Exists(bigSrc)
              && !File.Exists(Path.Combine(bigDstDir, "big-verify.bin"))
              && !Directory.EnumerateFiles(bigDstDir, "*.naxcopy-*.tmp").Any(),
            "verify regression: staged large non-conflicting mismatch leaves no damaged target and keeps the move source");

        // 4c. Direct small non-conflicting file VerifyMismatch removes the damaged target so subsequent sync doesn't skip it.
        var smallSrc = Path.Combine(verifySrcRoot, "small-verify.txt");
        var smallDstDir = Path.Combine(verifyDir, "small-dst");
        Directory.CreateDirectory(smallDstDir);
        File.WriteAllText(smallSrc, "clean content");
        var smallJob = new CopyJob(new CopyRequest([smallSrc], smallDstDir, verifyMode),
            new CopyOptions { Verify = true, Tuning = verifyTuning })
        {
            OnBeforeVerify = targetPath =>
            {
                var stamp = File.GetLastWriteTimeUtc(targetPath);
                File.WriteAllText(targetPath, "corrupt byte!");
                File.SetLastWriteTimeUtc(targetPath, stamp);
            },
        };
        var smallResult = await smallJob.RunAsync();
        check(smallResult.Failures is [{ Kind: FailureKind.VerifyMismatch }]
              && File.Exists(smallSrc)
              && !File.Exists(Path.Combine(smallDstDir, "small-verify.txt")),
            "verify regression: direct small-file mismatch removes the corrupted target and keeps the move source");

        // 4d. Direct small file VerifyError removes the unverified target and keeps the move source.
        var errDstDir = Path.Combine(verifyDir, "err-dst");
        Directory.CreateDirectory(errDstDir);
        var errJob = new CopyJob(new CopyRequest([smallSrc], errDstDir, verifyMode),
            new CopyOptions { Verify = true, Tuning = verifyTuning })
        {
            OnBeforeVerify = targetPath => File.Delete(targetPath),
        };
        var errResult = await errJob.RunAsync();
        check(errResult.Failures is [{ Kind: FailureKind.VerifyError }]
              && File.Exists(smallSrc)
              && !File.Exists(Path.Combine(errDstDir, "small-verify.txt")),
            "verify regression: direct small-file verify error leaves no unverified target and keeps the move source");

        // 5. ConflictAction.AlreadyThere on looks-equal files keeps VerifyTotalBytes and VerifiedReads consistent.
        var alreadySrcDir = Path.Combine(folder, "already-src");
        var alreadyDstDir = Path.Combine(folder, "already-dst", "already-src");
        Directory.CreateDirectory(alreadySrcDir);
        Directory.CreateDirectory(alreadyDstDir);
        var sameStamp = new DateTime(2026, 10, 14, 19, 49, 0, DateTimeKind.Utc);
        File.WriteAllText(Path.Combine(alreadySrcDir, "looks.txt"), "new bytes");
        File.SetLastWriteTimeUtc(Path.Combine(alreadySrcDir, "looks.txt"), sameStamp);
        File.WriteAllText(Path.Combine(alreadyDstDir, "looks.txt"), "old bytes");
        File.SetLastWriteTimeUtc(Path.Combine(alreadyDstDir, "looks.txt"), sameStamp);
        var sameVolLooksJob = new CopyJob(new CopyRequest([alreadySrcDir], Path.Combine(folder, "already-dst"), CopyMode.Move),
            new CopyOptions { Conflict = ConflictPolicy.OverwriteIfChanged });
        var sameVolLooksRes = await sameVolLooksJob.RunAsync();
        var sameVolSnap = sameVolLooksJob.Progress.Snapshot();
        check(sameVolLooksRes.Failures.Count == 0 && sameVolSnap.VerifyTotalBytes == 0 && sameVolSnap.BytesVerified == 0
              && File.ReadAllText(Path.Combine(alreadyDstDir, "looks.txt")) == "new bytes",
            $"already-there regression: same-volume looks-equal replacement leaves VerifyTotalBytes=0 and BytesVerified=0 ({sameVolSnap.BytesVerified}/{sameVolSnap.VerifyTotalBytes})");

        if (otherRoot is not null)
        {
            var crossAlreadySrc = Path.Combine(otherRoot, "cross-already-src");
            var crossAlreadyDst = Path.Combine(folder, "cross-already-dst", "cross-already-src");
            Directory.CreateDirectory(crossAlreadySrc);
            Directory.CreateDirectory(crossAlreadyDst);
            File.WriteAllText(Path.Combine(crossAlreadySrc, "looks.txt"), "new bytes");
            File.SetLastWriteTimeUtc(Path.Combine(crossAlreadySrc, "looks.txt"), sameStamp);
            File.WriteAllText(Path.Combine(crossAlreadyDst, "looks.txt"), "old bytes");
            File.SetLastWriteTimeUtc(Path.Combine(crossAlreadyDst, "looks.txt"), sameStamp);
            var crossLooksJob = new CopyJob(new CopyRequest([crossAlreadySrc], Path.Combine(folder, "cross-already-dst"), CopyMode.Move),
                new CopyOptions { Conflict = ConflictPolicy.OverwriteIfChanged });
            var crossLooksRes = await crossLooksJob.RunAsync();
            var crossSnap = crossLooksJob.Progress.Snapshot();
            check(crossLooksRes.Failures.Count == 0 && crossSnap.BytesVerified == crossSnap.VerifyTotalBytes
                  && File.ReadAllText(Path.Combine(crossAlreadyDst, "looks.txt")) == "new bytes",
                $"already-there regression: cross-volume looks-equal replacement settles BytesVerified == VerifyTotalBytes ({crossSnap.BytesVerified}/{crossSnap.VerifyTotalBytes})");
        }

        // 6. File colliding with an existing destination folder.
        var collideSrc = Path.Combine(folder, "collide-item");
        var collideDst = Path.Combine(folder, "collide-dst");
        File.WriteAllText(collideSrc, "file content");
        Directory.CreateDirectory(Path.Combine(collideDst, "collide-item"));
        var collideOverwrite = await new CopyJob(new CopyRequest([collideSrc], collideDst, CopyMode.Copy), new CopyOptions { Conflict = ConflictPolicy.Overwrite }).RunAsync();
        var collideSkip = await new CopyJob(new CopyRequest([collideSrc], collideDst, CopyMode.Copy), new CopyOptions { Conflict = ConflictPolicy.Skip }).RunAsync();
        var askCalled = false;
        var collideAsk = await new CopyJob(new CopyRequest([collideSrc], collideDst, CopyMode.Copy), new CopyOptions { Conflict = ConflictPolicy.Ask })
        {
            ConflictResolver = (_, _) => { askCalled = true; return Task.FromResult(new ConflictResolution(ConflictAction.Skip, false)); },
        }.RunAsync();
        var collideKeep = await new CopyJob(new CopyRequest([collideSrc], collideDst, CopyMode.Copy), new CopyOptions { Conflict = ConflictPolicy.KeepBoth }).RunAsync();
        check(collideOverwrite.Failures is [{ Kind: FailureKind.FileReplacesFolder }]
              && collideSkip.Failures is [{ Kind: FailureKind.FileReplacesFolder }]
              && collideAsk.Failures is [{ Kind: FailureKind.FileReplacesFolder }] && !askCalled
              && collideKeep.Failures.Count == 0 && File.Exists(Path.Combine(collideDst, "collide-item (2)")) && Directory.Exists(Path.Combine(collideDst, "collide-item")),
            "collision regression: a file replacing a folder fails cleanly under overwrite/skip/ask and renames under keep-both");

        // 7. Multi-subfolder Move retry where one subfolder was already removed in Run 1.
        if (otherRoot is not null)
        {
            var multiSrc = Path.Combine(otherRoot, "multi-move-src");
            var multiDst = Path.Combine(folder, "multi-move-dst");
            Directory.CreateDirectory(Path.Combine(multiSrc, "subA"));
            Directory.CreateDirectory(Path.Combine(multiSrc, "subB"));
            File.WriteAllText(Path.Combine(multiSrc, "subA", "a.txt"), "a");
            var lockedB = Path.Combine(multiSrc, "subB", "b.txt");
            File.WriteAllText(lockedB, "b");
            QueuedJob multiJob1;
            using (File.Open(lockedB, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                multiJob1 = queue.Enqueue(new CopyRequest([multiSrc], multiDst, CopyMode.Move),
                    new CopyOptions { SourceInUseWait = TimeSpan.FromMilliseconds(200) });
                await multiJob1.Completion!;
                for (var i = 0; i < 50 && !multiJob1.IsFinished; i++) await Task.Delay(20);
            }
            var subARemoved = !Directory.Exists(Path.Combine(multiSrc, "subA"));
            var multiJob2 = queue.EnqueueRetry(multiJob1, new CopyOptions())!;
            await multiJob2.Completion!;
            for (var i = 0; i < 50 && !multiJob2.IsFinished; i++) await Task.Delay(20);
            check(subARemoved && multiJob2.Result is { Failures.Count: 0 } && !Directory.Exists(multiSrc),
                $"move retry regression: an already-removed sibling subfolder causes no error on retry ({multiJob2.Result?.Failures.FirstOrDefault()?.Message})");
        }

        // 8. FailureKind.NoSpace retry keeps all planned files and directories.
        var noSpaceSrc = Path.Combine(folder, "nospace.txt");
        var noSpaceDst = Path.Combine(folder, "nospace-dst");
        File.WriteAllText(noSpaceSrc, "small");
        Directory.CreateDirectory(noSpaceDst);
        var noSpacePlan = new CopyPlan { Mode = CopyMode.Copy, Destination = noSpaceDst };
        noSpacePlan.Files.Add(new PlannedFile(noSpaceSrc, Path.Combine(noSpaceDst, "nospace.txt"), 1_000_000_000_000_000L, DateTime.UtcNow));
        var noSpaceRes = await new CopyJob(noSpacePlan).RunAsync();
        var noSpaceRetry = CopyPlan.ForRetry(noSpacePlan, noSpaceRes.Failures);
        check(noSpaceRes.Failures is [{ Kind: FailureKind.NoSpace }] && noSpaceRetry.Files.Count == 1,
            "retry regression: NoSpace failure retains all planned files in CopyPlan.ForRetry");

        // 9. ScheduledSync.Problem catches SUBST-aliased destination inside source.
        var substSyncSrc = Path.Combine(folder, "subst-sync-src");
        Directory.CreateDirectory(substSyncSrc);
        var syncSubstLetter = Enumerable.Range('M', 14).Select(static c => $"{(char)c}:").First(static d => !Directory.Exists(d + "\\"));
        Subst($"{syncSubstLetter} \"{substSyncSrc}\"");
        try
        {
            var problem = ScheduledSync.Problem(new SyncSchedule
            {
                Name = "Alias overlap",
                Sources = [substSyncSrc],
                Destination = syncSubstLetter + "\\backup",
            });
            check(problem == ScheduleProblem.DestinationInsideSource,
                $"schedule regression: SUBST alias cannot hide destination inside source ({problem})");
        }
        finally
        {
            Subst($"{syncSubstLetter} /D");
        }

        // 10. JobHistory.FromJob preserves RemoveIfEmpty sources on empty-Sources delete retries.
        var historyEmptyDir = Path.Combine(folder, "history-remove-if-empty");
        Directory.CreateDirectory(historyEmptyDir);
        var removeIfEmptyJob = queue.Enqueue(new CopyRequest([], "", CopyMode.Delete) { RemoveIfEmpty = [historyEmptyDir] }, new CopyOptions());
        await removeIfEmptyJob.Completion!;
        for (var i = 0; i < 50 && !removeIfEmptyJob.IsFinished; i++) await Task.Delay(20);
        var historyEntry = JobHistory.FromJob(removeIfEmptyJob);
        check(historyEntry.SourceCount == 1 && historyEntry.Sources.SequenceEqual([historyEmptyDir]),
            "history regression: delete retry with only RemoveIfEmpty folders records its folder in history");

        // 11. Empty Recycle Bin handoff (mode 4 under NXC2, rejected under NXC1).
        var emptyBinWire = HandoffProtocol.Serialize(new HandoffRequest(CopyMode.Delete, "", []) { Confirm = true, EmptyRecycleBin = true });
        var emptyBinParsed = HandoffProtocol.Parse(emptyBinWire.AsSpan(4));
        check(emptyBinParsed is { Mode: CopyMode.Delete, Confirm: true, EmptyRecycleBin: true, Sources.Count: 0, Destination: "" },
            "recycle bin hand-off: empty-recycle-bin mode 4 round-trips cleanly under NXC2");
        var legacyEmptyHeader = (byte[])emptyBinWire.Clone();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(legacyEmptyHeader.AsSpan(4), HandoffProtocol.Magic);
        bool mode4UnderNxc1Refused;
        try
        {
            HandoffProtocol.Parse(legacyEmptyHeader.AsSpan(4));
            mode4UnderNxc1Refused = false;
        }
        catch (InvalidDataException)
        {
            mode4UnderNxc1Refused = true;
        }
        check(mode4UnderNxc1Refused, "recycle bin hand-off: empty-recycle-bin mode 4 under legacy NXC1 magic is refused");

        // 12. CollectRecycleBinItems, ReadRecycleBinOriginalPath, and unified deletion of files, folders, and orphan $I records.
        static void WriteRecycleRecordV2(string path, string originalPath)
        {
            var chars = originalPath.Length + 1;
            var bytes = new byte[28 + chars * 2];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(0, 8), 2);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24, 4), chars);
            System.Text.Encoding.Unicode.GetBytes(originalPath + "\0", bytes.AsSpan(28));
            File.WriteAllBytes(path, bytes);
        }

        var fakeDriveRoot = Path.Combine(folder, "recycle-drive");
        var fakeSid = WindowsIdentity.GetCurrent().User!.Value;
        var fakeOtherSid = "S-1-5-21-0-0-0-1001";
        var fakeUserBin = Path.Combine(fakeDriveRoot, "$RECYCLE.BIN", fakeSid);
        var fakeOtherBin = Path.Combine(fakeDriveRoot, "$RECYCLE.BIN", fakeOtherSid);
        Directory.CreateDirectory(fakeUserBin);
        Directory.CreateDirectory(fakeOtherBin);
        File.WriteAllText(Path.Combine(fakeUserBin, "desktop.ini"), "[.ShellClassInfo]");
        File.WriteAllText(Path.Combine(fakeOtherBin, "$Rother.txt"), "other user");
        var binSubst = Enumerable.Range('M', 14).Select(static c => $"{(char)c}:").First(static d => !Directory.Exists(d + "\\"));
        Subst($"{binSubst} \"{fakeDriveRoot}\"");
        try
        {
            var binDriveRoot = binSubst + "\\";
            var mountedUserBin = Path.Combine(binDriveRoot, "$RECYCLE.BIN", fakeSid);
            var rFile = Path.Combine(mountedUserBin, "$RFILE01.txt");
            var iFile = Path.Combine(mountedUserBin, "$IFILE01.txt");
            var rFolder = Path.Combine(mountedUserBin, "$RFOLD02");
            var iFolder = Path.Combine(mountedUserBin, "$IFOLD02");
            var iOrphan = Path.Combine(mountedUserBin, "$IORPH03.log");
            File.WriteAllText(rFile, "recycled file");
            WriteRecycleRecordV2(iFile, @"C:\Users\Demo\file.txt");
            Directory.CreateDirectory(rFolder);
            File.WriteAllText(Path.Combine(rFolder, "inside.txt"), "recycled folder item");
            WriteRecycleRecordV2(iFolder, @"C:\Users\Demo\folder");
            WriteRecycleRecordV2(iOrphan, @"C:\Users\Demo\orphan.log");

            var collected = CopyJob.CollectRecycleBinItems(fakeSid, [binDriveRoot]);
            check(collected.Count == 3
                  && collected.Contains(rFile, StringComparer.OrdinalIgnoreCase)
                  && collected.Contains(rFolder, StringComparer.OrdinalIgnoreCase)
                  && collected.Contains(iOrphan, StringComparer.OrdinalIgnoreCase)
                  && CopyJob.ReadRecycleBinOriginalPath(rFile) == @"C:\Users\Demo\file.txt"
                  && CopyJob.ReadRecycleBinOriginalPath(rFolder) == @"C:\Users\Demo\folder"
                  && CopyJob.ReadRecycleBinOriginalPath(iOrphan) == @"C:\Users\Demo\orphan.log",
                "recycle bin collection: enumerates files, folders, and orphan $I records while skipping desktop.ini and other users");

            var sameFolderPreview = CopyJob.BuildDeletePreview([rFile, rFolder, iOrphan], maxShown: 5, maxFolderScan: 64);
            check(sameFolderPreview.CommonFolder == @"C:\Users\Demo"
                  && sameFolderPreview.Lines.SequenceEqual(["file.txt", "folder", "orphan.log"]),
                "delete preview: resolves Recycle Bin $I records and groups a small same-folder selection under its shared folder");

            var multiFolderPreview = CopyJob.BuildDeletePreview([rFile, @"D:\Other\item.txt"], maxShown: 5, maxFolderScan: 64);
            check(multiFolderPreview.CommonFolder is null
                  && multiFolderPreview.Lines.SequenceEqual([@"C:\Users\Demo\file.txt", @"D:\Other\item.txt"]),
                "delete preview: shows full paths when items come from different folders");

            var largeSelection = new List<string> { rFile, rFolder, iOrphan };
            for (var i = 0; i < 80; i++)
                largeSelection.Add(Path.Combine(mountedUserBin, $"$RFAKE{i:D3}.bin"));
            var largePreview = CopyJob.BuildDeletePreview(largeSelection, maxShown: 5, maxFolderScan: 64);
            check(largePreview.CommonFolder is null
                  && largePreview.Lines.Count == 5
                  && largePreview.Lines[0] == @"C:\Users\Demo\file.txt"
                  && largePreview.Lines[1] == @"C:\Users\Demo\folder"
                  && largePreview.Lines[2] == @"C:\Users\Demo\orphan.log",
                "delete preview: bounds $I record reads on large Recycle Bin selections and shows full paths");

            var emptyBinResult = await new CopyJob(new CopyRequest(collected, "", CopyMode.Delete)).RunAsync();
            check(emptyBinResult.Failures.Count == 0
                  && !File.Exists(rFile) && !File.Exists(iFile)
                  && !Directory.Exists(rFolder) && !File.Exists(iFolder)
                  && !File.Exists(iOrphan)
                  && File.Exists(Path.Combine(mountedUserBin, "desktop.ini"))
                  && File.Exists(Path.Combine(binDriveRoot, "$RECYCLE.BIN", fakeOtherSid, "$Rother.txt")),
                "recycle bin empty: removes both files and folders with their $I records and leaves desktop.ini and other users intact");

            var junctionOutside = Path.Combine(folder, "recycle-junction-outside");
            var junctionSidDir = Path.Combine(folder, "recycle-junction-root", "$RECYCLE.BIN", fakeSid);
            Directory.CreateDirectory(junctionOutside);
            Directory.CreateDirectory(Path.GetDirectoryName(junctionSidDir)!);
            File.WriteAllText(Path.Combine(junctionOutside, "$RKEEP01.txt"), "must never delete");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionSidDir}\" \"{junctionOutside}\"")
                { CreateNoWindow = true, UseShellExecute = false })!.WaitForExit();
            try
            {
                var skippedJunction = CopyJob.CollectRecycleBinItems(fakeSid, [Path.Combine(folder, "recycle-junction-root")]);
                check(skippedJunction.Count == 0 && File.Exists(Path.Combine(junctionOutside, "$RKEEP01.txt")),
                    "recycle bin collection: ignores a junctioned SID folder without listing its target");
            }
            finally
            {
                if (Directory.Exists(junctionSidDir)) Directory.Delete(junctionSidDir);
            }
        }
        finally
        {
            Subst($"{binSubst} /D");
        }
    }
}
