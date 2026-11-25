using System.ComponentModel;
using System.Globalization;
using NaxCopy.Core;
using L = NaxCopy.LocalizationService;

namespace NaxCopy;

/// <summary>One card in the job list. <see cref="Refresh"/> is called by the window's timer while the job runs.</summary>
public sealed class JobViewModel(QueuedJob job) : INotifyPropertyChanged
{
    private readonly TransferRate _rate = new();
    private readonly TransferRate _verifyRate = new();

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
    public bool CanOpenTarget { get; private set; }
    public bool ShowCurrentFile => !IsFinished && CurrentFile.Length > 0;

    public void Refresh()
    {
        var p = Job.Job.Progress.Snapshot();
        var result = Job.Result;
        var mode = Job.Request.Mode;
        var destination = Job.Request.Destination;

        var isDelete = mode == CopyMode.Delete;
        if (isDelete)
        {
            // "Delete 402,599 items (443 GB) from D:\Data", like Explorer names the folder it deletes from.
            // A delete retry can consist only of folders to remove if empty.
            var items = Job.Request.Sources.Count > 0 ? Job.Request.Sources : Job.Request.RemoveIfEmpty;
            var first = items.FirstOrDefault() ?? "";
            var from = Job.Request.Destination.Length > 0
                ? Job.Request.Destination
                : Path.GetDirectoryName(first.TrimEnd('\\')) ?? first;
            if (first.Length > 0 && CopyJob.IsRecycleBinPath(first))
            {
                var drives = string.Join(", ", items.Where(CopyJob.IsRecycleBinPath)
                    .Select(static item => Path.GetPathRoot(item)?.TrimEnd('\\'))
                    .Where(static root => !string.IsNullOrEmpty(root))
                    .Distinct(StringComparer.OrdinalIgnoreCase));
                from = L.Format("FromRecycleBin", drives);
            }
            Title = p.TotalFiles > 0
                ? L.Plural("TitleDeleteCount", p.TotalFiles, N(p.TotalFiles), ByteFormat.Format(Job.Job.DeleteBytes), from)
                : L.Plural("TitleDelete", items.Count, N(items.Count), from);
        }
        else
        {
            Title = p.TotalFiles > 0
                ? L.Plural(mode == CopyMode.Move ? "TitleMoveCount" : "TitleCopyCount", p.TotalFiles, N(p.TotalFiles), ByteFormat.Format(p.TotalBytes), destination)
                : L.Plural(mode == CopyMode.Move ? "TitleMove" : "TitleCopy", Job.Request.Sources.Count, N(Job.Request.Sources.Count), destination);
        }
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
        CanRetry = IsFinished && (Job.NeedsElevation || result!.Failures.Any(static f => f.Source.Length > 0 || f.Kind == FailureKind.NoSpace));
        CanOpenTarget = IsFinished && !isDelete;
        CurrentFile = p.CurrentFile ?? "";

        _rate.Update(p);
        _verifyRate.UpdateVerify(p);

        if (result is not null)
        {
            StateText = result.State switch
            {
                JobState.Completed when result.Failures.Count > 0 => L.Plural("StateDoneWithErrors", result.Failures.Count, N(result.Failures.Count)),
                JobState.Completed => L.Get("StateDone"),
                JobState.Cancelled => L.Get("StateCancelled"),
                _ => L.Get("StateFailed"),
            };
            var parts = new List<string>();
            if (isDelete)
            {
                parts.Add(L.Format("DoneDeleted", N(result.FilesCopied)));
                parts.Add(L.Format("DoneDeleteTime", ByteFormat.Format(result.BytesCopied), Duration(result.Elapsed), N((long)Math.Round(result.FilesPerSecond))));
            }
            else
            {
                parts.Add(L.Format(mode == CopyMode.Move ? "DoneMoved" : "DoneCopied", N(result.FilesCopied)));
                if (result.FilesSkipped > 0)
                    parts.Add(L.Format("DoneSkipped", N(result.FilesSkipped)));
                if (result.FilesVerified > 0)
                    parts.Add(L.Format("DoneVerified", N(result.FilesVerified)));
                parts.Add(L.Format("DoneTime", ByteFormat.Format(result.BytesCopied), Duration(result.Elapsed), ByteFormat.Format(result.BytesPerSecond)));
            }
            if (result.Failures.Count > 0 && result.State != JobState.Completed)
                parts.Add(FailureText.Of(result.Failures[0]));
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
        else if (p.WaitingFor is { } drive)
        {
            // An unplugged USB disk: the job holds and goes on by itself once the drive is back (Cancel ends it).
            StateText = L.Get("StateWaitingForDrive");
            Detail = L.Format("WaitingForDriveDetail", drive.TrimEnd('\\'));
        }
        else
        {
            StateText = L.Get(IsPaused ? "StatePaused" : "StateRunning");
            var parts = isDelete
                ? [L.Plural("ProgressItems", p.TotalFiles, N(p.FilesDone), N(p.TotalFiles))]
                : new List<string>
                {
                    L.Format("ProgressBytes", ByteFormat.Format(p.BytesDone), ByteFormat.Format(p.TotalBytes)),
                    L.Plural("ProgressFiles", p.TotalFiles, N(p.FilesDone), N(p.TotalFiles)),
                };
            if (isDelete && !IsPaused && p.Elapsed.TotalSeconds > 1)
            {
                parts.Add(L.Format("ProgressItemSpeed", N((long)Math.Round(_rate.FilesPerSecond))));
                if (_rate.Remaining(p) is { } remaining)
                    parts.Add(L.Format("ProgressRemaining", Duration(remaining)));
            }
            else if (!isDelete)
            {
                // A large file being read back after its copy: say so, with its own speed, instead of a copy speed sinking to 0 B/s.
                var checking = p.VerifyingBytes >= CopyTuning.DefaultLargeFileThreshold;
                var checkingOnly = checking && !p.Copying;
                if (checkingOnly)
                    parts.Add(L.Format("ProgressVerifying", ByteFormat.Format(p.VerifyingDone), ByteFormat.Format(p.VerifyingBytes)));
                if (!IsPaused && p.Elapsed.TotalSeconds > 1)
                {
                    if (checkingOnly)
                    {
                        if (_verifyRate.HasRate)
                            parts.Add(L.Format("ProgressSpeedBytes", ByteFormat.Format(_verifyRate.BytesPerSecond)));
                    }
                    else
                    {
                        // Files per second only while it says something (small files); during a large file it would read "0".
                        parts.Add(_rate.FilesPerSecond >= 1
                            ? L.Format("ProgressSpeed", ByteFormat.Format(_rate.BytesPerSecond), N((long)Math.Round(_rate.FilesPerSecond)))
                            : L.Format("ProgressSpeedBytes", ByteFormat.Format(_rate.BytesPerSecond)));
                        if (checking)
                            parts.Add(L.Format("ProgressVerifyingPercent", ((double)p.VerifyingDone / p.VerifyingBytes).ToString("P0", CultureInfo.CurrentCulture)));
                    }
                    if (_rate.Remaining(p, _verifyRate) is { } remaining)
                        parts.Add(L.Format("ProgressRemaining", Duration(remaining)));
                }
            }
            if (p.FilesFailed > 0)
                parts.Add(L.Plural("ProgressErrors", p.FilesFailed, N(p.FilesFailed)));
            Detail = string.Join(" · ", parts);
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    private static string N(long value) => value.ToString("N0", CultureInfo.CurrentCulture);

    private static string Duration(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}" : $"{span.Minutes}:{span.Seconds:00}";
}
