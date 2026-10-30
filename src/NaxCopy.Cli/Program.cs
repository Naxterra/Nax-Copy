using NaxCopy.Core;

if (args.Length == 0 || args[0] is "-h" or "--help" or "/?")
    return Usage();

switch (args[0].ToLowerInvariant())
{
    case "media":
        foreach (var path in args.Skip(1))
        {
            var media = VolumeProbe.Probe(path);
            Console.WriteLine($"{path}: root={media.Root} kind={media.Kind} usb={media.IsUsb} disks=[{string.Join(",", media.Disks)}] id={media.VolumeId}");
        }
        return 0;

    case "serve":
        return await Serve(args[1..]);

    case "delete":
        return await RunDelete(args[1..]);

    case "copy" or "move":
        return await RunCopy(args[0].Equals("move", StringComparison.OrdinalIgnoreCase) ? CopyMode.Move : CopyMode.Copy, args[1..]);

    default:
        return Usage();
}

static async Task<int> RunCopy(CopyMode mode, string[] args)
{
    var positional = new List<string>();
    var options = new CopyOptions { Conflict = ConflictPolicy.Ask };
    int? threads = null, largeThreads = null;
    long? threshold = null;
    bool? largeAfterSmall = null;
    var quiet = false;

    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--verify": options.Verify = true; break;
            case "--buffered": options.UnbufferedLargeFiles = false; break;
            case "--quiet": quiet = true; break;
            case "--threads": threads = int.Parse(args[++i]); break;
            case "--large-threads": largeThreads = int.Parse(args[++i]); break;
            case "--threshold-mb": threshold = long.Parse(args[++i]) * 1024 * 1024; break;
            case "--large-after-small": largeAfterSmall = true; break;
            case "--no-free-space-check": options.CheckFreeSpace = false; break;
            case "--conflict":
                options.Conflict = args[++i].ToLowerInvariant() switch
                {
                    "ask" => ConflictPolicy.Ask,
                    "overwrite" => ConflictPolicy.Overwrite,
                    "skip" => ConflictPolicy.Skip,
                    "newer" => ConflictPolicy.OverwriteIfNewer,
                    "changed" => ConflictPolicy.OverwriteIfChanged,
                    "keepboth" => ConflictPolicy.KeepBoth,
                    var other => throw new ArgumentException($"Unknown conflict policy '{other}'."),
                };
                break;
            default: positional.Add(args[i]); break;
        }
    }

    if (positional.Count < 2)
        return Usage();

    var request = new CopyRequest(positional[..^1], positional[^1], mode);
    if (threads is not null || largeThreads is not null || threshold is not null || largeAfterSmall is not null)
    {
        var auto = CopyTuning.For(VolumeProbe.Probe(request.Sources[0]), VolumeProbe.Probe(Directory.Exists(request.Destination) ? request.Destination : Path.GetDirectoryName(Path.GetFullPath(request.Destination))!));
        options.Tuning = new CopyTuning(threads ?? auto.SmallFileWorkers, largeThreads ?? auto.LargeFileWorkers,
            threshold ?? auto.LargeFileThreshold, largeAfterSmall ?? auto.LargeFilesAfterSmall);
    }

    var job = new CopyJob(request, options);
    if (options.Conflict == ConflictPolicy.Ask && !Console.IsInputRedirected)
    {
        job.ConflictResolver = (conflict, _) =>
        {
            lock (Console.Out)
            {
                Console.WriteLine();
                Console.WriteLine($"Exists: {conflict.Target}");
                Console.WriteLine($"  source {ByteFormat.Format(conflict.SourceSize)}, {conflict.SourceModifiedUtc.ToLocalTime():g}");
                Console.WriteLine($"  target {ByteFormat.Format(conflict.TargetSize)}, {conflict.TargetModifiedUtc.ToLocalTime():g}");
                Console.Write("[o]verwrite, [s]kip, [k]eep both (capital letter = apply to all): ");
                var key = Console.ReadKey();
                Console.WriteLine();
                var action = char.ToLowerInvariant(key.KeyChar) switch { 'o' => ConflictAction.Overwrite, 'k' => ConflictAction.KeepBoth, _ => ConflictAction.Skip };
                return Task.FromResult(new ConflictResolution(action, char.IsUpper(key.KeyChar)));
            }
        };
    }

    using var cancel = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cancel.Cancel();
    };

    var run = job.RunAsync(cancel.Token);
    while (!quiet && !run.IsCompleted)
    {
        await Task.WhenAny(run, Task.Delay(500));
        var p = job.Progress.Snapshot();
        if (p.State is JobState.Running or JobState.Paused)
        {
            lock (Console.Out)
                Console.Write($"\r{p.Fraction,6:P1}  {p.FilesDone:N0}/{p.TotalFiles:N0} files  {ByteFormat.Format(p.BytesDone)}/{ByteFormat.Format(p.TotalBytes)}  {ByteFormat.Format(p.BytesDone / Math.Max(0.001, p.Elapsed.TotalSeconds))}/s" +
                    (p.IsVerifying ? $"  checking {ByteFormat.Format(p.VerifyingDone)}/{ByteFormat.Format(p.VerifyingBytes)}" : "") + "   ");
        }
    }

    var result = await run;
    Console.WriteLine();
    Console.WriteLine($"{result.State}: {result.FilesCopied:N0} {(mode == CopyMode.Move ? "moved" : "copied")}, {result.FilesSkipped:N0} skipped, {result.Failures.Count:N0} failed" +
        (result.FilesVerified > 0 ? $", {result.FilesVerified:N0} verified" : "") +
        $" in {result.Elapsed.TotalSeconds:N1} s ({result.FilesPerSecond:N0} files/s, {ByteFormat.Format(result.BytesPerSecond)}/s)");
    Console.WriteLine($"Workers: {job.Tuning.SmallFileWorkers} small / {job.Tuning.LargeFileWorkers} large, large ≥ {ByteFormat.Format(job.Tuning.LargeFileThreshold)}{(job.Tuning.LargeFilesAfterSmall ? ", large after small" : "")}");
    foreach (var failure in result.Failures.Take(50))
        Console.WriteLine($"  FAILED {failure.Source} -> {failure.Target}: {failure.Message}");
    if (result.Failures.Count > 50)
        Console.WriteLine($"  ... and {result.Failures.Count - 50} more");
    foreach (var note in result.Notes.Take(20))
        Console.WriteLine($"  note: {note}");

    return result.State == JobState.Cancelled ? 3 : result.Failures.Count > 0 ? 1 : 0;
}

static async Task<int> RunDelete(string[] args)
{
    var paths = new List<string>();
    var options = new CopyOptions();
    var quiet = false;
    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--quiet": quiet = true; break;
            case "--threads": options.Tuning = new CopyTuning(int.Parse(args[++i]), 1, CopyTuning.DefaultLargeFileThreshold, false); break;
            default:
                // "D:" would mean the current folder on D:, which nobody sees; a full path or one relative to the shown folder is fine.
                if (PathNames.IsDriveRelative(args[i]))
                {
                    Console.Error.WriteLine($"Refused \"{args[i]}\": give the full path (for example D:\\folder).");
                    return 2;
                }
                paths.Add(Path.GetFullPath(args[i]));
                break;
        }
    }
    if (paths.Count == 0)
        return Usage();

    var job = new CopyJob(new CopyRequest(paths, "", CopyMode.Delete), options);
    using var cancel = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cancel.Cancel();
    };
    var run = job.RunAsync(cancel.Token);
    while (!quiet && !run.IsCompleted)
    {
        await Task.WhenAny(run, Task.Delay(500));
        var p = job.Progress.Snapshot();
        if (p.State is JobState.Running or JobState.Paused)
            Console.Write($"\r{p.Fraction,6:P1}  {p.FilesDone:N0}/{p.TotalFiles:N0} items   ");
    }

    var result = await run;
    Console.WriteLine();
    Console.WriteLine($"{result.State}: {result.FilesCopied:N0} deleted ({ByteFormat.Format(result.BytesCopied)}), {result.Failures.Count:N0} failed in {result.Elapsed.TotalSeconds:N1} s ({result.FilesPerSecond:N0} items/s)");
    foreach (var failure in result.Failures.Take(50))
        Console.WriteLine($"  FAILED {failure.Source}: {failure.Message}");
    foreach (var note in result.Notes.Take(20))
        Console.WriteLine($"  note: {note}");
    return result.State == JobState.Cancelled ? 3 : result.Failures.Count > 0 ? 1 : 0;
}

// Headless receiver for the Explorer handler: takes hand-offs and runs them through the job queue until Ctrl+C.
static async Task<int> Serve(string[] args)
{
    var policy = args.Contains("--overwrite") ? ConflictPolicy.Overwrite : ConflictPolicy.KeepBoth;
    var queue = new JobQueue();
    queue.JobChanged += job =>
    {
        var what = $"#{job.Id} {job.Request.Mode} {job.Request.Sources.Count} item(s) -> {job.Request.Destination}";
        if (job.Result is { } r)
            Console.WriteLine($"{what}: {r.State}, {r.FilesCopied} done, {r.FilesSkipped} skipped, {r.Failures.Count} failed, {r.Elapsed.TotalSeconds:N1} s");
        else
            Console.WriteLine($"{what}: {(job.IsWaiting ? "queued" : "started")}");
    };

    await using var server = HandoffServer.TryStart(request =>
    {
        queue.Enqueue(new CopyRequest(request.Sources, request.Destination, request.Mode), new CopyOptions { Conflict = policy });
        return true;
    });
    if (server is null)
    {
        Console.Error.WriteLine($"Another Nax-Copy already listens on {HandoffProtocol.PipeName}.");
        return 1;
    }

    Console.WriteLine($"Listening on \\\\.\\pipe\\{HandoffProtocol.PipeName} (conflicts: {policy}). Ctrl+C to stop.");
    var stop = new TaskCompletionSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        stop.TrySetResult();
    };
    await stop.Task;
    return 0;
}

static int Usage()
{
    Console.WriteLine("""
        nxcopy copy <source>... <destination-folder> [options]
        nxcopy move <source>... <destination-folder> [options]
        nxcopy delete <path>... [--threads <n>] [--quiet]   permanent, no Recycle Bin
        nxcopy media <path>...

        Options:
          --verify                 compare XXH128 of source and copy (always on for cross-drive moves)
          --conflict <policy>      ask (default) | overwrite | skip | newer | changed | keepboth
          --threads <n>            parallel small-file copies (default from drive type)
          --large-threads <n>      parallel large-file copies
          --threshold-mb <n>       size from which a file counts as large (default 16)
          --large-after-small      copy large files only after all small ones
          --buffered               use the file cache for large files too
          --no-free-space-check
          --quiet
        """);
    return 2;
}
