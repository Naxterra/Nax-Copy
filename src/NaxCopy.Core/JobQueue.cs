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
    public bool IsWaiting => Completion is null && !Cancellation.IsCancellationRequested;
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

    public bool QueuePerDisk { get; set; } = true;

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

    public QueuedJob Enqueue(CopyRequest request, CopyOptions options, Func<ConflictInfo, CancellationToken, Task<ConflictResolution>>? conflictResolver = null) =>
        Add(request, new CopyJob(request, options) { ConflictResolver = conflictResolver }, isRetry: false);

    /// <summary>Queues the failed files of a finished job again. Targets left by a failed attempt are overwritten.</summary>
    public QueuedJob? EnqueueRetry(QueuedJob finished, CopyOptions options)
    {
        if (finished.Request.Mode == CopyMode.Delete)
        {
            // Deleting again what is still there retries exactly the items that failed.
            var remaining = finished.Request.Sources.Where(Path.Exists).ToList();
            if (remaining.Count == 0 || finished.Result is not { Failures.Count: > 0 })
                return null;
            var request = finished.Request with { Sources = remaining };
            return Add(request, new CopyJob(request, options), isRetry: true);
        }
        if (finished.Job.Plan is not { } plan || finished.Result is not { Failures.Count: > 0 } result)
            return null;
        options.Conflict = ConflictPolicy.Overwrite;
        return Add(finished.Request, new CopyJob(CopyPlan.ForRetry(plan, result.Failures), options), isRetry: true);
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
        lock (_lock)
            _jobs.Add(queued);
        JobChanged?.Invoke(queued);
        return queued;
    }

    private QueuedJob Add(CopyRequest request, CopyJob job, bool isRetry)
    {
        var volumes = new List<VolumeMedia>();
        var paths = request.Mode == CopyMode.Delete ? request.Sources.Take(1) : request.Sources.Take(1).Append(ExistingAncestor(request.Destination));
        foreach (var path in paths)
        {
            try
            {
                volumes.Add(VolumeProbe.Probe(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Unknown volume: the job simply doesn't wait for anything.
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

    public void Cancel(QueuedJob job)
    {
        job.Cancellation.Cancel();
        job.Job.Resume();
        if (job.Completion is null)
        {
            lock (_lock)
                job.Result = new CopyResult(JobState.Cancelled, 0, 0, 0, 0, TimeSpan.Zero, [], []);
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

    private void Start(QueuedJob job)
    {
        job.Completion = job.Job.RunAsync(job.Cancellation.Token);
        job.Completion.ContinueWith(task =>
        {
            lock (_lock)
                job.Result = task.IsCompletedSuccessfully
                    ? task.Result
                    : new CopyResult(JobState.Failed, 0, 0, 0, 0, TimeSpan.Zero, [new ItemFailure("", "", task.Exception?.GetBaseException().Message ?? "Failed", 0)], []);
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
