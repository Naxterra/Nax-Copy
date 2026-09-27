using System.ComponentModel;
using System.Globalization;
using NaxCopy.Core;
using L = NaxCopy.LocalizationService;

namespace NaxCopy;

/// <summary>One card in the job list. <see cref="Refresh"/> is called by the window's timer while the job runs.</summary>
public sealed class JobViewModel(QueuedJob job) : INotifyPropertyChanged
{
    private double _bytesPerSecond;
    private double _filesPerSecond;
    private long _lastBytes;
    private long _lastFiles;
    private TimeSpan _lastElapsed;

    public event PropertyChangedEventHandler? PropertyChanged;

    public QueuedJob Job { get; } = job;

    public string Title { get; private set; } = "";
    public string StateText { get; private set; } = "";
    public string Detail { get; private set; } = "";
    public string CurrentFile { get; private set; } = "";
    public double Percent { get; private set; }
    public bool IsIndeterminate { get; private set; }
    public bool IsPaused { get; private set; }
    public bool HasFailures { get; private set; }
    public bool CanPause { get; private set; }
    public string PauseText { get; private set; } = "";
    public bool CanCancel { get; private set; }
    public bool CanStartNow { get; private set; }
    public bool IsFinished { get; private set; }
    public bool CanRetry { get; private set; }
    public bool ShowCurrentFile => !IsFinished && CurrentFile.Length > 0;

    public void Refresh()
    {
        var p = Job.Job.Progress.Snapshot();
        var result = Job.Result;
        var mode = Job.Request.Mode;
        var destination = Job.Request.Destination;

        Title = p.TotalFiles > 0
            ? L.Plural(mode == CopyMode.Move ? "TitleMoveCount" : "TitleCopyCount", p.TotalFiles, N(p.TotalFiles), ByteFormat.Format(p.TotalBytes), destination)
            : L.Plural(mode == CopyMode.Move ? "TitleMove" : "TitleCopy", Job.Request.Sources.Count, N(Job.Request.Sources.Count), destination);
        if (Job.IsRetry)
            Title = L.Get("RetryPrefix") + Title;

        IsFinished = result is not null;
        HasFailures = (result?.Failures.Count ?? p.FilesFailed) > 0;
        IsPaused = p.State == JobState.Paused;
        IsIndeterminate = !IsFinished && (Job.IsWaiting || p.State is JobState.Pending or JobState.Planning);
        Percent = IsFinished && result!.State == JobState.Completed ? 100 : p.Fraction * 100;
        CanPause = !IsFinished && !Job.IsWaiting && p.State is JobState.Running or JobState.Paused;
        PauseText = L.Get(IsPaused ? "Resume" : "Pause");
        CanCancel = !IsFinished;
        CanStartNow = Job.IsWaiting;
        CanRetry = IsFinished && result!.Failures.Any(static f => f.Source.Length > 0);
        CurrentFile = p.CurrentFile ?? "";

        UpdateRates(p);

        if (result is not null)
        {
            StateText = result.State switch
            {
                JobState.Completed when result.Failures.Count > 0 => L.Plural("StateDoneWithErrors", result.Failures.Count, N(result.Failures.Count)),
                JobState.Completed => L.Get("StateDone"),
                JobState.Cancelled => L.Get("StateCancelled"),
                _ => L.Get("StateFailed"),
            };
            var parts = new List<string>
            {
                L.Format(mode == CopyMode.Move ? "DoneMoved" : "DoneCopied", N(result.FilesCopied)),
            };
            if (result.FilesSkipped > 0)
                parts.Add(L.Format("DoneSkipped", N(result.FilesSkipped)));
            if (result.FilesVerified > 0)
                parts.Add(L.Format("DoneVerified", N(result.FilesVerified)));
            parts.Add(L.Format("DoneTime", ByteFormat.Format(result.BytesCopied), Duration(result.Elapsed), ByteFormat.Format(result.BytesPerSecond)));
            if (result.Failures.Count > 0 && result.State != JobState.Completed)
                parts.Add(result.Failures[0].Message);
            Detail = string.Join(" · ", parts);
        }
        else if (Job.IsWaiting)
        {
            StateText = L.Get("StateWaiting");
            Detail = L.Get("WaitingDetail");
        }
        else if (p.State is JobState.Pending or JobState.Planning)
        {
            StateText = L.Get("StatePlanning");
            Detail = "";
        }
        else
        {
            StateText = L.Get(IsPaused ? "StatePaused" : "StateRunning");
            var parts = new List<string>
            {
                L.Format("ProgressBytes", ByteFormat.Format(p.BytesDone), ByteFormat.Format(p.TotalBytes)),
                L.Plural("ProgressFiles", p.TotalFiles, N(p.FilesDone), N(p.TotalFiles)),
            };
            if (!IsPaused && p.Elapsed.TotalSeconds > 1)
            {
                parts.Add(L.Format("ProgressSpeed", ByteFormat.Format(_bytesPerSecond), N((long)_filesPerSecond)));
                if (Remaining(p) is { } remaining)
                    parts.Add(L.Format("ProgressRemaining", Duration(remaining)));
            }
            if (p.FilesFailed > 0)
                parts.Add(L.Plural("ProgressErrors", p.FilesFailed, N(p.FilesFailed)));
            Detail = string.Join(" · ", parts);
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    private void UpdateRates(ProgressSnapshot p)
    {
        var seconds = (p.Elapsed - _lastElapsed).TotalSeconds;
        if (seconds < 0.2 || IsPaused)
            return;
        var bytesRate = (p.BytesDone - _lastBytes) / seconds;
        var filesRate = (p.FilesDone - _lastFiles) / seconds;
        // Smoothed, so the numbers are readable while thousands of tiny files fly by.
        _bytesPerSecond = _lastElapsed == TimeSpan.Zero ? bytesRate : _bytesPerSecond * 0.8 + bytesRate * 0.2;
        _filesPerSecond = _lastElapsed == TimeSpan.Zero ? filesRate : _filesPerSecond * 0.8 + filesRate * 0.2;
        _lastBytes = p.BytesDone;
        _lastFiles = p.FilesDone;
        _lastElapsed = p.Elapsed;
    }

    private TimeSpan? Remaining(ProgressSnapshot p)
    {
        // Whichever is slower — bytes or file count — decides; small files are bound by count, large ones by bytes.
        var byBytes = _bytesPerSecond > 0 ? (p.TotalBytes - p.BytesDone) / _bytesPerSecond : 0;
        var byFiles = _filesPerSecond > 0 ? (p.TotalFiles - p.FilesDone) / _filesPerSecond : 0;
        var seconds = Math.Max(byBytes, byFiles);
        return seconds > 0 && seconds < TimeSpan.FromDays(7).TotalSeconds ? TimeSpan.FromSeconds(seconds) : null;
    }

    private static string N(long value) => value.ToString("N0", CultureInfo.CurrentCulture);

    private static string Duration(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}" : $"{span.Minutes}:{span.Seconds:00}";
}
