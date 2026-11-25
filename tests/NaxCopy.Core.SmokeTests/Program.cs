using NaxCopy.Core;

// Child mode for the "killed half way" test: copy one file and get killed by the parent in the middle of it.
if (args is ["--child-copy", var childSource, var childTarget])
{
    await new CopyJob(new CopyRequest([childSource], childTarget, CopyMode.Copy), new CopyOptions { UnbufferedLargeFiles = true }).RunAsync();
    return 0;
}

// Child mode for the history test: a second process appending to the same history file at the same time.
if (args is ["--child-history", var historyFile, var historyTag])
{
    JobHistory.FilePath = historyFile;
    for (var i = 0; i < 200; i++)
        JobHistory.Append(new HistoryEntry(DateTimeOffset.Now, CopyMode.Copy, JobState.Completed, false, historyTag, [$"{historyTag}-{i}"], 1, 1, 0, 0, 0, 1, 0.1, []));
    return 0;
}

// dotnet run -- [--second-volume <folder on another drive>]
// Everything happens under %TEMP%\NaxCopySmoke (and <folder>\NaxCopySmoke), which is deleted before and after.
// Own pipe name, so the hand-off tests don't collide with a Nax-Copy that is running on this PC.
Environment.SetEnvironmentVariable("NAXCOPY_PIPE_SUFFIX", "-smoketest");
var secondIndex = Array.IndexOf(args, "--second-volume");
var root = Path.Combine(Path.GetTempPath(), "NaxCopySmoke");
var otherRoot = secondIndex >= 0 ? Path.GetFullPath(Path.Combine(args[secondIndex + 1], "NaxCopySmoke")) : null;
var failures = 0;
var smallLargeThreshold = new CopyTuning(8, 2, 64 * 1024, LargeFilesAfterSmall: false);

void Check(bool condition, string what)
{
    Console.WriteLine($"{(condition ? "ok  " : "FAIL")} {what}");
    if (!condition)
        failures++;
}

void Reset(string path)
{
    if (Directory.Exists(path))
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories))
            File.SetAttributes(entry, File.GetAttributes(entry) & ~(FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System));
        Directory.Delete(path, recursive: true);
    }
    Directory.CreateDirectory(path);
}

string BuildTree(string parent)
{
    var src = Path.Combine(parent, "tree");
    var random = new Random(7);
    for (var d = 0; d < 5; d++)
    {
        var dir = Path.Combine(src, $"dir{d}", $"sub{d}");
        Directory.CreateDirectory(dir);
        for (var f = 0; f < 40; f++)
        {
            var bytes = new byte[random.Next(0, 8192)];
            random.NextBytes(bytes);
            File.WriteAllBytes(Path.Combine(dir, $"file{f}.bin"), bytes);
        }
    }
    var big = new byte[3 * 1024 * 1024 + 123]; // above the test's 64 KB large-file threshold
    random.NextBytes(big);
    File.WriteAllBytes(Path.Combine(src, "big.bin"), big);
    Directory.CreateDirectory(Path.Combine(src, "empty"));
    var locked = Path.Combine(src, "readonly-hidden.txt");
    File.WriteAllText(locked, "attributes");
    File.SetAttributes(locked, FileAttributes.ReadOnly | FileAttributes.Hidden);
    var deep = Path.Combine(src, string.Join('\\', Enumerable.Repeat(new string('x', 50), 6)));
    Directory.CreateDirectory(deep);
    File.WriteAllText(Path.Combine(deep, "long-path.txt"), "beyond MAX_PATH");
    File.SetLastWriteTimeUtc(Path.Combine(src, "big.bin"), new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
    Directory.SetLastWriteTimeUtc(Path.Combine(src, "dir1"), new DateTime(2019, 5, 6, 7, 8, 9, DateTimeKind.Utc));
    return src;
}

bool SameTree(string a, string b)
{
    var left = Directory.EnumerateFileSystemEntries(a, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(a, p)).Order(StringComparer.OrdinalIgnoreCase).ToList();
    var right = Directory.EnumerateFileSystemEntries(b, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(b, p)).Order(StringComparer.OrdinalIgnoreCase).ToList();
    if (!left.SequenceEqual(right, StringComparer.OrdinalIgnoreCase))
        return false;
    return left.Where(r => File.Exists(Path.Combine(a, r)))
        .All(r => File.ReadAllBytes(Path.Combine(a, r)).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(b, r))));
}

async Task<CopyResult> Run(CopyRequest request, CopyOptions? options = null, Func<ConflictInfo, CancellationToken, Task<ConflictResolution>>? resolver = null)
{
    options ??= new CopyOptions();
    options.Tuning ??= smallLargeThreshold;
    var job = new CopyJob(request, options) { ConflictResolver = resolver };
    return await job.RunAsync();
}

Reset(root);
if (otherRoot is not null)
    Reset(otherRoot);

try
{
    await DeleteElevationRegressionTests.RunAsync(root, otherRoot, Check);
    if (args.Contains("--delete-permissions-only"))
        return failures == 0 ? 0 : 1;

    await RegressionTests.RunAsync(root, otherRoot, Check);
    if (args.Contains("--regressions-only"))
        return failures == 0 ? 0 : 1;

    // Copy a tree
    var src = BuildTree(root);
    var dst = Path.Combine(root, "dst");
    var fileCount = Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories).Count();
    var result = await Run(new CopyRequest([src], dst, CopyMode.Copy));
    Check(result.State == JobState.Completed && result.Failures.Count == 0, $"copy completes without failures ({result.Failures.FirstOrDefault()?.Message})");
    Check(result.FilesCopied == fileCount, $"copied {result.FilesCopied} of {fileCount} files");
    Check(SameTree(src, Path.Combine(dst, "tree")), "copied tree is byte-identical, including empty folder and >260-char path");
    Check(File.GetLastWriteTimeUtc(Path.Combine(dst, "tree", "big.bin")) == new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc), "file modified time preserved");
    Check(Directory.GetLastWriteTimeUtc(Path.Combine(dst, "tree", "dir1")) == new DateTime(2019, 5, 6, 7, 8, 9, DateTimeKind.Utc), "folder modified time preserved");
    Check(File.GetAttributes(Path.Combine(dst, "tree", "readonly-hidden.txt")).HasFlag(FileAttributes.ReadOnly | FileAttributes.Hidden), "file attributes preserved");
    Console.WriteLine($"     info: file creation time after CopyFile2: source {File.GetCreationTimeUtc(Path.Combine(src, "big.bin")):O}, copy {File.GetCreationTimeUtc(Path.Combine(dst, "tree", "big.bin")):O}");

    // Conflicts
    result = await Run(new CopyRequest([src], dst, CopyMode.Copy), new CopyOptions { Conflict = ConflictPolicy.Skip });
    Check(result.FilesSkipped == fileCount && result.FilesCopied == 0, $"skip policy skips all {fileCount} existing files");

    File.WriteAllText(Path.Combine(dst, "tree", "dir0", "sub0", "file0.bin"), "changed");
    result = await Run(new CopyRequest([src], dst, CopyMode.Copy), new CopyOptions { Conflict = ConflictPolicy.Overwrite });
    Check(result.FilesCopied == fileCount && result.Failures.Count == 0, $"overwrite policy replaces all, including the read-only hidden target ({result.Failures.FirstOrDefault()?.Message})");
    Check(SameTree(src, Path.Combine(dst, "tree")), "tree identical after overwrite");

    File.SetLastWriteTimeUtc(Path.Combine(src, "dir2", "sub2", "file3.bin"), DateTime.UtcNow.AddMinutes(5));
    result = await Run(new CopyRequest([src], dst, CopyMode.Copy), new CopyOptions { Conflict = ConflictPolicy.OverwriteIfNewer });
    Check(result.FilesCopied == 1 && result.FilesSkipped == fileCount - 1, $"newer policy copies only the newer file ({result.FilesCopied} copied)");

    var asked = 0;
    result = await Run(new CopyRequest([Path.Combine(src, "dir3")], Path.Combine(dst, "tree"), CopyMode.Copy), new CopyOptions { Conflict = ConflictPolicy.Ask },
        (_, _) => { Interlocked.Increment(ref asked); return Task.FromResult(new ConflictResolution(ConflictAction.KeepBoth, ApplyToAll: true)); });
    Check(asked == 1, $"ask with apply-to-all asks once (asked {asked})");
    Check(File.Exists(Path.Combine(dst, "tree", "dir3", "sub3", "file0 (2).bin")), "keep both writes 'file0 (2).bin'");

    // "Replace only changed files": the size or the modification time decides, as robocopy does
    var changedSrc = Path.Combine(root, "changed-src");
    var changedDst = Path.Combine(root, "changed-dst", "changed-src");
    Directory.CreateDirectory(changedSrc);
    Directory.CreateDirectory(changedDst);
    var stamp = new DateTime(2026, 10, 14, 19, 49, 0, DateTimeKind.Utc);
    void Pair(string name, string source, string target, DateTime sourceTime, DateTime targetTime)
    {
        File.WriteAllText(Path.Combine(changedSrc, name), source);
        File.SetLastWriteTimeUtc(Path.Combine(changedSrc, name), sourceTime);
        File.WriteAllText(Path.Combine(changedDst, name), target);
        File.SetLastWriteTimeUtc(Path.Combine(changedDst, name), targetTime);
    }
    Pair("same.csv", "plan v1", "plan v1", stamp, stamp);
    Pair("grown.csv", "plan v2, longer", "plan v1", stamp, stamp);
    Pair("edited.csv", "plan v3", "plan v1", stamp.AddMinutes(3), stamp);
    Pair("older.csv", "plan v0", "plan v1", stamp.AddDays(-1), stamp);
    result = await Run(new CopyRequest([changedSrc], Path.Combine(root, "changed-dst"), CopyMode.Copy), new CopyOptions { Conflict = ConflictPolicy.OverwriteIfChanged });
    Check(result.FilesCopied == 3 && result.FilesSkipped == 1 && result.Failures.Count == 0
          && File.ReadAllText(Path.Combine(changedDst, "grown.csv")) == "plan v2, longer" && File.ReadAllText(Path.Combine(changedDst, "edited.csv")) == "plan v3"
          && File.ReadAllText(Path.Combine(changedDst, "older.csv")) == "plan v0" && File.GetLastWriteTimeUtc(Path.Combine(changedDst, "same.csv")) == stamp,
        $"replace only changed: a file with another size or time is replaced (older ones too), an equal one is skipped ({result.FilesCopied} copied, {result.FilesSkipped} skipped)");
    // Review 2026-10-30: within one drive a move is a rename, and the original of an equal file stayed while it counted as moved
    var renameChanged = Path.Combine(root, "rename-changed");
    var renameChangedDst = Path.Combine(root, "rename-changed-dst", "rename-changed");
    Directory.CreateDirectory(renameChanged);
    Directory.CreateDirectory(renameChangedDst);
    foreach (var (name, content, existing) in new[] { ("equal.txt", "same", "same"), ("edited.txt", "new version", "old") })
    {
        File.WriteAllText(Path.Combine(renameChanged, name), content);
        File.SetLastWriteTimeUtc(Path.Combine(renameChanged, name), stamp);
        File.WriteAllText(Path.Combine(renameChangedDst, name), existing);
        File.SetLastWriteTimeUtc(Path.Combine(renameChangedDst, name), stamp);
    }
    result = await Run(new CopyRequest([renameChanged], Path.Combine(root, "rename-changed-dst"), CopyMode.Move), new CopyOptions { Conflict = ConflictPolicy.OverwriteIfChanged });
    Check(result.Failures.Count == 0 && !Directory.Exists(renameChanged) && File.ReadAllText(Path.Combine(renameChangedDst, "equal.txt")) == "same"
          && File.ReadAllText(Path.Combine(renameChangedDst, "edited.txt")) == "new version",
        $"move within one drive with replace only changed: the original of an equal file is deleted, a changed one replaces the target, and the source folder is gone ({result.Failures.FirstOrDefault()?.Message})");

    asked = 0;
    Pair("edited.csv", "plan v4", "plan v3", stamp.AddMinutes(9), stamp.AddMinutes(3));
    result = await Run(new CopyRequest([changedSrc], Path.Combine(root, "changed-dst"), CopyMode.Copy), new CopyOptions { Conflict = ConflictPolicy.Ask },
        (_, _) => { Interlocked.Increment(ref asked); return Task.FromResult(new ConflictResolution(ConflictAction.OverwriteIfChanged, ApplyToAll: true)); });
    Check(asked == 1 && result.FilesCopied == 1 && result.FilesSkipped == 3 && File.ReadAllText(Path.Combine(changedDst, "edited.csv")) == "plan v4",
        $"replace only changed, answered once in the conflict question, applies to the whole job ({asked} asked, {result.FilesCopied} copied, {result.FilesSkipped} skipped)");

    // Paste into the same folder makes a numbered copy
    result = await Run(new CopyRequest([Path.Combine(src, "big.bin")], src, CopyMode.Copy));
    Check(File.Exists(Path.Combine(src, "big (2).bin")), "copy into its own folder creates 'big (2).bin'");
    File.Delete(Path.Combine(src, "big (2).bin"));

    // Folder into itself
    result = await Run(new CopyRequest([src], Path.Combine(src, "dir0"), CopyMode.Copy));
    Check(result.Failures.Count == 1 && result.FilesCopied == 0, "copying a folder into itself is refused");

    // Verify
    var verified = Path.Combine(root, "verified");
    result = await Run(new CopyRequest([src], verified, CopyMode.Copy), new CopyOptions { Verify = true });
    Check(result.FilesVerified == fileCount && result.Failures.Count == 0, $"verify checks every file ({result.FilesVerified}/{fileCount})");

    // Verify progress: a large file being read back shows as "checking", and every check settles at the end
    var bigVerify = Path.Combine(root, "verify-big");
    Directory.CreateDirectory(bigVerify);
    using (var large = File.Create(Path.Combine(bigVerify, "large.bin")))
    {
        var chunk = new byte[4 * 1024 * 1024];
        var random = new Random(11);
        for (var i = 0; i < 96; i++)
        {
            random.NextBytes(chunk);
            large.Write(chunk);
        }
    }
    var verifyJob = new CopyJob(new CopyRequest([bigVerify], Path.Combine(root, "verify-big-dst"), CopyMode.Copy), new CopyOptions { Verify = true, Tuning = smallLargeThreshold });
    var verifyRun = verifyJob.RunAsync();
    ProgressSnapshot? seenChecking = null;
    while (!verifyRun.IsCompleted)
    {
        var s = verifyJob.Progress.Snapshot();
        if (s is { IsVerifying: true, Copying: false, VerifyingDone: > 0 })
            seenChecking ??= s;
        await Task.Delay(2);
    }
    result = await verifyRun;
    var settled = verifyJob.Progress.Snapshot();
    Check(seenChecking is { VerifyingBytes: 384L * 1024 * 1024 } && seenChecking.Value.BytesDone == seenChecking.Value.TotalBytes && seenChecking.Value.Fraction is > 0.5 and < 1,
        $"checking a large copy is visible: {seenChecking?.VerifyingDone / 1048576} of {seenChecking?.VerifyingBytes / 1048576} MB, bar at {seenChecking?.Fraction:P0}");
    Check(result.FilesVerified == 1 && settled is { VerifyingBytes: 0, VerifyingDone: 0, Fraction: 1 } && settled.BytesVerified == settled.VerifyTotalBytes && settled.BytesCompared == settled.VerifyTotalBytes,
        $"check settles: {settled.BytesVerified} of {settled.VerifyTotalBytes} checked, {settled.BytesCompared} compared, nothing in flight");

    result = await Run(new CopyRequest([src], verified, CopyMode.Copy), new CopyOptions { Verify = true, Conflict = ConflictPolicy.Skip });
    Check(result.FilesSkipped == fileCount, $"verify + skip: all {result.FilesSkipped} skipped");
    var skipJob = new CopyJob(new CopyRequest([src], verified, CopyMode.Copy), new CopyOptions { Verify = true, Conflict = ConflictPolicy.Skip, Tuning = smallLargeThreshold });
    await skipJob.RunAsync();
    var skipped = skipJob.Progress.Snapshot();
    Check(skipped.Fraction == 1 && skipped.BytesVerified == skipped.VerifyTotalBytes && skipped.BytesCompared == 0,
        $"skipped files leave nothing to check (bar {skipped.Fraction:P0}, {skipped.BytesCompared} compared)");

    var differs = Path.Combine(root, "differs.bin");
    File.WriteAllBytes(differs, File.ReadAllBytes(Path.Combine(src, "big.bin")));
    long verifyReads = 0;
    Check(FileVerifier.Matches(Path.Combine(src, "big.bin"), differs, parallel: true, progress: (n, _) => Interlocked.Add(ref verifyReads, n)) && verifyReads == 2 * new FileInfo(differs).Length,
        $"parallel check: equal files match, both read in full ({verifyReads} bytes)");
    using (var stream = File.OpenWrite(differs)) { stream.Position = 2 * 1024 * 1024; stream.WriteByte(0x5A); }
    Check(!FileVerifier.Matches(Path.Combine(src, "big.bin"), differs, parallel: true) && !FileVerifier.Matches(Path.Combine(src, "big.bin"), differs),
        "parallel and sequential check both catch one changed byte");
    File.Delete(differs);

    // Locked source: failure is recorded, the rest is copied
    var lockedDst = Path.Combine(root, "locked-dst");
    using (File.Open(Path.Combine(src, "dir4", "sub4", "file1.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        result = await Run(new CopyRequest([src], lockedDst, CopyMode.Copy), new CopyOptions { RetryDelay = TimeSpan.FromMilliseconds(50) });
    }
    Check(result.Failures.Count == 1 && result.FilesCopied == fileCount - 1, $"locked file fails alone: {result.Failures.FirstOrDefault()?.Message}");

    // Same-volume move: one rename
    var moveSrc = Path.Combine(root, "move-src");
    Directory.CreateDirectory(moveSrc);
    File.Copy(Path.Combine(src, "big.bin"), Path.Combine(moveSrc, "moved.bin"));
    Directory.CreateDirectory(Path.Combine(moveSrc, "folder", "inner"));
    File.WriteAllText(Path.Combine(moveSrc, "folder", "inner", "a.txt"), "a");
    var moveDst = Path.Combine(root, "move-dst");
    Directory.CreateDirectory(moveDst);
    result = await Run(new CopyRequest([Path.Combine(moveSrc, "moved.bin"), Path.Combine(moveSrc, "folder")], moveDst, CopyMode.Move));
    Check(result.FilesCopied == 2 && !File.Exists(Path.Combine(moveSrc, "moved.bin")) && File.Exists(Path.Combine(moveDst, "folder", "inner", "a.txt")),
        "same-volume move renames the file and the folder");

    // Same-volume move into an existing folder merges
    Directory.CreateDirectory(Path.Combine(moveSrc, "folder", "inner"));
    File.WriteAllText(Path.Combine(moveSrc, "folder", "inner", "b.txt"), "b");
    result = await Run(new CopyRequest([Path.Combine(moveSrc, "folder")], moveDst, CopyMode.Move));
    Check(File.Exists(Path.Combine(moveDst, "folder", "inner", "a.txt")) && File.Exists(Path.Combine(moveDst, "folder", "inner", "b.txt")) && !Directory.Exists(Path.Combine(moveSrc, "folder")),
        "same-volume move merges into an existing folder and removes the emptied source");

    // Pause and resume
    var pauseJob = new CopyJob(new CopyRequest([src], Path.Combine(root, "paused"), CopyMode.Copy), new CopyOptions { Tuning = smallLargeThreshold });
    pauseJob.Pause();
    var pausedRun = pauseJob.RunAsync();
    await Task.Delay(500);
    var whilePaused = pauseJob.Progress.Snapshot();
    Check(whilePaused.FilesDone == 0 && whilePaused.State == JobState.Paused, $"paused job copies nothing (state {whilePaused.State}, {whilePaused.FilesDone} done)");
    pauseJob.Resume();
    result = await pausedRun;
    Check(result.State == JobState.Completed && result.FilesCopied == fileCount, "resumed job completes");

    // Cancel
    using var cancel = new CancellationTokenSource();
    var cancelJob = new CopyJob(new CopyRequest([src], Path.Combine(root, "cancelled"), CopyMode.Copy), new CopyOptions { Tuning = smallLargeThreshold });
    cancelJob.Pause();
    var cancelRun = cancelJob.RunAsync(cancel.Token);
    await Task.Delay(200);
    cancel.Cancel();
    result = await cancelRun;
    Check(result.State == JobState.Cancelled, $"cancelled job reports Cancelled ({result.State})");

    // Rate and remaining time. Case from a real job: 588 files / 5.7 GB, 557 files and 3.8 GB done,
    // a large file streaming from Google Drive at 22.9 MB/s. Old estimate: 2:22:30 (file rate ~0). Right: ~1.5 min.
    const long MB = 1024 * 1024;
    ProgressSnapshot Snap(double seconds, long filesDone, long bytesDone, long totalFiles, long totalBytes, JobState state = JobState.Running) =>
        new(state, totalFiles, totalBytes, filesDone, bytesDone, filesDone, 0, 0, bytesDone, null, TimeSpan.FromSeconds(seconds), WorkingTime: TimeSpan.FromSeconds(seconds));
    var rate = new TransferRate();
    for (var t = 0; t <= 20; t++)
        rate.Update(Snap(100 + t * 0.5, 557, (long)(3.8 * 1024 * MB) + (long)(t * 0.5 * 22.9 * MB), 588, (long)(5.7 * 1024 * MB)));
    var eta = rate.Remaining(Snap(110, 557, (long)(3.8 * 1024 * MB) + (long)(10 * 22.9 * MB), 588, (long)(5.7 * 1024 * MB)));
    Check(eta is { TotalSeconds: > 60 and < 90 }, $"large file: remaining {eta} from bytes, not from a near-zero file rate");
    Check(rate.FilesPerSecond < 1 && Math.Abs(rate.BytesPerSecond / MB - 22.9) < 0.5, $"large file: {rate.BytesPerSecond / MB:N1} MB/s, {rate.FilesPerSecond:N2} files/s");

    rate = new TransferRate();
    for (var t = 0; t <= 20; t++)
        rate.Update(Snap(t * 0.25, t * 500, t * 500L * 10 * 1024, 20_000, 20_000L * 10 * 1024));
    eta = rate.Remaining(Snap(5, 10_000, 10_000L * 10 * 1024, 20_000, 20_000L * 10 * 1024));
    Check(eta is { TotalSeconds: > 4 and < 6 }, $"small files: remaining {eta} from 2,000 files/s");

    rate.Update(Snap(65, 10_000, 10_000L * 10 * 1024, 20_000, 20_000L * 10 * 1024, JobState.Paused)); // one minute paused
    rate.Update(Snap(65.5, 11_000, 11_000L * 10 * 1024, 20_000, 20_000L * 10 * 1024));
    Check(rate.FilesPerSecond > 1_500, $"a pause doesn't drag the rate down afterwards ({rate.FilesPerSecond:N0} files/s)");

    // 0.1.10 watcher test: the first file took a moment to open, the rate was primed at 0 and climbed 51, 81, 106 ...
    // MB/s over ten seconds with "noch 3:17" for a 50-second job. Nothing moved yet is not a rate.
    rate = new TransferRate();
    rate.Update(Snap(0, 0, 0, 2, 5 * 1024 * MB));
    rate.Update(Snap(0.5, 0, 0, 2, 5 * 1024 * MB));
    rate.Update(Snap(1.2, 0, (long)(0.7 * 185 * MB), 2, 5 * 1024 * MB));
    Check(Math.Abs(rate.BytesPerSecond / MB - 185) < 1, $"the first rate comes from the first bytes, not from 0 ({rate.BytesPerSecond / MB:N0} MB/s)");

    // Case from a real job (2026-10-08): move of 2 files, 24.4 GB, to a USB hard disk. The first 17.5 GB file is copied
    // at ~150 MB/s and then read back for the check; the card showed "214 B/s" with no hint of what was going on.
    const long GB = 1024 * MB;
    ProgressSnapshot Move(double seconds, long bytesDone, long verified, long verifying, long verifyingDone, bool copying, double working, double checking) =>
        new(JobState.Running, 2, (long)(24.4 * GB), 0, bytesDone, 0, 0, 0, bytesDone, null, TimeSpan.FromSeconds(seconds),
            VerifyTotalBytes: (long)(24.4 * GB), BytesVerified: verified, VerifyingBytes: verifying, VerifyingDone: verifyingDone, BytesCompared: verified, Copying: copying,
            WorkingTime: TimeSpan.FromSeconds(working), VerifyingTime: TimeSpan.FromSeconds(checking));
    rate = new TransferRate();
    var check = new TransferRate();
    long firstFile = (long)(17.5 * GB);
    for (var t = 0; t <= 20; t++) // copying the first file
    {
        var s = Move(t * 0.5, firstFile - (long)((20 - t) * 0.5 * 150 * MB), 0, 0, 0, copying: true, working: t * 0.5, checking: 0);
        rate.Update(s);
        check.UpdateVerify(s);
    }
    ProgressSnapshot checkSnap = default;
    for (var t = 1; t <= 60; t++) // 30 s of reading it back at 90 MB/s, nothing copying
    {
        var done = (long)(t * 0.5 * 90 * MB);
        checkSnap = Move(10 + t * 0.5, firstFile, done, firstFile, done, copying: false, working: 10, checking: t * 0.5);
        rate.Update(checkSnap);
        check.UpdateVerify(checkSnap);
    }
    Check(Math.Abs(rate.BytesPerSecond / MB - 150) < 1, $"while only checking, the copy rate holds ({rate.BytesPerSecond / MB:N0} MB/s, was 214 B/s)");
    Check(check.HasRate && Math.Abs(check.BytesPerSecond / MB - 90) < 1, $"the check has its own rate ({check.BytesPerSecond / MB:N0} MB/s)");
    var left = rate.Remaining(checkSnap, check);
    var expected = (24.4 * GB - firstFile) / (150.0 * MB) + (24.4 * GB - (30 * 90 * MB)) / (90.0 * MB);
    Check(left is { } l && Math.Abs(l.TotalSeconds - expected) < 5, $"remaining time includes the checks still ahead ({left}, expected {TimeSpan.FromSeconds(expected)})");
    Check(checkSnap.Fraction is > 0.4 and < 0.5, $"the bar counts copying and checking ({checkSnap.Fraction:P0})");

    // Same job, 2026-10-08 watcher test: right after each check the copy rate dipped from ~185 to 158 MB/s for ~2 s,
    // because the sample after the check was partly check time. The check of the first file ends at 40.2 s (the window
    // samples every 0.7 s, so mid-interval); the source delete takes 0.3 s, then the second file copies at 150 MB/s.
    var lowest = double.MaxValue;
    for (var t = 1; t <= 10; t++)
    {
        var at = 40 + t * 0.7;
        var copied = Math.Max(0, at - 40.5);
        var checkedSoFar = Math.Min(at, 40.2) - 10;
        var s = Move(at, firstFile + (long)(copied * 150 * MB), (long)(checkedSoFar * 90 * MB), at < 40.2 ? firstFile : 0, 0, copying: at >= 40.5,
            working: 10 + copied, checking: checkedSoFar);
        rate.Update(s);
        check.UpdateVerify(s);
        lowest = Math.Min(lowest, rate.BytesPerSecond);
    }
    Check(Math.Abs(lowest / MB - 150) < 2 && Math.Abs(rate.BytesPerSecond / MB - 150) < 2, $"no dip after a check (lowest {lowest / MB:N1} MB/s)");
    Check(Math.Abs(check.BytesPerSecond / MB - 90) < 1, $"nor in the check rate after it ends ({check.BytesPerSecond / MB:N1} MB/s)");

    // Write access check (what the Explorer handler and the new-job dialog rely on)
    var denied = Path.Combine(root, "no-write");
    Directory.CreateDirectory(denied);
    var acl = new DirectoryInfo(denied).GetAccessControl();
    acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!,
        System.Security.AccessControl.FileSystemRights.CreateFiles | System.Security.AccessControl.FileSystemRights.CreateDirectories,
        System.Security.AccessControl.AccessControlType.Deny));
    new DirectoryInfo(denied).SetAccessControl(acl);
    Check(FolderAccess.CanCreateIn(root), "write access: own temp folder is writable");
    Check(!FolderAccess.CanCreateIn(denied), "write access: folder that denies creating files is not");
    Check(!FolderAccess.CanCreateIn(Path.Combine(denied, "new", "deeper")), "write access: a new folder inside it is not either");
    Check(FolderAccess.CanCreateIn(Path.Combine(root, "not-yet", "there")), "write access: a new folder in a writable parent is");
    if (!new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
        Check(!FolderAccess.CanCreateIn(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)), "write access: Program Files is not writable without elevation");

    // Elevation decision
    var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
    var undeletable = Path.Combine(root, "keep-me");
    Directory.CreateDirectory(undeletable);
    File.WriteAllText(Path.Combine(undeletable, "locked.txt"), "x");
    var keepAcl = new DirectoryInfo(undeletable).GetAccessControl();
    keepAcl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(me,
        System.Security.AccessControl.FileSystemRights.Delete | System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles,
        System.Security.AccessControl.AccessControlType.Deny));
    new DirectoryInfo(undeletable).SetAccessControl(keepAcl);
    var fileAcl = new FileInfo(Path.Combine(undeletable, "locked.txt")).GetAccessControl();
    fileAcl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(me, System.Security.AccessControl.FileSystemRights.Delete, System.Security.AccessControl.AccessControlType.Deny));
    new FileInfo(Path.Combine(undeletable, "locked.txt")).SetAccessControl(fileAcl);
    Check(FolderAccess.CanDelete(Path.Combine(src, "big.bin")) && !FolderAccess.CanDelete(Path.Combine(undeletable, "locked.txt")), "delete check: normal file yes, protected file no");
    Check(!FolderAccess.NeedsElevation(new CopyRequest([Path.Combine(undeletable, "locked.txt")], Path.Combine(root, "anywhere"), CopyMode.Copy)), "no elevation: copying a protected file to a writable folder");
    Check(FolderAccess.NeedsElevation(new CopyRequest([Path.Combine(undeletable, "locked.txt")], Path.Combine(root, "anywhere"), CopyMode.Move)), "elevation: moving a file the user may not delete");
    Check(FolderAccess.NeedsElevation(new CopyRequest([Path.Combine(src, "big.bin")], denied, CopyMode.Copy)), "elevation: target the user may not write to");
    Check(FolderAccess.NeedsElevation(new CopyRequest([Path.Combine(undeletable, "locked.txt")], "", CopyMode.Delete)), "elevation: deleting a file the user may not delete");
    Check(!FolderAccess.NeedsElevation(new CopyRequest([Path.Combine(src, "big.bin"), Path.Combine(root, "gone-already")], "", CopyMode.Delete)), "no elevation: deleting own files (and ones already gone)");
    foreach (var (path, isDirectory) in new[] { (Path.Combine(undeletable, "locked.txt"), false), (undeletable, true) })
    {
        // Lift the deny rules again so the test folder can be deleted.
        if (isDirectory)
        {
            var a = new DirectoryInfo(path).GetAccessControl(); a.PurgeAccessRules(me); new DirectoryInfo(path).SetAccessControl(a);
        }
        else
        {
            var a = new FileInfo(path).GetAccessControl(); a.PurgeAccessRules(me); new FileInfo(path).SetAccessControl(a);
        }
    }

    // Elevated job hand-over: the approved job only, tamper-evident
    var jobDirectory = Path.Combine(root, "jobs");
    var elevatedRequest = new CopyRequest([@"C:\Quelle\a.txt", @"C:\Quelle\Ordner"], @"C:\Program Files\Ziel", CopyMode.Move);
    var elevatedArgs = ElevatedJob.Prepare(elevatedRequest, jobDirectory);
    var loaded = ElevatedJob.Load(elevatedArgs, jobDirectory);
    Check(loaded is not null && loaded.Mode == CopyMode.Move && loaded.Destination == elevatedRequest.Destination && loaded.Sources.SequenceEqual(elevatedRequest.Sources),
        "elevated job: loads exactly what was prepared");
    Check(!Directory.EnumerateFiles(jobDirectory).Any(), "elevated job: the job file is deleted after loading");
    Check(ElevatedJob.Load(elevatedArgs, jobDirectory) is null, "elevated job: can't be loaded twice");
    var tamperedArgs = ElevatedJob.Prepare(elevatedRequest, jobDirectory).ToList();
    File.WriteAllText(tamperedArgs[tamperedArgs.IndexOf("--job") + 1], """{"Mode":0,"Destination":"C:\\Windows\\System32","Sources":["C:\\evil.dll"]}""");
    Check(ElevatedJob.Load(tamperedArgs, jobDirectory) is null, "elevated job: a changed job file is refused");

    // Review 2026-10-27: the elevated instance deleted whatever file "--job" named, before checking the hash.
    var unrelated = Path.Combine(root, "unrelated-precious.txt");
    File.WriteAllText(unrelated, "must survive");
    Check(ElevatedJob.Load([ElevatedJob.Switch, "--job", unrelated, "--sha256", "00"], jobDirectory) is null && File.Exists(unrelated),
        "elevated job: a file outside the jobs folder named on the command line is refused and not deleted");
    var wrongHashArgs = ElevatedJob.Prepare(elevatedRequest, jobDirectory).ToList();
    wrongHashArgs[wrongHashArgs.IndexOf("--sha256") + 1] = new string('0', 64);
    var wrongHashFile = wrongHashArgs[wrongHashArgs.IndexOf("--job") + 1];
    Check(ElevatedJob.Load(wrongHashArgs, jobDirectory) is null && File.Exists(wrongHashFile),
        "elevated job: a job file whose hash doesn't match is refused and not deleted");
    File.Delete(wrongHashFile);
    // A folder with the same suffix outside a registered Windows profile is not a UAC job directory.
    var otherUserJobs = Path.Combine(root, "OtherUser", "NaxCopy", "jobs");
    var otherUserArgs = ElevatedJob.Prepare(elevatedRequest, otherUserJobs);
    Check(ElevatedJob.Load(otherUserArgs, jobDirectory) is null && Directory.EnumerateFiles(otherUserJobs).Any(),
        "elevated job: a matching folder suffix outside a Windows profile is refused and the file stays intact");
    var renamedArgs = ElevatedJob.Prepare(elevatedRequest, jobDirectory).ToList();
    var renamedFile = Path.Combine(jobDirectory, "precious.json");
    File.Move(renamedArgs[renamedArgs.IndexOf("--job") + 1], renamedFile);
    renamedArgs[renamedArgs.IndexOf("--job") + 1] = renamedFile;
    Check(ElevatedJob.Load(renamedArgs, jobDirectory) is null && File.Exists(renamedFile),
        "elevated job: a file in the jobs folder without a job file's name is refused and not deleted");
    File.Delete(renamedFile);

    // Hand-off protocol and server
    var sent = new HandoffRequest(CopyMode.Move, @"D:\Ziel mit Ümlaut", [@"C:\a.txt", @"C:\Ordner\b", new string('x', 300)]);
    var parsed = HandoffProtocol.Parse(HandoffProtocol.Serialize(sent).AsSpan(4));
    Check(parsed.Mode == sent.Mode && parsed.Destination == sent.Destination && parsed.Sources.SequenceEqual(sent.Sources), "hand-off message round-trips");
    var deleteSent = new HandoffRequest(CopyMode.Delete, "", [@"D:\Data\Ordner"]);
    parsed = HandoffProtocol.Parse(HandoffProtocol.Serialize(deleteSent).AsSpan(4));
    Check(parsed.Mode == CopyMode.Delete && parsed.Destination == "" && parsed.Sources.SequenceEqual(deleteSent.Sources), "hand-off: delete (mode 2) round-trips");
    var deleteBytes = HandoffProtocol.Serialize(deleteSent);
    Check(BitConverter.ToUInt32(deleteBytes, 4) == HandoffProtocol.MagicDelete, "hand-off: a delete goes out as NXC2, which 0.1.5 and older refuse");
    BitConverter.GetBytes(HandoffProtocol.Magic).CopyTo(deleteBytes, 4);
    var mislabelled = false;
    try { HandoffProtocol.Parse(deleteBytes.AsSpan(4)); } catch (InvalidDataException) { mislabelled = true; }
    Check(mislabelled, "hand-off: mode 2 under the old NXC1 magic is refused");
    var deleteArgs = ElevatedJob.Prepare(new CopyRequest(deleteSent.Sources, "", CopyMode.Delete) { RemoveIfEmpty = [@"D:\Data"] }, jobDirectory);
    Check(ElevatedJob.Load(deleteArgs, jobDirectory) is { Mode: CopyMode.Delete, Destination: "", RemoveIfEmpty: [@"D:\Data"] }, "elevated job: a delete without destination loads, with the folders to remove if empty");
    var confirmSent = new HandoffRequest(CopyMode.Delete, "", [@"D:\Data\a.txt", @"D:\Data\Ordner"]) { Confirm = true };
    parsed = HandoffProtocol.Parse(HandoffProtocol.Serialize(confirmSent).AsSpan(4));
    Check(parsed is { Mode: CopyMode.Delete, Confirm: true } && parsed.Sources.SequenceEqual(confirmSent.Sources) && !HandoffProtocol.Parse(HandoffProtocol.Serialize(deleteSent).AsSpan(4)).Confirm,
        "hand-off: \"delete with Nax-Copy\" (mode 3, asks first) round-trips; the copy hook's delete (mode 2) doesn't ask");
    HandoffRequest? received = null;
    await using (var server = HandoffServer.TryStart(r => { received = r; return true; }))
    {
        Check(server is not null, $"hand-off server starts on {HandoffProtocol.PipeName}");
        Check(HandoffServer.TryStart(_ => true) is null, "a second server is refused (single instance)");
        var ack = await HandoffProtocol.SendAsync(sent, TimeSpan.FromSeconds(5));
        Check(ack && received is not null && received.Sources.SequenceEqual(sent.Sources), "server receives the request and acknowledges it");
        using (var junk = new System.IO.Pipes.NamedPipeClientStream(".", HandoffProtocol.PipeName, System.IO.Pipes.PipeDirection.InOut))
        {
            await junk.ConnectAsync(2000);
            await junk.WriteAsync(new byte[] { 40, 0, 0, 0, 1, 2, 3 });
        }
        Check(await HandoffProtocol.SendAsync(sent, TimeSpan.FromSeconds(8)), "server keeps working after a malformed client");

        // Review 2026-10-28: an answer that came after the client gave up made Explorer and Nax-Copy both do the work.
        // The client now confirms that it has the answer; without that byte the request is dropped.
        received = null;
        Check(await HandoffProtocol.SendAsync(sent, TimeSpan.FromSeconds(5)) && received is { ConfirmsAnswer: true }
              && await received.Delivered.WaitAsync(TimeSpan.FromSeconds(5)),
            "hand-off: a client that confirms the answer gets its request delivered");
        async Task<HandoffRequest?> SendRaw(HandoffRequest request, bool confirm)
        {
            received = null;
            using var raw = new System.IO.Pipes.NamedPipeClientStream(".", HandoffProtocol.PipeName, System.IO.Pipes.PipeDirection.InOut);
            await raw.ConnectAsync(2000);
            await raw.WriteAsync(HandoffProtocol.Serialize(request));
            var answer = new byte[1];
            await raw.ReadExactlyAsync(answer);
            if (confirm)
                await raw.WriteAsync(new byte[] { 1 });
            return received; // closing without the byte is a client that gave up
        }
        var gaveUp = await SendRaw(sent with { ConfirmsAnswer = true }, confirm: false);
        Check(gaveUp is not null && !await gaveUp.Delivered.WaitAsync(TimeSpan.FromSeconds(15)),
            "hand-off: a request whose client closes before confirming the answer is not delivered");
        var oldClient = await SendRaw(sent, confirm: false);
        Check(oldClient is not null && await oldClient.Delivered.WaitAsync(TimeSpan.FromSeconds(5)),
            "hand-off: a client of the old protocol (DiskLoom, an Explorer extension before 0.1.14) is delivered without confirming");
    }

    // Queue: two jobs on the same disk run one after the other
    var queue = new JobQueue();
    var first = queue.Enqueue(new CopyRequest([src], Path.Combine(root, "q1"), CopyMode.Copy), new CopyOptions { Tuning = smallLargeThreshold });
    var second = queue.Enqueue(new CopyRequest([src], Path.Combine(root, "q2"), CopyMode.Copy), new CopyOptions { Tuning = smallLargeThreshold });
    Check(!first.IsWaiting && second.IsWaiting, "second job on the same disk waits");
    await first.Completion!;
    for (var i = 0; i < 100 && (second.Completion is null || !second.IsFinished); i++)
        await Task.Delay(100);
    Check(second.Result?.State == JobState.Completed && second.Result.FilesCopied == fileCount, "waiting job runs after the first one finishes");

    // Permanent delete: read-only and hidden files, a >260-char path, an empty folder; a junction is removed, not followed
    var deleteTree = Path.Combine(root, "delete-me");
    CopyDirectory(src, deleteTree);
    File.SetAttributes(Path.Combine(deleteTree, "readonly-hidden.txt"), FileAttributes.ReadOnly | FileAttributes.Hidden);
    File.SetAttributes(Path.Combine(deleteTree, "dir1"), FileAttributes.ReadOnly);
    var outside = Path.Combine(root, "junction-target");
    Directory.CreateDirectory(outside);
    File.WriteAllText(Path.Combine(outside, "must-survive.txt"), "x");
    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(deleteTree, "dir2", "link")}\" \"{outside}\"") { CreateNoWindow = true, UseShellExecute = false })!.WaitForExit();
    Check(Directory.Exists(Path.Combine(deleteTree, "dir2", "link", "")) && File.Exists(Path.Combine(deleteTree, "dir2", "link", "must-survive.txt")), "delete: test junction created");
    var deleteItems = Directory.EnumerateFileSystemEntries(deleteTree, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).Count(e => !e.Contains(@"\link\")) + 1;
    var deleteJob = new CopyJob(new CopyRequest([deleteTree], "", CopyMode.Delete), new CopyOptions { Tuning = smallLargeThreshold });
    result = await deleteJob.RunAsync();
    Check(result.State == JobState.Completed && result.Failures.Count == 0 && !Directory.Exists(deleteTree), $"delete: tree is gone ({result.Failures.FirstOrDefault()?.Message})");
    Check(result.FilesCopied == deleteItems, $"delete: counts {result.FilesCopied} of {deleteItems} items (files and folders)");
    Check(File.Exists(Path.Combine(outside, "must-survive.txt")), "delete: the junction's target is untouched");
    Check(deleteJob.DeleteBytes > 3_000_000 && result.BytesCopied == deleteJob.DeleteBytes, $"delete: reports {ByteFormatter(result.BytesCopied)} freed");

    // A file in use fails alone; its folders stay without errors of their own; retry deletes the rest once it is free
    var queueForDelete = new JobQueue { QueuePerDisk = false };
    var lockedTree = Path.Combine(root, "delete-locked");
    CopyDirectory(src, lockedTree);
    QueuedJob lockedJob;
    using (File.Open(Path.Combine(lockedTree, "dir4", "sub4", "file1.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        lockedJob = queueForDelete.Enqueue(new CopyRequest([lockedTree], "", CopyMode.Delete), new CopyOptions { Tuning = smallLargeThreshold, RetryDelay = TimeSpan.FromMilliseconds(50) });
        await lockedJob.Completion!;
        for (var i = 0; i < 50 && !lockedJob.IsFinished; i++)
            await Task.Delay(50);
    }
    Check(lockedJob.Result is { Failures.Count: 1 } && File.Exists(Path.Combine(lockedTree, "dir4", "sub4", "file1.bin")) && !Directory.Exists(Path.Combine(lockedTree, "dir0")),
        $"delete: a file in use fails alone, the rest is deleted ({lockedJob.Result?.Failures.Count} failures)");
    var retryJob = queueForDelete.EnqueueRetry(lockedJob, new CopyOptions { Tuning = smallLargeThreshold });
    await retryJob!.Completion!;
    Check(!Directory.Exists(lockedTree), "delete: retry removes what was left");

    // Too big for the Recycle Bin: Explorer deletes the folder's own files, Nax-Copy the subfolders and then the folder
    var leftByExplorer = Path.Combine(root, "explorer-left");
    Directory.CreateDirectory(Path.Combine(leftByExplorer, "a", "deep"));
    Directory.CreateDirectory(Path.Combine(leftByExplorer, "b"));
    File.WriteAllText(Path.Combine(leftByExplorer, "a", "deep", "x.txt"), "x");
    result = await new CopyJob(new CopyRequest([Path.Combine(leftByExplorer, "a"), Path.Combine(leftByExplorer, "b")], leftByExplorer, CopyMode.Delete)).RunAsync();
    Check(result.Failures.Count == 0 && !Directory.Exists(leftByExplorer), "delete: the folder Explorer left is removed once empty");
    var notEmpty = Path.Combine(root, "explorer-left-2");
    Directory.CreateDirectory(Path.Combine(notEmpty, "a"));
    File.WriteAllText(Path.Combine(notEmpty, "keep.txt"), "still here");
    using (File.Open(Path.Combine(notEmpty, "keep.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        var stillThere = new CopyJob(new CopyRequest([Path.Combine(notEmpty, "a")], notEmpty, CopyMode.Delete), new CopyOptions { ExplorerIdleTimeout = TimeSpan.FromSeconds(1) });
        var cleanupRun = stillThere.RunAsync();
        result = await cleanupRun;
    }
    // Review 2026-10-17: this was only a note, so the card said "Fertig" and the window could close by itself.
    Check(File.Exists(Path.Combine(notEmpty, "keep.txt")) && result.Failures.Count == 1 && result.Failures[0].Source == notEmpty,
        $"delete: a folder Explorer left with files in it is an error, not a note ({result.Failures.FirstOrDefault()?.Message})");

    // Replacing a file goes through a temporary name: a copy that stops half way leaves the original as it was
    var replaceDir = Path.Combine(root, "replace");
    Directory.CreateDirectory(replaceDir);
    File.WriteAllText(Path.Combine(replaceDir, "large.bin"), "the original, still intact");
    using (var stopReplace = new CancellationTokenSource())
    {
        var replaceJob = new CopyJob(new CopyRequest([Path.Combine(bigVerify, "large.bin")], replaceDir, CopyMode.Copy),
            new CopyOptions { Conflict = ConflictPolicy.Overwrite, Tuning = smallLargeThreshold });
        var replaceRun = replaceJob.RunAsync(stopReplace.Token);
        for (var i = 0; i < 2000 && replaceJob.Progress.Snapshot().BytesDone == 0 && !replaceRun.IsCompleted; i++)
            await Task.Delay(1);
        stopReplace.Cancel();
        result = await replaceRun;
    }
    Check(File.ReadAllText(Path.Combine(replaceDir, "large.bin")) == "the original, still intact" && !Directory.EnumerateFiles(replaceDir, "*.naxcopy-*.tmp").Any(),
        $"replace cancelled half way: the original is untouched, no temporary file left ({result.State})");
    result = await Run(new CopyRequest([Path.Combine(bigVerify, "large.bin")], replaceDir, CopyMode.Copy), new CopyOptions { Conflict = ConflictPolicy.Overwrite });
    Check(result.FilesCopied == 1 && new FileInfo(Path.Combine(replaceDir, "large.bin")).Length == 384L * 1024 * 1024 && !Directory.EnumerateFiles(replaceDir, "*.naxcopy-*.tmp").Any(),
        "replace that finishes: the new file is in place");

    // Review 2026-10-28: replacing cleared read-only and hidden on the target before copying, so a cancelled replace
    // left the user's kept file with changed attributes
    var guardedDir = Path.Combine(root, "replace-attributes");
    Directory.CreateDirectory(guardedDir);
    var guardedTarget = Path.Combine(guardedDir, "large.bin");
    File.WriteAllText(guardedTarget, "the original, read-only and hidden");
    File.SetAttributes(guardedTarget, FileAttributes.ReadOnly | FileAttributes.Hidden);
    using (var stopGuarded = new CancellationTokenSource())
    {
        var guardedJob = new CopyJob(new CopyRequest([Path.Combine(bigVerify, "large.bin")], guardedDir, CopyMode.Copy),
            new CopyOptions { Conflict = ConflictPolicy.Overwrite, Tuning = smallLargeThreshold });
        var guardedRun = guardedJob.RunAsync(stopGuarded.Token);
        for (var i = 0; i < 2000 && guardedJob.Progress.Snapshot().BytesDone == 0 && !guardedRun.IsCompleted; i++)
            await Task.Delay(1);
        stopGuarded.Cancel();
        result = await guardedRun;
    }
    var guardedAttributes = File.GetAttributes(guardedTarget);
    Check(result.State == JobState.Cancelled && (guardedAttributes & (FileAttributes.ReadOnly | FileAttributes.Hidden)) == (FileAttributes.ReadOnly | FileAttributes.Hidden)
          && File.ReadAllText(guardedTarget) == "the original, read-only and hidden",
        $"replace cancelled half way: a read-only hidden original keeps its content and its attributes ({result.State}, {guardedAttributes})");
    File.SetAttributes(guardedTarget, FileAttributes.Normal);

    // Review 2026-10-28: the temporary name "<name>.naxcopy-xxxxxxxx.tmp" pushed a 240-character name past 255
    var longNames = Path.Combine(root, "long-names");
    Directory.CreateDirectory(Path.Combine(longNames, "dst"));
    var longName = new string('n', 236) + ".bin";
    File.WriteAllBytes(Path.Combine(longNames, longName), new byte[200 * 1024]);
    result = await Run(new CopyRequest([Path.Combine(longNames, longName)], Path.Combine(longNames, "dst"), CopyMode.Copy), new CopyOptions { Tuning = smallLargeThreshold });
    var firstLong = result.FilesCopied == 1 && result.Failures.Count == 0;
    File.WriteAllBytes(Path.Combine(longNames, longName), new byte[300 * 1024]);
    result = await Run(new CopyRequest([Path.Combine(longNames, longName)], Path.Combine(longNames, "dst"), CopyMode.Copy), new CopyOptions { Conflict = ConflictPolicy.Overwrite, Tuning = smallLargeThreshold });
    Check(firstLong && result.FilesCopied == 1 && new FileInfo(Path.Combine(longNames, "dst", longName)).Length == 300 * 1024 && Directory.GetFiles(Path.Combine(longNames, "dst")).Length == 1,
        $"long name: a large file with a 240-character name is copied and replaced, and no temporary file is left ({result.Failures.FirstOrDefault()?.Message})");

    // Review 2026-10-28: the cleanup of leftover temporary files removed the live one of another job copying to the same name
    var liveStaging = Path.Combine(longNames, "dst", "big.bin.naxcopy-1a2b3c4d.tmp");
    File.WriteAllBytes(Path.Combine(longNames, "big.bin"), new byte[200 * 1024]);
    using (var otherJob = new FileStream(liveStaging, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete))
    {
        result = await Run(new CopyRequest([Path.Combine(longNames, "big.bin")], Path.Combine(longNames, "dst"), CopyMode.Copy), new CopyOptions { Tuning = smallLargeThreshold });
        Check(result.FilesCopied == 1 && File.Exists(liveStaging),
            "temporary files: one that another copy still has open is not removed");
    }
    File.Delete(liveStaging);

    // History: what finished jobs leave behind, newest first
    JobHistory.FilePath = Path.Combine(root, "history.jsonl");
    var historyQueue = new JobQueue { QueuePerDisk = false };
    var historyJob = historyQueue.Enqueue(new CopyRequest([Path.Combine(src, "big.bin")], Path.Combine(root, "history-dst"), CopyMode.Copy), new CopyOptions());
    await historyJob.Completion!;
    for (var i = 0; i < 50 && !historyJob.IsFinished; i++)
        await Task.Delay(20);
    JobHistory.Append(JobHistory.FromJob(historyJob));
    JobHistory.Append(JobHistory.FromJob(lockedJob));
    var history = JobHistory.Load();
    Check(history.Count == 2 && history[0].Mode == CopyMode.Delete && history[0].Failed == 1 && history[0].Failures.Count == 1 && history[1] is { Mode: CopyMode.Copy, Files: 1, Bytes: > 3_000_000 },
        $"history: entries come back newest first with counts and errors ({history.Count})");
    JobHistory.Clear();
    Check(JobHistory.Load().Count == 0, "history: cleared");

    // Review 2026-10-28: two instances appending at once could interleave or double lines
    var sharedHistory = Path.Combine(root, "shared-history.jsonl");
    var writers = new[] { "first", "second" }.Select(tag => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
    {
        ArgumentList = { "--child-history", sharedHistory, tag },
        UseShellExecute = false,
        CreateNoWindow = true,
    })!).ToList();
    foreach (var writer in writers)
        writer.WaitForExit();
    var historyPath = JobHistory.FilePath;
    JobHistory.FilePath = sharedHistory;
    var sharedEntries = JobHistory.Load(1000);
    JobHistory.FilePath = historyPath;
    var sharedLines = File.ReadAllLines(sharedHistory);
    Check(sharedLines.Length == 400 && sharedEntries.Count == 400 && sharedEntries.Select(static e => e.Sources[0]).Distinct().Count() == 400,
        $"history: two processes appending at the same time give every entry exactly once, with no broken line ({sharedLines.Length} lines, {sharedEntries.Count} read)");

    // Trimming keeps the newest entries, through a temporary file and one rename (no mix of old and new after a crash)
    var bigHistory = Path.Combine(root, "big-history.jsonl");
    JobHistory.FilePath = bigHistory;
    var bulkyFailures = Enumerable.Range(0, 20).Select(static i => new HistoryFailure($@"C:\some\folder\file{i}.txt", new string('m', 200))).ToList();
    for (var i = 0; i < 1300; i++)
        JobHistory.Append(new HistoryEntry(DateTimeOffset.Now, CopyMode.Copy, JobState.Failed, false, "dst", [$"entry-{i}"], 1, 0, 0, 20, 0, 0, 0.1, bulkyFailures));
    var trimmed = JobHistory.Load(5000);
    var trimmedLines = File.ReadAllLines(bigHistory);
    JobHistory.FilePath = historyPath;
    Check(trimmedLines.Length < 1300 && trimmed.Count == trimmedLines.Length && trimmed[0].Sources[0] == "entry-1299"
          && !Directory.EnumerateFiles(root, "big-history.jsonl.*.tmp").Any(),
        $"history: trimming keeps the newest entries whole and leaves no temporary file ({trimmedLines.Length} lines kept)");

    // Settings export and import
    var transferDir = Path.Combine(root, "settings-transfer");
    Directory.CreateDirectory(transferDir);
    var exported = new SettingsSnapshot(new AppSettings { DefaultConflict = ConflictPolicy.KeepBoth, Verify = true, QueuePerDisk = false, CloseWhenDone = false },
        "en-US", ExplorerIntegration: false, DeleteIntegration: true);
    var dialogShows = new SettingsSnapshot(new AppSettings(), "de-DE", ExplorerIntegration: true, DeleteIntegration: false);
    var exportFile = Path.Combine(transferDir, "Nax-Copy-Settings.json");
    SettingsTransfer.Export(exportFile, exported);
    var imported = SettingsTransfer.Import(exportFile, dialogShows);
    Check(imported.Settings is { DefaultConflict: ConflictPolicy.KeepBoth, Verify: true, QueuePerDisk: false, CloseWhenDone: false }
          && imported is { Language: "en-US", ExplorerIntegration: false, DeleteIntegration: true }
          && Directory.GetFiles(transferDir).Length == 1,
        "settings: an export imports back to exactly the same settings, and no temporary file is left");
    var partialImport = SettingsTransfer.Parse("""{"Format":"Nax-Copy settings","Version":1,"Verify":true}""", dialogShows);
    Check(partialImport.Settings is { Verify: true, DefaultConflict: ConflictPolicy.Ask, QueuePerDisk: true, CloseWhenDone: true }
          && partialImport is { Language: "de-DE", ExplorerIntegration: true, DeleteIntegration: false },
        "settings: a value the file leaves out keeps what the dialog shows");
    SettingsImportError? Refused(string json)
    {
        try { SettingsTransfer.Parse(json, dialogShows); return null; }
        catch (SettingsImportException ex) { return ex.Error; }
    }
    Check(Refused("""{"Mode":0,"Destination":"C:\\x","Sources":[]}""") == SettingsImportError.NotSettings && Refused("not json") == SettingsImportError.NotSettings,
        "settings: an unrelated JSON file or a broken file is refused as not a settings export");
    Check(Refused("""{"Format":"Nax-Copy settings","Version":2,"Verify":true}""") == SettingsImportError.NewerVersion
          && Refused("""{"Format":"Nax-Copy settings","Verify":true}""") == SettingsImportError.NoVersion,
        "settings: a file from a newer Nax-Copy or without a version is refused, not half applied");
    Check(Refused("""{"Format":"Nax-Copy settings","Version":1,"DefaultConflict":"DeleteEverything"}""") == SettingsImportError.UnknownConflictPolicy
          && Refused("""{"Format":"Nax-Copy settings","Version":1,"DefaultConflict":7}""") == SettingsImportError.NotSettings
          && Refused("""{"Format":"Nax-Copy settings","Version":1,"Language":"xx-XX"}""") == SettingsImportError.UnknownLanguage,
        "settings: an unknown conflict choice or language refuses the whole file");
    // Review 2026-10-28: "Skip, Overwrite" became "replace if newer", and misspelled or doubled properties were ignored
    Check(Refused("""{"Format":"Nax-Copy settings","Version":1,"DefaultConflict":"Skip, Overwrite"}""") == SettingsImportError.UnknownConflictPolicy
          && Refused("""{"Format":"Nax-Copy settings","Version":1,"DefaultConflict":"overwrite"}""") == SettingsImportError.UnknownConflictPolicy,
        "settings: a combined or wrongly written conflict choice is refused, not read as another policy");
    Check(Refused("""{"Format":"Nax-Copy settings","Version":1,"verify":true}""") == SettingsImportError.NotSettings
          && Refused("""{"Format":"Nax-Copy settings","Version":1,"Evil":1}""") == SettingsImportError.NotSettings
          && Refused("""{"Format":"Nax-Copy settings","Version":1,"Verify":true,"Verify":false}""") == SettingsImportError.NotSettings,
        "settings: a misspelled, unknown or doubled property refuses the file instead of being ignored");
    Check(Refused("""{"Format":"Nax-Copy settings","Version":1.0}""") == SettingsImportError.NoVersion
          && Refused("""{"Format":"Nax-Copy settings","Version":2,"SomethingNew":true}""") == SettingsImportError.NewerVersion,
        "settings: a version that isn't a whole number is no version, and a newer file is reported as newer even with new properties");
    var hugeFile = Path.Combine(transferDir, "huge.json");
    File.WriteAllText(hugeFile, new string(' ', 100_000));
    SettingsImportError? hugeError = null;
    try { SettingsTransfer.Import(hugeFile, dialogShows); } catch (SettingsImportException ex) { hugeError = ex.Error; }
    Check(hugeError == SettingsImportError.TooLarge, "settings: a file far larger than an export is refused unread");

    // Scheduled syncs
    var syncRoot = Path.Combine(root, "sync");
    var syncSource = Path.Combine(syncRoot, "Documents");
    var syncTarget = Path.Combine(syncRoot, "Cloud");
    Directory.CreateDirectory(Path.Combine(syncSource, "sub"));
    Directory.CreateDirectory(syncTarget);
    File.WriteAllText(Path.Combine(syncSource, "a.txt"), "a");
    File.WriteAllText(Path.Combine(syncSource, "sub", "b.txt"), "b");
    var syncSchedule = new SyncSchedule { Name = "Documents to the cloud", Sources = [syncSource], Destination = syncTarget, Time = new TimeOnly(21, 30), Days = [DayOfWeek.Monday, DayOfWeek.Friday] };
    Check(ScheduledSync.Problem(syncSchedule) is null
          && ScheduledSync.Problem(new SyncSchedule { Name = "x", Sources = [syncSource], Destination = Path.Combine(syncSource, "backup") }) == ScheduleProblem.DestinationInsideSource
          && ScheduledSync.Problem(new SyncSchedule { Name = "x", Sources = [Path.Combine(syncTarget, "inner")], Destination = syncTarget }) == ScheduleProblem.SourceInsideDestination
          && ScheduledSync.Problem(new SyncSchedule { Name = "x", Sources = [syncSource], Destination = syncTarget, Days = [] }) == ScheduleProblem.NoDays
          && ScheduledSync.Problem(new SyncSchedule { Name = " ", Sources = [syncSource], Destination = syncTarget }) == ScheduleProblem.NoName,
        "schedule: a complete one passes, one that would copy into itself or has no day or name is refused");
    var taskXml = System.Xml.Linq.XDocument.Parse(ScheduledSync.TaskXml(syncSchedule, @"C:\Program Files\Nax-Copy\Nax-Copy.exe", new DateTime(2026, 10, 30)));
    System.Xml.Linq.XNamespace taskNs = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    var taskDays = taskXml.Descendants(taskNs + "DaysOfWeek").Single().Elements().Select(static e => e.Name.LocalName).ToList();
    Check(taskDays.SequenceEqual(["Monday", "Friday"]) && taskXml.Descendants(taskNs + "StartBoundary").Single().Value == "2026-10-30T21:30:00"
          && taskXml.Descendants(taskNs + "StartWhenAvailable").Single().Value == "true" && taskXml.Descendants(taskNs + "LogonType").Single().Value == "InteractiveToken"
          && taskXml.Descendants(taskNs + "RunLevel").Single().Value == "LeastPrivilege"
          && taskXml.Descendants(taskNs + "Arguments").Single().Value == $"--run-schedule {syncSchedule.Id}",
        "schedule: the Windows task runs at the chosen time and days, as the user without administrator rights, and catches up a missed run");
    var schedulesPath = ScheduleStore.FilePath;
    ScheduleStore.FilePath = Path.Combine(syncRoot, "schedules.json");
    ScheduleStore.Save([syncSchedule]);
    var storedSchedules = ScheduleStore.Load();
    ScheduleStore.FilePath = schedulesPath;
    Check(storedSchedules is [{ } stored] && stored.Id == syncSchedule.Id && stored.Time == syncSchedule.Time && stored.Days.SequenceEqual(syncSchedule.Days) && stored.Sources.SequenceEqual(syncSchedule.Sources),
        "schedule: saved schedules load back unchanged");
    // Review 2026-10-30: an unreadable file looked like "no schedules", and the next save replaced them all
    ScheduleStore.FilePath = Path.Combine(syncRoot, "broken-schedules.json");
    File.WriteAllText(ScheduleStore.FilePath, "{ not json");
    var unreadableSchedules = ScheduleStore.TryLoad();
    ScheduleStore.FilePath = Path.Combine(syncRoot, "missing-schedules.json");
    var missingSchedules = ScheduleStore.TryLoad();
    ScheduleStore.FilePath = schedulesPath;
    Check(unreadableSchedules is null && missingSchedules is { Count: 0 }, "schedule: an unreadable schedules file is reported as unreadable, a missing one as empty");
    // 2026-10-30: several sources go in under their names, so two of one name, or one inside another, are refused
    Check(ScheduledSync.Problem(new SyncSchedule { Name = "x", Sources = [Path.Combine(root, "a", "Docs"), Path.Combine(root, "b", "Photos")], Destination = syncTarget }) is null
          && ScheduledSync.Problem(new SyncSchedule { Name = "x", Sources = [Path.Combine(root, "a", "Docs"), Path.Combine(root, "b", "docs")], Destination = syncTarget }) == ScheduleProblem.SameName
          && ScheduledSync.Problem(new SyncSchedule { Name = "x", Sources = [Path.Combine(root, "a"), Path.Combine(root, "a", "Docs")], Destination = syncTarget }) == ScheduleProblem.SourceInsideSource
          && ScheduledSync.Problem(new SyncSchedule { Name = "x", Sources = [syncSource], Destination = syncTarget, ExcludedFolders = ["$Temp", "cache*"] }) is null
          && ScheduledSync.Problem(new SyncSchedule { Name = "x", Sources = [syncSource], Destination = syncTarget, ExcludedFolders = [@"sub\$Temp"] }) == ScheduleProblem.InvalidExcludedFolder
          && ScheduledSync.Problem(new SyncSchedule { Name = "x", Sources = [syncSource], Destination = syncTarget, ExcludedFolders = ["*"] }) == ScheduleProblem.InvalidExcludedFolder,
        "schedule: several sources pass, two of the same name or one inside another are refused, and a left-out folder must be a plain name that isn't only wildcards");
    File.SetAttributes(syncSource, FileAttributes.Directory | FileAttributes.Hidden); // like a drive root, which is hidden and system
    result = await new CopyJob(ScheduledSync.Request(syncSchedule), ScheduledSync.CreateOptions(new AppSettings())).RunAsync();
    var firstSync = result.FilesCopied;
    var targetHidden = (File.GetAttributes(syncTarget) & FileAttributes.Hidden) != 0;
    File.SetAttributes(syncSource, FileAttributes.Directory);
    Check(!targetHidden, "schedule: the destination folder keeps its own attributes and doesn't become hidden like its source");
    File.Delete(Path.Combine(syncSource, "a.txt")); // deleted in the source after the first run
    File.WriteAllText(Path.Combine(syncSource, "sub", "b.txt"), "b, edited and longer");
    result = await new CopyJob(ScheduledSync.Request(syncSchedule), ScheduledSync.CreateOptions(new AppSettings())).RunAsync();
    Check(firstSync == 2 && result.FilesCopied == 1 && result.Failures.Count == 0 && File.ReadAllText(Path.Combine(syncTarget, "a.txt")) == "a"
          && File.ReadAllText(Path.Combine(syncTarget, "sub", "b.txt")) == "b, edited and longer" && !Directory.Exists(Path.Combine(syncTarget, "Documents")),
        $"schedule: the destination becomes the copy of the folder (no extra level), the second run copies only the changed file, and a file deleted in the source stays at the destination ({firstSync} then {result.FilesCopied} copied)");
    // 2026-10-30: folders and files together, with $Temp left out at any depth (the owner's example F:\Obsidian\$Temp)
    var vault = Path.Combine(syncRoot, "Obsidian");
    var looseFile = Path.Combine(syncRoot, "todo.txt");
    Directory.CreateDirectory(Path.Combine(vault, "$Temp"));
    Directory.CreateDirectory(Path.Combine(vault, "Notes", "$temp"));
    File.WriteAllText(Path.Combine(vault, "note.md"), "n");
    File.WriteAllText(Path.Combine(vault, "$Temp", "scratch.md"), "s");
    File.WriteAllText(Path.Combine(vault, "Notes", "$temp", "scratch.md"), "s");
    File.WriteAllText(Path.Combine(vault, "Notes", "kept.md"), "k");
    File.WriteAllText(looseFile, "t");
    // Review 2026-10-30: a left-out name that is a junction counted as a skipped link, so the run failed
    Directory.CreateDirectory(Path.Combine(vault, "Archive"));
    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(vault, "Archive", "$Temp")}\" \"{syncSource}\"") { CreateNoWindow = true, UseShellExecute = false })!.WaitForExit();
    var severalTarget = Path.Combine(syncRoot, "Several");
    var severalSchedule = new SyncSchedule { Name = "Vault and list", Sources = [vault, looseFile], Destination = severalTarget, ExcludedFolders = ["$Temp"] };
    result = await new CopyJob(ScheduledSync.Request(severalSchedule), ScheduledSync.CreateOptions(new AppSettings())).RunAsync();
    Check(result.FilesCopied == 3 && result.Failures.Count == 0 && File.Exists(Path.Combine(severalTarget, "Obsidian", "note.md"))
          && File.Exists(Path.Combine(severalTarget, "Obsidian", "Notes", "kept.md")) && File.ReadAllText(Path.Combine(severalTarget, "todo.txt")) == "t"
          && !Directory.Exists(Path.Combine(severalTarget, "Obsidian", "$Temp")) && !Directory.Exists(Path.Combine(severalTarget, "Obsidian", "Notes", "$temp")),
        $"schedule: several folders and files each go in under their own name, and a left-out folder name is skipped at every depth without counting as a failure, also when it is a junction ({result.FilesCopied} copied, {result.Failures.Count} failed)");
    // Review 2026-10-30: adding or removing a source moved where the existing copy landed
    Check(ScheduledSync.Problem(new SyncSchedule { Name = "x", Sources = [vault, looseFile], Destination = severalTarget, ContentsOnly = true }) == ScheduleProblem.SingleFolderLayout
          && ScheduledSync.Request(new SyncSchedule { Sources = [vault], Destination = severalTarget, ContentsOnly = false }).ContentsOnly == false
          && ScheduledSync.Request(new SyncSchedule { Sources = [vault, looseFile], Destination = severalTarget }).ContentsOnly == false,
        "schedule: one that copies a folder's contents straight into the destination refuses a second source, and one with its sources under their names keeps that with a single source left");
    // Review 2026-10-30: "Sources": null in a hand-edited file made the checks throw
    var nullLists = System.Text.Json.JsonSerializer.Deserialize<List<SyncSchedule>>("""[{"Name":"x","Sources":null,"ExcludedFolders":null,"Days":null}]""")!;
    Check(ScheduledSync.Problem(nullLists[0]) == ScheduleProblem.NoSources && nullLists[0].ExcludedFolders.Count == 0 && nullLists[0].Days.Count == 0,
        "schedule: lists written as null in the schedules file count as empty instead of crashing the check");
    Check(CopyPlanner.ItemName(@"E:\") == "E" && CopyPlanner.ItemName(@"\\server\share") == "share" && CopyPlanner.ItemName(@"\\server\share\") == "share" && CopyPlanner.ItemName(@"C:\Data\Docs\") == "Docs",
        "paths: a drive root is named by its letter and a share root by its share name, never by its full path");
    Check(ScheduledSync.Request(new SyncSchedule { Sources = [vault], Destination = severalTarget, ExcludedFolders = ["$Temp"] }) is { ContentsOnly: true, ExcludedFolderNames: ["$Temp"] }
          && CopyPlanner.Plan(new CopyRequest([vault], severalTarget, CopyMode.Copy) { ContentsOnly = true, ExcludedFolderNames = ["Obsid*"] }) is { } rootPlan
          && rootPlan.Directories[0].Source == vault && rootPlan.Files.Any(f => f.Source == Path.Combine(vault, "note.md")),
        "schedule: a single folder still goes straight into the destination, and a left-out name never skips the chosen folder itself");
    // Review 2026-10-30: a retry read the unreadable source folder again and gave the destination its attributes
    var syncPlan = CopyPlanner.Plan(ScheduledSync.Request(syncSchedule));
    var syncRetry = CopyPlan.ForRetry(syncPlan, [new ItemFailure(syncSource, syncPlan.Destination, "Access is denied.", 5)]);
    Check(syncRetry.Directories.Count(d => string.Equals(d.Target, syncPlan.Destination, StringComparison.OrdinalIgnoreCase)) >= 2
          && syncRetry.Directories.Where(d => string.Equals(d.Target, syncPlan.Destination, StringComparison.OrdinalIgnoreCase)).All(static d => d.KeepTarget),
        "schedule: a source folder read again on retry still leaves the destination folder's own attributes alone");
    var moveRefused = false;
    try
    {
        CopyPlanner.Plan(new CopyRequest([vault], severalTarget, CopyMode.Move) { ExcludedFolderNames = ["$Temp"] });
    }
    catch (ArgumentException)
    {
        moveRefused = true;
    }
    Check(moveRefused && Directory.Exists(Path.Combine(vault, "$Temp")), "schedule: a move with left-out folders is refused before anything happens, because it would leave the source half moved");

    // Review 2026-10-28: "Nax-Copy.exe delete D:" deleted the content of the current folder on D:
    Check(PathNames.IsDriveRelative("D:") && PathNames.IsDriveRelative("D:folder") && !PathNames.IsDriveRelative(@"D:\folder") && !PathNames.IsDriveRelative(@"\\server\share"),
        "paths: \"D:\" and \"D:folder\" count as relative to an invisible current folder, \"D:\\folder\" doesn't");
    var driveRelativeSource = Path.GetPathRoot(root)![..2] + "NaxCopySmokeDoesNotMatter";
    result = await Run(new CopyRequest([driveRelativeSource], Path.Combine(root, "drive-relative-dst"), CopyMode.Copy));
    Check(result.Failures.Count == 1 && result.Failures[0].Kind == FailureKind.NotFullPath && (!Directory.Exists(Path.Combine(root, "drive-relative-dst")) || !Directory.EnumerateFileSystemEntries(Path.Combine(root, "drive-relative-dst")).Any()),
        "paths: a copy from a drive-relative path is refused and copies nothing");

    // 2026-10-22: a PDF the browser still held was taken for "needs administrator rights" (UAC prompt), and the
    // elevated move then failed to delete it after one second of retries.
    var inUse = Path.Combine(root, "in-use.pdf");
    File.WriteAllText(inUse, "downloaded a moment ago");
    using (File.Open(inUse, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        Check(FolderAccess.CanDelete(inUse) && !FolderAccess.NeedsElevation(new CopyRequest([inUse], Path.Combine(root, "in-use-dst"), CopyMode.Move)),
            "a file in use doesn't count as needing administrator rights");
    }
    var inUseDst = Path.Combine(otherRoot ?? root, "in-use-dst"); // another drive, as in the real case (C: to D:), so it is copy + verify + delete
    var released = new CopyJob(new CopyRequest([inUse], inUseDst, CopyMode.Move), new CopyOptions { SourceInUseWait = TimeSpan.FromSeconds(10) });
    var holder = File.Open(inUse, FileMode.Open, FileAccess.Read, FileShare.Read);
    var releasedRun = released.RunAsync();
    await Task.Delay(1500);
    holder.Dispose();
    result = await releasedRun;
    Check(result.Failures.Count == 0 && !File.Exists(inUse) && File.Exists(Path.Combine(inUseDst, "in-use.pdf")),
        $"move: an original that is let go after 1.5 s is deleted ({result.Failures.FirstOrDefault()?.Message})");
    File.WriteAllText(inUse, "held the whole time");
    using (File.Open(inUse, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        result = await new CopyJob(new CopyRequest([inUse], inUseDst + "2", CopyMode.Move), new CopyOptions { SourceInUseWait = TimeSpan.FromSeconds(1) }).RunAsync();
    }
    Check(result.Failures is [{ Kind: FailureKind.SourceNotDeleted, ErrorCode: 32 } held] && held.Detail == ItemFailure.SystemText(32) && File.Exists(inUse),
        $"move: an original held the whole time is reported as such, in Windows' language ({result.Failures.FirstOrDefault()?.Detail})");

    // Review 2026-10-27: "Retry failed" replaced the user's own file at the target without asking, because a file
    // can fail (source in use) before its conflict check, and the retry forced "replace".
    var retryOwn = Path.Combine(root, "retry-own");
    Directory.CreateDirectory(Path.Combine(retryOwn, "dst"));
    File.WriteAllText(Path.Combine(retryOwn, "doc.txt"), "SOURCE VERSION");
    File.WriteAllText(Path.Combine(retryOwn, "dst", "doc.txt"), "USER VERSION");
    var retryQueue = new JobQueue { QueuePerDisk = false };
    var asksFirst = 0;
    QueuedJob retryFirst;
    using (File.Open(Path.Combine(retryOwn, "doc.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        retryFirst = retryQueue.Enqueue(new CopyRequest([Path.Combine(retryOwn, "doc.txt")], Path.Combine(retryOwn, "dst"), CopyMode.Copy),
            new CopyOptions { RetryDelay = TimeSpan.FromMilliseconds(50) },
            (_, _) => { Interlocked.Increment(ref asksFirst); return Task.FromResult(new ConflictResolution(ConflictAction.Skip, false)); });
        await retryFirst.Completion!;
        for (var i = 0; i < 50 && !retryFirst.IsFinished; i++)
            await Task.Delay(20);
    }
    var asksRetry = 0;
    var retrySecond = retryQueue.EnqueueRetry(retryFirst, new CopyOptions(),
        (_, _) => { Interlocked.Increment(ref asksRetry); return Task.FromResult(new ConflictResolution(ConflictAction.Skip, false)); });
    await retrySecond!.Completion!;
    Check(File.ReadAllText(Path.Combine(retryOwn, "dst", "doc.txt")) == "USER VERSION" && (asksFirst + asksRetry) >= 1,
        $"retry: an existing file the job didn't create is not replaced without asking (asked {asksFirst} + {asksRetry})");

    // ... while a copy the job made itself (its original couldn't be deleted) is replaced on retry without a question
    var ownMove = Path.Combine(root, "retry-own-move");
    Directory.CreateDirectory(ownMove);
    File.WriteAllText(Path.Combine(ownMove, "moved.txt"), "content");
    var ownMoveDst = Path.Combine(otherRoot ?? root, "retry-own-move-dst");
    QueuedJob ownFirst;
    using (File.Open(Path.Combine(ownMove, "moved.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        ownFirst = retryQueue.Enqueue(new CopyRequest([Path.Combine(ownMove, "moved.txt")], ownMoveDst, CopyMode.Move), new CopyOptions { SourceInUseWait = TimeSpan.FromMilliseconds(300) });
        await ownFirst.Completion!;
        for (var i = 0; i < 50 && !ownFirst.IsFinished; i++)
            await Task.Delay(20);
    }
    var asksOwn = 0;
    var ownRetry = retryQueue.EnqueueRetry(ownFirst, new CopyOptions(),
        (_, _) => { Interlocked.Increment(ref asksOwn); return Task.FromResult(new ConflictResolution(ConflictAction.Skip, false)); });
    result = await ownRetry!.Completion!;
    Check(otherRoot is null || (asksOwn == 0 && result.Failures.Count == 0 && !File.Exists(Path.Combine(ownMove, "moved.txt")) && File.Exists(Path.Combine(ownMoveDst, "moved.txt"))),
        $"retry: the job's own copy is replaced without a question and the move finishes ({asksOwn} asked, {result.Failures.FirstOrDefault()?.Message})");

    // Review 2026-10-27: a copy killed half way left a full-size damaged file under the real name, which a later
    // "replace if newer" kept. Now a large file is written under a temporary name and renamed at the end.
    var killedDst = Path.Combine(root, "killed-dst");
    Directory.CreateDirectory(killedDst);
    var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
    {
        ArgumentList = { "--child-copy", Path.Combine(bigVerify, "large.bin"), killedDst },
        UseShellExecute = false,
        CreateNoWindow = true,
    })!;
    var sawTemporary = false;
    for (var i = 0; i < 3000 && !child.HasExited && !sawTemporary; i++)
    {
        sawTemporary = Directory.EnumerateFiles(killedDst, "large.bin.naxcopy-*.tmp").Any();
        if (!sawTemporary)
            await Task.Delay(1);
    }
    if (!child.HasExited)
        child.Kill();
    child.WaitForExit();
    Check(sawTemporary && !File.Exists(Path.Combine(killedDst, "large.bin")),
        "killed copy: a large file stopped half way leaves nothing under its real name");
    result = await Run(new CopyRequest([Path.Combine(bigVerify, "large.bin")], killedDst, CopyMode.Copy), new CopyOptions { Conflict = ConflictPolicy.OverwriteIfNewer, Verify = true });
    Check(result.FilesCopied == 1 && result.FilesVerified == 1 && !Directory.EnumerateFiles(killedDst, "*.naxcopy-*.tmp").Any(),
        "killed copy: the next run copies the file completely and removes the leftover temporary file");

    // Review 2026-10-27: replacing a.txt destroyed a user's own file named "a.txt.naxcopy-tmp" (the old fixed temporary name)
    var tmpNames = Path.Combine(root, "tmp-names");
    Directory.CreateDirectory(Path.Combine(tmpNames, "dst"));
    File.WriteAllText(Path.Combine(tmpNames, "a.txt"), "new");
    File.WriteAllText(Path.Combine(tmpNames, "dst", "a.txt"), "old");
    File.WriteAllText(Path.Combine(tmpNames, "dst", "a.txt.naxcopy-tmp"), "the user's own file");
    result = await Run(new CopyRequest([Path.Combine(tmpNames, "a.txt")], Path.Combine(tmpNames, "dst"), CopyMode.Copy), new CopyOptions { Conflict = ConflictPolicy.Overwrite });
    Check(File.ReadAllText(Path.Combine(tmpNames, "dst", "a.txt")) == "new" && File.ReadAllText(Path.Combine(tmpNames, "dst", "a.txt.naxcopy-tmp")) == "the user's own file",
        "replace: a user file with a name like the temporary file stays untouched");

    // Review 2026-10-27: a folder replaced by a junction after planning made the delete remove an outside folder's files
    var swapTree = Path.Combine(root, "delete-swap");
    Directory.CreateDirectory(Path.Combine(swapTree, "X"));
    for (var i = 0; i < 5; i++)
        File.WriteAllText(Path.Combine(swapTree, "X", $"f{i}.txt"), "inside");
    var outsideFolder = Path.Combine(root, "delete-swap-outside");
    Directory.CreateDirectory(outsideFolder);
    for (var i = 0; i < 5; i++)
        File.WriteAllText(Path.Combine(outsideFolder, $"f{i}.txt"), "outside, must survive");
    var swapJob = new CopyJob(new CopyRequest([swapTree], "", CopyMode.Delete), new CopyOptions());
    swapJob.Pause();
    var swapRun = swapJob.RunAsync();
    for (var i = 0; i < 500 && swapJob.Progress.Snapshot().TotalFiles == 0; i++)
        await Task.Delay(10);
    Directory.Move(Path.Combine(swapTree, "X"), Path.Combine(root, "delete-swap-real-X"));
    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(swapTree, "X")}\" \"{outsideFolder}\"") { CreateNoWindow = true, UseShellExecute = false })!.WaitForExit();
    swapJob.Resume();
    result = await swapRun;
    Check(Directory.EnumerateFiles(outsideFolder).Count() == 5 && result.Failures.Any(static f => f.Kind == FailureKind.FolderChanged),
        $"delete: a folder swapped for a junction after planning keeps the outside files ({Directory.EnumerateFiles(outsideFolder).Count()} left, {result.Failures.FirstOrDefault()?.Kind})");
    if (Directory.Exists(Path.Combine(swapTree, "X")))
        Directory.Delete(Path.Combine(swapTree, "X")); // the junction itself

    // Review 2026-10-27: a job cancelled at the moment it was started showed as "Failed"
    var cancelQueue = new JobQueue { QueuePerDisk = false };
    var cancelledEarly = cancelQueue.Enqueue(new CopyRequest([src], Path.Combine(root, "cancel-early"), CopyMode.Copy), new CopyOptions());
    cancelQueue.Cancel(cancelledEarly);
    for (var i = 0; i < 200 && !cancelledEarly.IsFinished; i++)
        await Task.Delay(20);
    await Task.Delay(200);
    Check(cancelledEarly.Result?.State == JobState.Cancelled, $"queue: a job cancelled as it starts shows as cancelled, not failed ({cancelledEarly.Result?.State})");

    // Review 2026-10-17: retry deleted a file that was created after the first attempt. Now: only what failed.
    var retryScope = Path.Combine(root, "delete-retry-scope");
    Directory.CreateDirectory(Path.Combine(retryScope, "inner"));
    File.WriteAllText(Path.Combine(retryScope, "inner", "busy.txt"), "in use");
    File.WriteAllText(Path.Combine(retryScope, "inner", "other.txt"), "deleted the first time");
    QueuedJob scopeJob;
    using (File.Open(Path.Combine(retryScope, "inner", "busy.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        scopeJob = queueForDelete.Enqueue(new CopyRequest([retryScope], "", CopyMode.Delete), new CopyOptions { RetryDelay = TimeSpan.FromMilliseconds(50) });
        await scopeJob.Completion!;
        for (var i = 0; i < 50 && !scopeJob.IsFinished; i++)
            await Task.Delay(50);
    }
    File.WriteAllText(Path.Combine(retryScope, "inner", "new.txt"), "created after the first attempt");
    var scopeRequest = JobQueue.DeleteRetryRequest(scopeJob);
    Check(scopeRequest is { Sources.Count: 1 } && scopeRequest.Sources[0].EndsWith("busy.txt") && scopeRequest.RemoveIfEmpty.SequenceEqual([Path.Combine(retryScope, "inner"), retryScope]),
        $"delete retry: only the failed item, then its folders if empty ({string.Join(", ", scopeRequest?.Sources ?? [])})");
    var scopeRetry = queueForDelete.EnqueueRetry(scopeJob, new CopyOptions());
    await scopeRetry!.Completion!;
    for (var i = 0; i < 50 && !scopeRetry.IsFinished; i++)
        await Task.Delay(50);
    Check(!File.Exists(Path.Combine(retryScope, "inner", "busy.txt")) && File.Exists(Path.Combine(retryScope, "inner", "new.txt"))
          && scopeRetry.Result is { Failures: [{ ErrorCode: 145 } kept] } && kept.Source == Path.Combine(retryScope, "inner"),
        "delete retry: the failed file goes, a file created since stays, and its folder is reported as not empty");

    // Review 2026-10-28: a folder that failed as "not empty" or was left by Explorer was retried as a whole, with
    // whatever had been put into it since
    var keptByExplorer = Path.Combine(root, "delete-retry-kept");
    Directory.CreateDirectory(Path.Combine(keptByExplorer, "a"));
    File.WriteAllText(Path.Combine(keptByExplorer, "keep.txt"), "not selected");
    File.WriteAllText(Path.Combine(keptByExplorer, "a", "busy.txt"), "in use");
    QueuedJob keptJob;
    using (File.Open(Path.Combine(keptByExplorer, "a", "busy.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        keptJob = queueForDelete.Enqueue(new CopyRequest([Path.Combine(keptByExplorer, "a")], keptByExplorer, CopyMode.Delete),
            new CopyOptions { RetryDelay = TimeSpan.FromMilliseconds(50), ExplorerIdleTimeout = TimeSpan.FromSeconds(1) });
        await keptJob.Completion!;
        for (var i = 0; i < 50 && !keptJob.IsFinished; i++)
            await Task.Delay(50);
    }
    var keptRequest = JobQueue.DeleteRetryRequest(keptJob);
    var keptRetry = queueForDelete.EnqueueRetry(keptJob, new CopyOptions());
    await keptRetry!.Completion!;
    for (var i = 0; i < 50 && !keptRetry.IsFinished; i++)
        await Task.Delay(50);
    Check(keptRequest is not null && !keptRequest.Sources.Contains(keptByExplorer, StringComparer.OrdinalIgnoreCase) && keptRequest.RemoveIfEmpty.Contains(keptByExplorer)
          && File.Exists(Path.Combine(keptByExplorer, "keep.txt")) && !Directory.Exists(Path.Combine(keptByExplorer, "a")),
        $"delete retry: a folder left with other content is only removed if empty, and that content stays ({string.Join(", ", keptRequest?.Sources ?? [])})");

    // Review 2026-10-28: with nothing but such a folder left, "Retry" did nothing, even after the user cleared it
    var onlyKept = Path.Combine(root, "delete-retry-only-kept");
    Directory.CreateDirectory(Path.Combine(onlyKept, "a"));
    File.WriteAllText(Path.Combine(onlyKept, "keep.txt"), "not selected");
    File.WriteAllText(Path.Combine(onlyKept, "a", "x.txt"), "x");
    var onlyKeptJob = queueForDelete.Enqueue(new CopyRequest([Path.Combine(onlyKept, "a")], onlyKept, CopyMode.Delete),
        new CopyOptions { ExplorerIdleTimeout = TimeSpan.FromSeconds(1) });
    await onlyKeptJob.Completion!;
    for (var i = 0; i < 50 && !onlyKeptJob.IsFinished; i++)
        await Task.Delay(50);
    File.Delete(Path.Combine(onlyKept, "keep.txt")); // the user clears what was left
    var onlyKeptRetry = queueForDelete.EnqueueRetry(onlyKeptJob, new CopyOptions());
    if (onlyKeptRetry is not null)
    {
        await onlyKeptRetry.Completion!;
        for (var i = 0; i < 50 && !onlyKeptRetry.IsFinished; i++)
            await Task.Delay(50);
    }
    Check(onlyKeptJob.Result is { Failures: [{ Kind: FailureKind.FolderLeftByExplorer }] } && onlyKeptRetry is { Request.Sources.Count: 0, Result.Failures.Count: 0 } && !Directory.Exists(onlyKept),
        "delete retry: a retry of nothing but a folder left with other content removes it once the user has emptied it");
    File.Delete(Path.Combine(retryScope, "inner", "new.txt"));

    // Review 2026-10-17: a folder that can't be read was skipped silently and showed up as its parent's "not empty"
    var unreadableTree = Path.Combine(root, "delete-unreadable");
    var unreadable = Path.Combine(unreadableTree, "locked-folder");
    Directory.CreateDirectory(unreadable);
    File.WriteAllText(Path.Combine(unreadable, "hidden-inside.txt"), "x");
    File.WriteAllText(Path.Combine(unreadableTree, "plain.txt"), "x");
    var denyList = new DirectoryInfo(unreadable).GetAccessControl();
    denyList.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(me, System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny));
    new DirectoryInfo(unreadable).SetAccessControl(denyList);
    result = await new CopyJob(new CopyRequest([unreadableTree], "", CopyMode.Delete)).RunAsync();
    var allowAgain = new DirectoryInfo(unreadable).GetAccessControl(); allowAgain.PurgeAccessRules(me); new DirectoryInfo(unreadable).SetAccessControl(allowAgain);
    Check(result.Failures.Count == 1 && result.Failures[0].Source == unreadable && result.Failures[0].ErrorCode == 5 && !File.Exists(Path.Combine(unreadableTree, "plain.txt")),
        $"delete: an unreadable folder is reported as itself, access denied ({result.Failures.FirstOrDefault()?.Source}: {result.Failures.FirstOrDefault()?.Message})");

    // Retry of a copy whose folder couldn't be read while planning: the folder is read again
    var unreadableCopy = Path.Combine(root, "copy-unreadable");
    Directory.CreateDirectory(Path.Combine(unreadableCopy, "closed"));
    File.WriteAllText(Path.Combine(unreadableCopy, "closed", "inside.txt"), "x");
    var denyCopy = new DirectoryInfo(Path.Combine(unreadableCopy, "closed")).GetAccessControl();
    denyCopy.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(me, System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny));
    new DirectoryInfo(Path.Combine(unreadableCopy, "closed")).SetAccessControl(denyCopy);
    var copyQueue = new JobQueue { QueuePerDisk = false };
    var firstCopy = copyQueue.Enqueue(new CopyRequest([unreadableCopy], Path.Combine(root, "copy-unreadable-dst"), CopyMode.Copy), new CopyOptions());
    await firstCopy.Completion!;
    for (var i = 0; i < 50 && !firstCopy.IsFinished; i++)
        await Task.Delay(50);
    var openAgain = new DirectoryInfo(Path.Combine(unreadableCopy, "closed")).GetAccessControl(); openAgain.PurgeAccessRules(me); new DirectoryInfo(Path.Combine(unreadableCopy, "closed")).SetAccessControl(openAgain);
    var copyRetry = copyQueue.EnqueueRetry(firstCopy, new CopyOptions());
    await copyRetry!.Completion!;
    Check(firstCopy.Result is { Failures.Count: 1 } && File.Exists(Path.Combine(root, "copy-unreadable-dst", "copy-unreadable", "closed", "inside.txt")),
        "copy retry: a folder that couldn't be read is read again and copied");

    // Recycle Bin item: content ($R…) and then its record ($I…); other items' records stay. A real bin sits at the
    // root of a drive, so the test bin is at the root of a SUBST letter.
    var binVolume = Path.Combine(root, "bin-volume");
    var fakeBinBackup = Path.Combine(root, "backup", "$RECYCLE.BIN", "S-1-5-21-test");
    void MakeBinItems(string bin)
    {
        Directory.CreateDirectory(Path.Combine(bin, "$RTEST01", "inner"));
        File.WriteAllText(Path.Combine(bin, "$RTEST01", "inner", "a.txt"), "a");
        File.WriteAllText(Path.Combine(bin, "$ITEST01"), "record");
        File.WriteAllText(Path.Combine(bin, "$IOTHER2"), "someone else's record");
    }
    Directory.CreateDirectory(binVolume);
    var binLetter = Enumerable.Range('M', 14).Select(static c => $"{(char)c}:").First(static d => !Directory.Exists(d + "\\"));
    void SubstBin(string arguments) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("subst.exe", arguments) { CreateNoWindow = true, UseShellExecute = false })!.WaitForExit();
    SubstBin($"{binLetter} \"{binVolume}\"");
    try
    {
        var fakeBin = Path.Combine(binLetter + "\\", "$RECYCLE.BIN", "S-1-5-21-test");
        MakeBinItems(fakeBin);
        Check(CopyJob.RecycleBinRecord(Path.Combine(fakeBin, "$RTEST01")) == Path.Combine(fakeBin, "$ITEST01") && CopyJob.RecycleBinRecord(Path.Combine(root, "plain", "$Rnot")) is null,
            "recycle bin: record path of a bin item, none elsewhere");
        result = await new CopyJob(new CopyRequest([Path.Combine(fakeBin, "$RTEST01")], "", CopyMode.Delete)).RunAsync();
        Check(result.Failures.Count == 0 && !Directory.Exists(Path.Combine(fakeBin, "$RTEST01")) && !File.Exists(Path.Combine(fakeBin, "$ITEST01")) && File.Exists(Path.Combine(fakeBin, "$IOTHER2")),
            "recycle bin: content and its record are removed, nothing else");
    }
    finally
    {
        SubstBin($"{binLetter} /D");
    }
    // Review 2026-10-28: in a copy of a bin folder elsewhere (a backup), deleting one item also took the $I file next to it
    MakeBinItems(fakeBinBackup);
    result = await new CopyJob(new CopyRequest([Path.Combine(fakeBinBackup, "$RTEST01")], "", CopyMode.Delete)).RunAsync();
    Check(CopyJob.RecycleBinRecord(Path.Combine(fakeBinBackup, "$RTEST01")) is null && !Directory.Exists(Path.Combine(fakeBinBackup, "$RTEST01")) && File.Exists(Path.Combine(fakeBinBackup, "$ITEST01")),
        "recycle bin: in a copy of a bin folder that isn't at a drive's root, only the selected item is deleted, not the file next to it");

    // Review 2026-10-27: a move onto the same file through a SUBST letter copied the file onto itself, the check
    // compared it with itself, and the "original" was deleted. Now the planner resolves the letter first.
    var aliasDir = Path.Combine(root, "alias");
    Directory.CreateDirectory(Path.Combine(aliasDir, "inner"));
    File.WriteAllText(Path.Combine(aliasDir, "only-copy.txt"), "the only copy");
    var aliasLetter = Enumerable.Range('M', 14).Select(static c => $"{(char)c}:").First(static d => !Directory.Exists(d + "\\"));
    void SubstAlias(string arguments) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("subst.exe", arguments) { CreateNoWindow = true, UseShellExecute = false })!.WaitForExit();
    SubstAlias($"{aliasLetter} \"{aliasDir}\"");
    try
    {
        result = await Run(new CopyRequest([Path.Combine(aliasDir, "only-copy.txt")], aliasLetter + "\\", CopyMode.Move), new CopyOptions { Conflict = ConflictPolicy.Overwrite });
        Check(File.Exists(Path.Combine(aliasDir, "only-copy.txt")) && File.ReadAllText(Path.Combine(aliasDir, "only-copy.txt")) == "the only copy",
            $"move onto the same file through a SUBST letter keeps the file ({result.State}, {result.FilesCopied} moved, {result.Failures.FirstOrDefault()?.Kind})");
        result = await Run(new CopyRequest([Path.Combine(aliasDir, "only-copy.txt")], aliasLetter + "\\", CopyMode.Copy), new CopyOptions { Conflict = ConflictPolicy.Overwrite });
        Check(File.ReadAllText(Path.Combine(aliasDir, "only-copy.txt")) == "the only copy" && File.Exists(Path.Combine(aliasDir, "only-copy (2).txt")),
            "copy onto the same file through a SUBST letter makes a numbered copy instead");
        result = await Run(new CopyRequest([aliasDir], aliasLetter + "\\inner", CopyMode.Copy));
        Check(result.Failures.Any(static f => f.Kind == FailureKind.IntoItself), "copying a folder into itself through a SUBST letter is refused");
    }
    finally
    {
        SubstAlias($"{aliasLetter} /D");
    }

    // Cross-volume move: copy, verify, delete source
    if (otherRoot is not null)
    {
        // Review 2026-10-17: a selected junction moved to another drive copied its target's files and deleted them
        // through the link, leaving the target empty. Now refused; a rename on the same drive still moves the link.
        var linkTarget = Path.Combine(otherRoot, "link-target");
        Directory.CreateDirectory(linkTarget);
        File.WriteAllText(Path.Combine(linkTarget, "precious.txt"), "must stay");
        var junction = Path.Combine(otherRoot, "a-junction");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{linkTarget}\"") { CreateNoWindow = true, UseShellExecute = false })!.WaitForExit();
        result = await Run(new CopyRequest([junction], Path.Combine(root, "junction-dst"), CopyMode.Move));
        Check(result.Failures.Count == 1 && File.Exists(Path.Combine(linkTarget, "precious.txt")) && Directory.Exists(junction) && !File.Exists(Path.Combine(root, "junction-dst", "a-junction", "precious.txt")),
            $"move of a junction to another drive is refused, its target untouched ({result.Failures.FirstOrDefault()?.Message})");
        result = await Run(new CopyRequest([junction], Path.Combine(otherRoot, "junction-moved"), CopyMode.Move));
        Check(result.Failures.Count == 0 && new DirectoryInfo(Path.Combine(otherRoot, "junction-moved", "a-junction")).LinkTarget is not null && File.Exists(Path.Combine(linkTarget, "precious.txt")),
            "move of a junction within its drive moves the link itself");

        // Review 2026-10-28: a junction inside a moved folder was skipped as a note, and the card said "done"
        var withLink = Path.Combine(otherRoot, "with-link");
        Directory.CreateDirectory(withLink);
        File.WriteAllText(Path.Combine(withLink, "data.txt"), "moved");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(withLink, "inner-link")}\" \"{linkTarget}\"") { CreateNoWindow = true, UseShellExecute = false })!.WaitForExit();
        result = await Run(new CopyRequest([withLink], Path.Combine(root, "with-link-dst"), CopyMode.Move));
        Check(result.Failures.Count == 1 && result.Failures[0].Kind == FailureKind.LinkSkipped && Directory.Exists(Path.Combine(withLink, "inner-link"))
              && File.Exists(Path.Combine(root, "with-link-dst", "with-link", "data.txt")) && File.Exists(Path.Combine(linkTarget, "precious.txt")),
            $"move of a folder with a junction inside reports the junction as not copied instead of finishing cleanly ({result.Failures.Count} failures)");

        // "Replace only changed files" in a move between drives: an equal target stays, and its original goes only
        // after the contents were compared; one that only looks equal (same size and time) is replaced
        var moveChanged = Path.Combine(otherRoot, "move-changed");
        var moveChangedDst = Path.Combine(root, "move-changed-dst", "move-changed");
        Directory.CreateDirectory(moveChanged);
        Directory.CreateDirectory(moveChangedDst);
        var moveStamp = new DateTime(2026, 10, 14, 19, 49, 0, DateTimeKind.Utc);
        void MovePair(string name, string source, string target, DateTime sourceTime)
        {
            File.WriteAllText(Path.Combine(moveChanged, name), source);
            File.SetLastWriteTimeUtc(Path.Combine(moveChanged, name), sourceTime);
            File.WriteAllText(Path.Combine(moveChangedDst, name), target);
            File.SetLastWriteTimeUtc(Path.Combine(moveChangedDst, name), moveStamp);
        }
        MovePair("equal.pdf", "the same document", "the same document", moveStamp);
        MovePair("looks-equal.pdf", "new text, same len", "old text, same len", moveStamp);
        MovePair("edited.pdf", "edited later", "first version", moveStamp.AddHours(1));
        result = await Run(new CopyRequest([moveChanged], Path.Combine(root, "move-changed-dst"), CopyMode.Move), new CopyOptions { Conflict = ConflictPolicy.OverwriteIfChanged });
        Check(result.Failures.Count == 0 && !Directory.Exists(moveChanged)
              && File.ReadAllText(Path.Combine(moveChangedDst, "equal.pdf")) == "the same document"
              && File.ReadAllText(Path.Combine(moveChangedDst, "looks-equal.pdf")) == "new text, same len"
              && File.ReadAllText(Path.Combine(moveChangedDst, "edited.pdf")) == "edited later",
            $"move with replace only changed: equal files keep their target and lose their original, changed ones are replaced, and the source folder is gone ({result.Failures.FirstOrDefault()?.Message})");

        // Review 2026-10-28: a file the user skipped kept its source folder, which then counted as foreign content
        var skipSource = Path.Combine(otherRoot, "skip-src");
        Directory.CreateDirectory(skipSource);
        File.WriteAllText(Path.Combine(skipSource, "moves.txt"), "moves");
        File.WriteAllText(Path.Combine(skipSource, "stays.txt"), "stays");
        Directory.CreateDirectory(Path.Combine(root, "skip-dst", "skip-src"));
        File.WriteAllText(Path.Combine(root, "skip-dst", "skip-src", "stays.txt"), "already there");
        result = await Run(new CopyRequest([skipSource], Path.Combine(root, "skip-dst"), CopyMode.Move), new CopyOptions { Conflict = ConflictPolicy.Skip });
        var addedLater = Path.Combine(otherRoot, "added-src");
        Directory.CreateDirectory(addedLater);
        File.WriteAllText(Path.Combine(addedLater, "planned.txt"), "planned");
        var addedPlan = CopyPlanner.Plan(new CopyRequest([addedLater], Path.Combine(root, "added-dst"), CopyMode.Move));
        File.WriteAllText(Path.Combine(addedLater, "added-meanwhile.txt"), "not part of the move");
        var addedResult = await new CopyJob(addedPlan).RunAsync();
        Check(result.Failures.Count == 0 && result.FilesSkipped == 1 && File.Exists(Path.Combine(skipSource, "stays.txt")) && !File.Exists(Path.Combine(skipSource, "moves.txt"))
              && addedResult.Failures.Count == 1 && addedResult.Failures[0].Kind == FailureKind.SourceFolderLeft && File.Exists(Path.Combine(addedLater, "added-meanwhile.txt")),
            $"move: a source folder kept by a skipped file is no error, one kept by a file added meanwhile is ({result.Failures.Count} and {addedResult.Failures.Count} failures)");

        // Review 2026-10-28: a planned file that was moved and then created anew by another program was excused
        // because its name was in the plan. Files are processed in reverse name order, so z-log.txt is moved first, and the
        // conflict question for a-data.txt then creates z-log.txt anew.
        var recreated = Path.Combine(otherRoot, "recreated-src");
        Directory.CreateDirectory(recreated);
        File.WriteAllText(Path.Combine(recreated, "z-log.txt"), "first version");
        File.WriteAllText(Path.Combine(recreated, "a-data.txt"), "data");
        Directory.CreateDirectory(Path.Combine(root, "recreated-dst", "recreated-src"));
        File.WriteAllText(Path.Combine(root, "recreated-dst", "recreated-src", "a-data.txt"), "old");
        var recreateJob = new CopyJob(new CopyRequest([recreated], Path.Combine(root, "recreated-dst"), CopyMode.Move),
            new CopyOptions { Tuning = new CopyTuning(1, 1, CopyTuning.DefaultLargeFileThreshold, false) })
        {
            ConflictResolver = (_, _) =>
            {
                File.WriteAllText(Path.Combine(recreated, "z-log.txt"), "written after the move took the first version");
                return Task.FromResult(new ConflictResolution(ConflictAction.Overwrite, false));
            },
        };
        var recreateResult = await recreateJob.RunAsync();
        Check(File.Exists(Path.Combine(recreated, "z-log.txt")) && recreateResult.Failures.Count == 1 && recreateResult.Failures[0].Kind == FailureKind.SourceFolderLeft,
            $"move: a planned file created anew after it was moved keeps its folder as an error, not as done ({recreateResult.Failures.Count} failures, {recreateResult.FilesCopied} moved, {recreateResult.State}, z-log now: {(File.Exists(Path.Combine(recreated, "z-log.txt")) ? File.ReadAllText(Path.Combine(recreated, "z-log.txt")) : "gone")}, target z-log: {(File.Exists(Path.Combine(root, "recreated-dst", "recreated-src", "z-log.txt")) ? File.ReadAllText(Path.Combine(root, "recreated-dst", "recreated-src", "z-log.txt")) : "none")})");

        // Review 2026-10-28: originals were deleted by path, so a folder swapped for a junction after planning
        // redirected the delete. The swap is simulated by a planned identity that belongs to another folder.
        var swapSource = Path.Combine(otherRoot, "swap-src");
        var swapOutside = Path.Combine(otherRoot, "swap-outside");
        Directory.CreateDirectory(swapSource);
        Directory.CreateDirectory(swapOutside);
        File.WriteAllText(Path.Combine(swapSource, "file.txt"), "the original");
        var swapPlan = CopyPlanner.Plan(new CopyRequest([Path.Combine(swapSource, "file.txt")], Path.Combine(root, "swap-dst"), CopyMode.Move));
        swapPlan.SourceFolders[swapSource] = FileIdentity.Of(swapOutside)!.Value;
        result = await new CopyJob(swapPlan).RunAsync();
        Check(File.Exists(Path.Combine(swapSource, "file.txt")) && File.Exists(Path.Combine(root, "swap-dst", "file.txt"))
              && result.Failures.Count == 1 && result.Failures[0].Kind == FailureKind.SourceNotDeleted,
            $"move: an original whose folder is no longer the planned one is not deleted ({result.Failures.FirstOrDefault()?.Message})");

        // Review 2026-10-17: rename-or-copy came from the first item; a C: item in a move to D: failed with error 17
        var mixedC = Path.Combine(root, "mixed-c.txt");
        var mixedD = Path.Combine(otherRoot, "mixed-d.txt");
        File.WriteAllText(mixedC, "from C");
        File.WriteAllText(mixedD, "from D");
        var mixedDst = Path.Combine(otherRoot, "mixed-dst");
        var mixedQueue = new JobQueue { QueuePerDisk = false };
        var mixedJob = mixedQueue.Enqueue(new CopyRequest([mixedD, mixedC], mixedDst, CopyMode.Move), new CopyOptions());
        result = await mixedJob.Completion!;
        Check(result.Failures.Count == 0 && File.Exists(Path.Combine(mixedDst, "mixed-c.txt")) && File.Exists(Path.Combine(mixedDst, "mixed-d.txt")) && !File.Exists(mixedC) && !File.Exists(mixedD)
              && result.FilesVerified == 1, $"move from two drives: the D: item renamed, the C: item copied and verified ({result.Failures.FirstOrDefault()?.Message})");
        Check(mixedJob.Volumes.Count == 2, $"the queue knows both drives of the job ({mixedJob.Volumes.Count})");

        // A move between drives keeps creation times, like Windows' own move; a copy gets new ones (also like Windows)
        var created = Path.Combine(root, "created");
        Directory.CreateDirectory(Path.Combine(created, "sub"));
        File.WriteAllText(Path.Combine(created, "sub", "f.txt"), "x");
        var oldTime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetCreationTimeUtc(Path.Combine(created, "sub", "f.txt"), oldTime);
        Directory.SetCreationTimeUtc(Path.Combine(created, "sub"), oldTime);
        result = await Run(new CopyRequest([created], Path.Combine(otherRoot, "created-copy"), CopyMode.Copy));
        Check(File.GetCreationTimeUtc(Path.Combine(otherRoot, "created-copy", "created", "sub", "f.txt")) > oldTime.AddYears(5), "copy between drives: new creation time");
        result = await Run(new CopyRequest([created], Path.Combine(otherRoot, "created-move"), CopyMode.Move));
        Check(File.GetCreationTimeUtc(Path.Combine(otherRoot, "created-move", "created", "sub", "f.txt")) == oldTime
              && Directory.GetCreationTimeUtc(Path.Combine(otherRoot, "created-move", "created", "sub")) == oldTime, "move between drives: file and folder keep their creation time");

        // A drive that disappears mid-copy (a SUBST letter removed and added again): the job waits, then finishes
        var letter = Enumerable.Range('M', 14).Select(static c => $"{(char)c}:").First(static d => !Directory.Exists(d + "\\"));
        var substTarget = Path.Combine(otherRoot, "subst-target");
        Directory.CreateDirectory(substTarget);
        void Subst(string arguments) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("subst.exe", arguments) { CreateNoWindow = true, UseShellExecute = false })!.WaitForExit();
        Subst($"{letter} \"{substTarget}\"");
        var manyFiles = Path.Combine(root, "many");
        Directory.CreateDirectory(manyFiles);
        for (var i = 0; i < 4000; i++)
            File.WriteAllText(Path.Combine(manyFiles, $"f{i}.txt"), new string('x', 2000));
        try
        {
            var lostJob = new CopyJob(new CopyRequest([manyFiles], letter + "\\dst", CopyMode.Copy), new CopyOptions { Tuning = new CopyTuning(2, 1, CopyTuning.DefaultLargeFileThreshold, false) });
            var lostRun = lostJob.RunAsync();
            for (var i = 0; i < 5000 && lostJob.Progress.Snapshot().FilesDone < 200; i++)
                await Task.Delay(1);
            Subst($"{letter} /D");
            string? waitedFor = null;
            for (var i = 0; i < 100 && waitedFor is null; i++)
            {
                await Task.Delay(50);
                waitedFor = lostJob.Progress.Snapshot().WaitingFor;
            }
            await Task.Delay(1500);
            var stillWaiting = !lostRun.IsCompleted;
            Subst($"{letter} \"{substTarget}\"");
            result = await lostRun;
            Check(waitedFor == letter + "\\" && stillWaiting && result.Failures.Count == 0 && result.FilesCopied == 4000 && Directory.GetFiles(Path.Combine(substTarget, "dst", "many")).Length == 4000,
                $"lost drive: the job waits for {waitedFor} and finishes once it is back ({result.FilesCopied} copied, {result.Failures.Count} failed {result.Failures.FirstOrDefault()?.Message})");
        }
        finally
        {
            Subst($"{letter} /D");
        }

        // Review 2026-10-28: after a lost drive, a file at the target was replaced without asking, even one that
        // appeared while the drive was away (another program, or another disk under the same letter). A file that
        // differs from the source is now neither replaced nor kept silently as skipped; one equal to it counts as copied.
        async Task<(List<string> Planted, CopyResult Result)> CopyWhileFilesAppear(string folder, Func<string, string> content)
        {
            Subst($"{letter} \"{substTarget}\"");
            try
            {
                var job = new CopyJob(new CopyRequest([manyFiles], letter + "\\" + folder, CopyMode.Copy),
                    new CopyOptions { Conflict = ConflictPolicy.Skip, Tuning = new CopyTuning(2, 1, CopyTuning.DefaultLargeFileThreshold, false) });
                var run = job.RunAsync();
                for (var i = 0; i < 5000 && job.Progress.Snapshot().FilesDone < 200; i++)
                    await Task.Delay(1);
                Subst($"{letter} /D");
                for (var i = 0; i < 100 && job.Progress.Snapshot().WaitingFor is null; i++)
                    await Task.Delay(50);
                await Task.Delay(500);
                var underlying = Path.Combine(substTarget, folder, "many");
                var planted = Directory.GetFiles(manyFiles).Where(f => !File.Exists(Path.Combine(underlying, Path.GetFileName(f)))).ToList();
                foreach (var source in planted)
                    File.WriteAllText(Path.Combine(underlying, Path.GetFileName(source)), content(source));
                Subst($"{letter} \"{substTarget}\"");
                var finished = await run;
                return (planted.Select(f => Path.Combine(underlying, Path.GetFileName(f))).ToList(), finished);
            }
            finally
            {
                Subst($"{letter} /D");
            }
        }
        var (foreign, foreignResult) = await CopyWhileFilesAppear("dst2", static _ => "the user's own file");
        Check(foreign.Count > 0 && foreign.All(t => File.ReadAllText(t) == "the user's own file")
              && foreignResult.Failures.All(static f => f.Kind == FailureKind.PartialAfterLostDrive) && foreignResult.Failures.Count <= 2,
            $"lost drive: a file that appeared at the target while the drive was away is not replaced, and a cut-off one is reported, not skipped ({foreign.Count} planted, {foreignResult.Failures.Count} reported)");
        var (identical, identicalResult) = await CopyWhileFilesAppear("dst3", static source => File.ReadAllText(source));
        Check(identical.Count > 0 && identicalResult.Failures.Count == 0,
            $"lost drive: a file at the target that equals the source counts as done, not as a conflict ({identical.Count} planted, {identicalResult.FilesCopied} copied, {identicalResult.Failures.FirstOrDefault()?.Message})");
        var crossSrc = Path.Combine(root, "cross-src");
        CopyDirectory(src, crossSrc);
        var crossCount = Directory.EnumerateFiles(crossSrc, "*", SearchOption.AllDirectories).Count();
        result = await Run(new CopyRequest([crossSrc], otherRoot, CopyMode.Move));
        Check(result.Failures.Count == 0 && result.FilesCopied == crossCount && result.FilesVerified == crossCount, $"cross-volume move copies and verifies {result.FilesVerified}/{crossCount} ({result.Failures.FirstOrDefault()?.Message})");
        Check(!Directory.Exists(crossSrc), "cross-volume move removes the source tree");
        Check(SameTree(src, Path.Combine(otherRoot, "cross-src")), "moved tree is identical");
    }
    else
    {
        Console.WriteLine("skip cross-volume move (pass --second-volume <folder on another drive>)");
    }
}
finally
{
    Reset(root);
    Directory.Delete(root);
    if (otherRoot is not null)
    {
        Reset(otherRoot);
        Directory.Delete(otherRoot);
    }
}

Console.WriteLine(failures == 0 ? "All smoke tests passed." : $"{failures} smoke test(s) FAILED.");
return failures == 0 ? 0 : 1;

static string ByteFormatter(long bytes) => ByteFormat.Format(bytes);

static void CopyDirectory(string from, string to)
{
    foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
        Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
    Directory.CreateDirectory(to);
    foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
}
