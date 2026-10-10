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

    /// <summary>False until two samples with work between them have been seen.</summary>
    public bool HasRate => _primed;

    /// <summary>
    /// The copy rate, measured against the time something was being copied (<see cref="ProgressSnapshot.WorkingTime"/>).
    /// While the job only checks copies, that clock stands still and the rate keeps its value: reading a 20 GB copy back
    /// from a hard disk once dragged it down to "214 B/s", and a sample that was half check, half copy made it dip after
    /// every check.
    /// </summary>
    public void Update(ProgressSnapshot p) =>
        Update(p.WorkingTime, p.BytesDone, p.FilesDone, hold: p.State == JobState.Paused);

    /// <summary>The speed of the check: bytes read back and compared, against the time something was being checked.</summary>
    public void UpdateVerify(ProgressSnapshot p) =>
        Update(p.VerifyingTime, p.BytesCompared, 0, hold: p.State == JobState.Paused);

    /// <param name="elapsed">The clock of this kind of work; it only runs while the work does, so idle time never counts.</param>
    private void Update(TimeSpan elapsed, long bytes, long files, bool hold)
    {
        if (!_hasBaseline)
        {
            // The first sample is only the starting point; a rate needs two.
            Remember(elapsed, bytes, files);
            _hasBaseline = true;
            return;
        }
        var seconds = (elapsed - _lastElapsed).TotalSeconds;
        if (hold)
        {
            // Time without this kind of work must not count as "no progress" once it goes on.
            Remember(elapsed, bytes, files);
            return;
        }
        if (seconds < 0.2)
            return;
        if (!_primed && bytes == _lastBytes && files == _lastFiles)
        {
            // Nothing has moved yet (a file being opened): starting the smoothing at 0 would make the first ten
            // seconds read 51, 81, 106 ... MB/s and the remaining time several times too long.
            Remember(elapsed, bytes, files);
            return;
        }

        var bytesRate = Math.Max(0, (bytes - _lastBytes) / seconds);
        var filesRate = Math.Max(0, (files - _lastFiles) / seconds);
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
        Remember(elapsed, bytes, files);
    }

    /// <summary>
    /// Remaining time: by bytes while the remaining files are large on average (a 2 GB file copying at 20 MB/s),
    /// by file count while they are small (thousands of 10 KB files, where the per-file cost decides).
    /// By bytes, the check still ahead is added at <paramref name="verify"/>'s speed (the copy speed until a check has run);
    /// by count it is already in the file rate, since a file counts once it is checked.
    /// </summary>
    public TimeSpan? Remaining(ProgressSnapshot p, TransferRate? verify = null)
    {
        var remainingFiles = p.TotalFiles - p.FilesDone;
        var remainingBytes = Math.Max(0, p.TotalBytes - p.BytesDone);
        var remainingVerify = Math.Max(0, p.VerifyTotalBytes - p.BytesVerified);
        if (remainingFiles <= 0 || !_primed)
            return null;

        double seconds;
        // Copied but still being checked is large work too: the last 20 GB file after its copy is not a "small file".
        if (Math.Max(remainingBytes, remainingVerify) / remainingFiles >= SmallFileBytes || FilesPerSecond <= 0)
        {
            seconds = remainingBytes == 0 ? 0 : BytesPerSecond > 0 ? remainingBytes / BytesPerSecond : double.NaN;
            if (remainingVerify > 0)
            {
                var verifyRate = verify is { _primed: true, BytesPerSecond: > 0 } ? verify.BytesPerSecond : BytesPerSecond;
                seconds += verifyRate > 0 ? remainingVerify / verifyRate : double.NaN;
            }
        }
        else
        {
            seconds = remainingFiles / FilesPerSecond;
        }

        return double.IsFinite(seconds) && seconds >= 0 && seconds < TimeSpan.FromDays(7).TotalSeconds
            ? TimeSpan.FromSeconds(seconds)
            : null;
    }

    private void Remember(TimeSpan elapsed, long bytes, long files)
    {
        _lastBytes = bytes;
        _lastFiles = files;
        _lastElapsed = elapsed;
    }
}
