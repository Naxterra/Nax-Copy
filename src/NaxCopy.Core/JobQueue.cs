namespace NaxCopy.Core;

public sealed class QueuedJob
{
    private static int _nextId;

    internal QueuedJob(CopyRequest request, CopyJob job, IReadOnlyList<VolumeMedia> volumes, bool isRetry)
    {
        Request = request;
        Job = job;
        Volumes = volumes;
        IsRetry = isRetry;
    }

    public bool IsRetry { get; }

    /// <summary>Needed administrator rights, which were refused (UAC declined) or couldn't be requested; nothing ran.</summary>
    public bool NeedsElevation { get; internal init; }

    public int Id { get; } = Interlocked.Increment(ref _nextId);
    public CopyRequest Request { get; }
    public CopyJob Job { get; }
    public IReadOnlyList<VolumeMedia> Volumes { get; }
    public DateTime Added { get; } = DateTime.Now;
    public bool IsWaiting => Completion is null && !IsFinished;
    public bool IsFinished => Result is not null;
    public Task<CopyResult>? Completion { get; internal set; }
    public CopyResult? Result { get; internal set; }
    internal CancellationTokenSource Cancellation { get; } = new();
}

/// <summary>
/// Runs copy jobs. With <see cref="QueuePerDisk"/>, a job waits while another job uses one of its physical disks
/// (two streams on one disk are slower than one after the other); jobs on different disks run side by side.
/// </summary>
public sealed class JobQueue
{
    private readonly List<QueuedJob> _jobs = [];
    private readonly Lock _lock = new();
    private bool _queuePerDisk = true;

    public bool QueuePerDisk
    {
        get
        {
            lock (_lock)
                return _queuePerDisk;
        }
        set
        {
            bool turnedOff;
            lock (_lock)
            {
                turnedOff = _queuePerDisk && !value;
                _queuePerDisk = value;
            }
            if (turnedOff)
                Pump();
        }
    }

    /// <summary>Raised on the worker/queue thread when a job is added, starts or finishes.</summary>
    public event Action<QueuedJob>? JobChanged;

    public IReadOnlyList<QueuedJob> Jobs
    {
        get
        {
            lock (_lock)
                return [.. _jobs];
        }
    }

    public bool HasActiveJobs
    {
        get
        {
            lock (_lock)
                return _jobs.Any(static j => !j.IsFinished);
        }
    }

    public QueuedJob Enqueue(CopyRequest request, CopyOptions options, Func<ConflictInfo, CancellationToken, Task<ConflictResolution>>? conflictResolver = null, bool isRetry = false) =>
        Add(request, new CopyJob(request, options) { ConflictResolver = conflictResolver }, isRetry);

    /// <summary>
    /// The retry of a finished delete: exactly the items that failed (not whatever is in their folders by now), and
    /// then their parent folders up to the selected ones, each only if it is empty. Null when nothing is left to retry.
    /// The caller decides whether it needs administrator rights (an item may have failed with "access denied").
    /// </summary>
    public static CopyRequest? DeleteRetryRequest(QueuedJob finished)
    {
        if (finished.Request.Mode != CopyMode.Delete || finished.Result is not { Failures.Count: > 0 } result)
            return null;
        // A folder that stayed because it wasn't empty (content added during the delete, or left by Explorer) or
        // because it was replaced by a link is not deleted again with whatever is in it now: it is only removed if it
        // is empty by then (review 2026-10-28). A folder that couldn't be read is deleted again, since its content was
        // never seen and is what the user chose.
        static bool OnlyIfEmpty(ItemFailure f) =>
            f.ErrorCode == 145 /* ERROR_DIR_NOT_EMPTY */ || f.Kind is FailureKind.FolderLeftByExplorer or FailureKind.FolderChanged;
        var keptFolders = result.Failures.Where(OnlyIfEmpty).Select(static f => f.Source.TrimEnd('\\')).Where(static s => s.Length > 0 && Directory.Exists(s))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var failed = result.Failures.Where(static f => !OnlyIfEmpty(f)).Select(static f => f.Source.TrimEnd('\\')).Where(static s => s.Length > 0 && Path.Exists(s))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        failed = failed.Where(item => !failed.Any(other => IsInside(item, other))).ToList(); // a failed folder covers what failed inside it
        keptFolders.RemoveWhere(folder => failed.Any(other => IsInside(folder, other)));
        if (failed.Count == 0 && keptFolders.Count == 0)
            return null; // with only kept folders left, the retry removes them if they are empty by now, and reports them otherwise

        var roots = finished.Request.Sources.Select(static s => Path.GetFullPath(s).TrimEnd('\\')).Concat(finished.Request.RemoveIfEmpty).ToList();
        var parents = new List<string>(keptFolders);
        foreach (var item in failed.Concat(keptFolders))
        {
            var root = roots.Where(r => IsInside(item, r)).MaxBy(static r => r.Length);
            for (var parent = Path.GetDirectoryName(item); root is not null && parent is not null && parent.Length >= root.Length; parent = Path.GetDirectoryName(parent))
                parents.Add(parent);
        }
        if (finished.Request.Destination.Length > 0)
            parents.Add(finished.Request.Destination); // the folder Explorer left (too big for the Recycle Bin)
        return new CopyRequest(failed, "", CopyMode.Delete)
        {
            RemoveIfEmpty = parents.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(static p => p.Count(static c => c == '\\')).ToList(),
        };
    }

    private static bool IsInside(string path, string folder) =>
        path.Length > folder.Length + 1 && path[folder.Length] == '\\' && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Queues the failed items of a finished job again. A target the earlier attempt created itself (for example a copy
    /// whose original couldn't be deleted) is replaced without asking. Any other existing target goes through the
    /// normal conflict policy and <paramref name="conflictResolver"/>, because a file can fail before its conflict check
    /// (source in use, lost drive), and the file at the target may be the user's own.
    /// </summary>
    public QueuedJob? EnqueueRetry(QueuedJob finished, CopyOptions options, Func<ConflictInfo, CancellationToken, Task<ConflictResolution>>? conflictResolver = null)
    {
        if (finished.Request.Mode == CopyMode.Delete)
            return DeleteRetryRequest(finished) is { } request ? Add(request, new CopyJob(request, options), isRetry: true) : null;
        if (finished.Job.Plan is not { } plan || finished.Result is not { Failures.Count: > 0 } result)
            return null;
        var replaceable = finished.Job.CreatedTargets.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (finished.Job.Options.ReplaceableTargets is { } earlier)
            replaceable.UnionWith(earlier);
        options.ReplaceableTargets = replaceable;
        var retryPlan = CopyPlan.ForRetry(plan, result.Failures);
        // What the earlier runs left and this retry doesn't touch again keeps its source folder for a known reason.
        retryPlan.LeftByEarlierRun.UnionWith(finished.Job.LeftSources);
        retryPlan.LeftByEarlierRun.UnionWith(plan.LeftByEarlierRun);
        retryPlan.LeftByEarlierRun.ExceptWith(retryPlan.Files.Select(static f => f.Source));
        return Add(finished.Request, new CopyJob(retryPlan, options) { ConflictResolver = conflictResolver }, isRetry: true);
    }

    /// <summary>
    /// Shows a job that didn't run because it needs administrator rights and the elevated instance didn't start
    /// (UAC declined). It appears as failed; retrying asks again.
    /// </summary>
    public QueuedJob AddElevationFailure(CopyRequest request, string message, int errorCode)
    {
        var result = new CopyResult(JobState.Failed, 0, 0, 0, 0, TimeSpan.Zero, [new ItemFailure("", request.Destination, message, errorCode)], []);
        var queued = new QueuedJob(request, new CopyJob(request), [], isRetry: false)
        {
            NeedsElevation = true,
            Result = result,
            Completion = Task.FromResult(result),
        };
        queued.Cancellation.Dispose();
        lock (_lock)
            _jobs.Add(queued);
        JobChanged?.Invoke(queued);
        return queued;
    }

    private QueuedJob Add(CopyRequest request, CopyJob job, bool isRetry)
    {
        // Every disk the job touches: items of one job can come from several drives. One probe per volume.
        var volumes = new List<VolumeMedia>();
        var paths = request.Mode == CopyMode.Delete ? request.Sources : request.Sources.Append(ExistingAncestor(request.Destination));
        var probedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            try
            {
                if (probedRoots.Add(VolumeProbe.GetVolumeRoot(path)))
                    volumes.Add(VolumeProbe.Probe(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Unknown volume: the job simply doesn't wait for it.
            }
        }

        var queued = new QueuedJob(request, job, volumes, isRetry);
        lock (_lock)
            _jobs.Add(queued);
        JobChanged?.Invoke(queued);
        Pump();
        return queued;
    }

    /// <summary>Starts a waiting job now, even if it shares a disk with a running one.</summary>
    public void StartNow(QueuedJob job)
    {
        lock (_lock)
        {
            if (!job.IsWaiting)
                return;
            Start(job);
        }
        JobChanged?.Invoke(job);
    }

    /// <summary>
    /// Under the queue lock, so a job can't be started between "not started yet" and "mark as cancelled" (it then
    /// showed as failed with the message "Failed").
    /// </summary>
    public void Cancel(QueuedJob job)
    {
        bool notStarted;
        lock (_lock)
        {
            if (job.IsFinished) return;
            job.Cancellation.Cancel();
            notStarted = job.Completion is null;
            if (notStarted)
            {
                job.Result = new CopyResult(JobState.Cancelled, 0, 0, 0, 0, TimeSpan.Zero, [], []);
                job.Cancellation.Dispose();
            }
        }
        job.Job.Resume();
        if (notStarted)
        {
            JobChanged?.Invoke(job);
            Pump();
        }
    }

    public void Remove(QueuedJob job)
    {
        if (!job.IsFinished)
            return;
        lock (_lock)
            _jobs.Remove(job);
    }

    private void Pump()
    {
        var started = new List<QueuedJob>();
        lock (_lock)
        {
            foreach (var job in _jobs.Where(static j => j.IsWaiting))
            {
                var running = _jobs.Where(static j => j.Completion is not null && !j.IsFinished);
                if (QueuePerDisk && running.Any(r => r.Volumes.Any(v => job.Volumes.Any(v.SharesDiskWith))))
                    continue;
                Start(job);
                started.Add(job);
            }
        }
        foreach (var job in started)
            JobChanged?.Invoke(job);
    }

    /// <summary>Called under the queue lock.</summary>
    private void Start(QueuedJob job)
    {
        if (job.Cancellation.IsCancellationRequested)
            return; // cancelled before it started; Cancel has set its result
        job.Completion = job.Job.RunAsync(job.Cancellation.Token);
        job.Completion.ContinueWith(task =>
        {
            lock (_lock)
            {
                job.Result = task.IsCompletedSuccessfully ? task.Result
                    : task.IsCanceled ? new CopyResult(JobState.Cancelled, 0, 0, 0, 0, TimeSpan.Zero, [], [])
                    : new CopyResult(JobState.Failed, 0, 0, 0, 0, TimeSpan.Zero, [new ItemFailure("", "", task.Exception?.GetBaseException().Message ?? "Failed", 0)], []);
                job.Cancellation.Dispose();
            }
            JobChanged?.Invoke(job);
            Pump();
        }, TaskScheduler.Default);
    }

    private static string ExistingAncestor(string path)
    {
        var current = Path.GetFullPath(path);
        while (!Directory.Exists(current) && Path.GetDirectoryName(current) is { } parent)
            current = parent;
        return current;
    }
}
