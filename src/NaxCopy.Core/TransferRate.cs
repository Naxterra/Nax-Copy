namespace NaxCopy.Core;

/// <summary>
/// Smoothed bytes/s and files/s for display, and the remaining time. Fed with progress snapshots at any interval.
/// </summary>
public sealed class TransferRate
{
    /// <summary>Time constant of the smoothing: long enough to read, short enough to follow a change of drive speed.</summary>
    private static readonly TimeSpan Smoothing = TimeSpan.FromSeconds(3);

    /// <summary>Below this average size per remaining file, the per-file cost dominates and the file rate predicts better.</summary>
    public const long SmallFileBytes = 1024 * 1024;

    private long _lastBytes;
    private long _lastFiles;
    private TimeSpan _lastElapsed;
    private bool _hasBaseline;
    private bool _primed;

    public double BytesPerSecond { get; private set; }
    public double FilesPerSecond { get; private set; }

    public void Update(ProgressSnapshot p)
    {
        if (!_hasBaseline)
        {
            // The first sample is only the starting point; a rate needs two.
            Remember(p);
            _hasBaseline = true;
            return;
        }
        var seconds = (p.Elapsed - _lastElapsed).TotalSeconds;
        if (p.State == JobState.Paused)
        {
            // Paused time must not count as "no progress" once the job resumes.
            Remember(p);
            return;
        }
        if (seconds < 0.2)
            return;

        var bytesRate = Math.Max(0, (p.BytesDone - _lastBytes) / seconds);
        var filesRate = Math.Max(0, (p.FilesDone - _lastFiles) / seconds);
        if (!_primed)
        {
            BytesPerSecond = bytesRate;
            FilesPerSecond = filesRate;
            _primed = true;
        }
        else
        {
            var weight = 1 - Math.Exp(-seconds / Smoothing.TotalSeconds);
            BytesPerSecond += (bytesRate - BytesPerSecond) * weight;
            FilesPerSecond += (filesRate - FilesPerSecond) * weight;
        }
        Remember(p);
    }

    /// <summary>
    /// Remaining time: by bytes while the remaining files are large on average (a 2 GB file copying at 20 MB/s),
    /// by file count while they are small (thousands of 10 KB files, where the per-file cost decides).
    /// </summary>
    public TimeSpan? Remaining(ProgressSnapshot p)
    {
        var remainingFiles = p.TotalFiles - p.FilesDone;
        var remainingBytes = Math.Max(0, p.TotalBytes - p.BytesDone);
        if (remainingFiles <= 0 || !_primed)
            return null;

        double seconds;
        if (remainingBytes / remainingFiles >= SmallFileBytes || FilesPerSecond <= 0)
            seconds = BytesPerSecond > 0 ? remainingBytes / BytesPerSecond : double.NaN;
        else
            seconds = remainingFiles / FilesPerSecond;

        return double.IsFinite(seconds) && seconds >= 0 && seconds < TimeSpan.FromDays(7).TotalSeconds
            ? TimeSpan.FromSeconds(seconds)
            : null;
    }

    private void Remember(ProgressSnapshot p)
    {
        _lastBytes = p.BytesDone;
        _lastFiles = p.FilesDone;
        _lastElapsed = p.Elapsed;
    }
}
