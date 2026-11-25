namespace NaxCopy.Core;

public enum CopyMode { Copy, Move, Delete }

/// <summary>What to do when a target file already exists. <see cref="Ask"/> defers to <see cref="CopyJob.ConflictResolver"/>.</summary>
/// <summary>
/// What to do when a file already exists at the target. <see cref="OverwriteIfChanged"/> replaces it only when its size
/// or modification time differs from the source, and leaves an equal one alone (in a move, its original is deleted once
/// the contents are checked to be equal). New values go at the end: settings files store the names.
/// </summary>
public enum ConflictPolicy { Ask, Overwrite, Skip, OverwriteIfNewer, KeepBoth, OverwriteIfChanged }

/// <summary>
/// <see cref="OverwriteIfChanged"/> is an answer of the conflict question that the job turns into <see cref="Overwrite"/>,
/// <see cref="Skip"/> or <see cref="AlreadyThere"/>. <see cref="AlreadyThere"/> means that the target of a move looks
/// unchanged. The contents are then compared, and only when they are equal is the original deleted without copying.
/// </summary>
public enum ConflictAction { Overwrite, Skip, KeepBoth, OverwriteIfChanged, AlreadyThere }

public enum JobState { Pending, Planning, Running, Paused, Verifying, Completed, Cancelled, Failed }

/// <param name="Destination">
/// The target folder. For <see cref="CopyMode.Delete"/>: a folder to remove once it is empty afterwards (Explorer's
/// half of a delete too big for the Recycle Bin), or empty.
/// </param>
public sealed record CopyRequest(IReadOnlyList<string> Sources, string Destination, CopyMode Mode)
{
    /// <summary>
    /// Delete only: folders to remove afterwards if they are empty, e.g. the parents of the items a retry deletes again
    /// (a retry deletes exactly the items that failed, not whatever is in their folders by now).
    /// </summary>
    public IReadOnlyList<string> RemoveIfEmpty { get; init; } = [];

    /// <summary>
    /// A source folder's contents go straight into <see cref="Destination"/> instead of into a subfolder with the
    /// source's name, so the destination becomes the copy of the folder (as robocopy does). Used by scheduled syncs.
    /// </summary>
    public bool ContentsOnly { get; init; }

    /// <summary>
    /// Copy only: folder names (with * and ? as wildcards) that are skipped with everything in them, at any depth below
    /// a source folder. A selected source itself is never skipped. Used by scheduled syncs.
    /// </summary>
    public IReadOnlyList<string> ExcludedFolderNames { get; init; } = [];

    /// <summary>
    /// Elevated retry only: failed source items to re-plan inside <see cref="Sources"/> while keeping the original target layout.
    /// </summary>
    public IReadOnlyList<string> RetrySources { get; init; } = [];

    /// <summary>
    /// Elevated retry only: targets created by the earlier attempt that may be replaced without prompting again.
    /// </summary>
    public IReadOnlyList<string> ReplaceableTargets { get; init; } = [];
}

public sealed class CopyOptions
{
    public ConflictPolicy Conflict { get; set; } = ConflictPolicy.Ask;

    /// <summary>Re-read source and target after copying and compare XXH128 hashes. Forced on for cross-volume moves before a source is deleted.</summary>
    public bool Verify { get; set; }

    /// <summary>Worker counts; null picks them from the source and destination media.</summary>
    public CopyTuning? Tuning { get; set; }

    /// <summary>Retries for transient errors (sharing or lock violations) before a file counts as failed.</summary>
    public int Retries { get; set; } = 2;

    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>CopyFile2 with COPY_FILE_NO_BUFFERING for files above the large-file threshold, so big copies don't flush the file cache.</summary>
    public bool UnbufferedLargeFiles { get; set; } = true;

    public bool PreserveDirectoryTimestamps { get; set; } = true;

    public bool CheckFreeSpace { get; set; } = true;

    /// <summary>
    /// Delete with a folder Explorer leaves behind (too big for the Recycle Bin): how long that folder may stay
    /// unchanged while it still has content before it counts as left over. As long as Explorer keeps deleting in it,
    /// Nax-Copy keeps waiting.
    /// </summary>
    public TimeSpan ExplorerIdleTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Move: how long Nax-Copy keeps trying to delete an original that another program has open, once its copy is
    /// verified. A file just downloaded or shown in Explorer's preview is usually let go within seconds (2026-10-22).
    /// </summary>
    public TimeSpan SourceInUseWait { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Retry: targets the earlier attempt of this job created itself. Only these are replaced without asking; every
    /// other existing target goes through the conflict policy, because it may be the user's own file.
    /// </summary>
    public IReadOnlySet<string>? ReplaceableTargets { get; set; }
}

public sealed record ConflictInfo(string Source, string Target, long SourceSize, DateTime SourceModifiedUtc, long TargetSize, DateTime TargetModifiedUtc);

public sealed record ConflictResolution(ConflictAction Action, bool ApplyToAll);

public enum ItemOutcome { Copied, Moved, Skipped, Failed, VerifyFailed }

/// <summary>What went wrong, so the app can say it in the UI language; <see cref="ItemFailure.Message"/> stays English (CLI, logs).</summary>
public enum FailureKind
{
    /// <summary>A plain error; <see cref="ItemFailure.Detail"/> is Windows' own text for it (in the Windows language).</summary>
    Error,
    SourceNotDeleted,
    VerifyMismatch,
    VerifyError,
    LinkNotMoved,
    IntoItself,
    SourceGone,
    FolderReplacesFile,
    FolderLeftByExplorer,
    BinRecordLeft,
    DriveRoot,
    NoSpace,
    /// <summary>Source and target are the same file under two paths (a SUBST letter, a junction); nothing was changed.</summary>
    SameFile,
    /// <summary>A folder of a delete was replaced (for example by a junction) after planning; its content was not deleted.</summary>
    FolderChanged,
    /// <summary>After a lost drive, a file other than the source's content was at the target of a cut-off copy; nothing was replaced.</summary>
    PartialAfterLostDrive,
    /// <summary>A junction or directory link inside a copied folder; links there are not followed. <see cref="ItemFailure.Detail"/> is its target.</summary>
    LinkSkipped,
    /// <summary>A source folder of a move that stayed because it still has content no other failure explains, or couldn't be removed.</summary>
    SourceFolderLeft,
    /// <summary>A drive-relative path such as "D:", which would mean an invisible current folder; refused.</summary>
    NotFullPath,
    /// <summary>A file cannot replace an existing folder.</summary>
    FileReplacesFolder,
}

/// <param name="Message">English, complete (for the CLI, logs and the history).</param>
/// <param name="Detail">
/// The variable part for the UI: Windows' error text (localized by Windows) for <see cref="FailureKind.Error"/>,
/// <see cref="FailureKind.SourceNotDeleted"/>, <see cref="FailureKind.VerifyError"/> and
/// <see cref="FailureKind.BinRecordLeft"/>; the link target for <see cref="FailureKind.LinkNotMoved"/>; the number of
/// items left for <see cref="FailureKind.FolderLeftByExplorer"/>; "needed|free" in bytes for <see cref="FailureKind.NoSpace"/>.
/// </param>
public sealed record ItemFailure(string Source, string Target, string Message, int ErrorCode, bool IsVerification = false,
    FailureKind Kind = FailureKind.Error, string? Detail = null)
{
    /// <summary>
    /// Windows' own text for an exception that carries a Win32 error, in the Windows language (.NET's own exception
    /// texts are always English); otherwise the exception's message.
    /// </summary>
    public static string SystemText(Exception exception) =>
        ((exception.HResult >> 16) & 0x1FFF) == 7 ? SystemText(exception.HResult & 0xFFFF) : exception.Message;

    public static string SystemText(int win32Code) => new System.ComponentModel.Win32Exception(win32Code).Message;
}

public sealed record CopyResult(
    JobState State,
    long FilesCopied,
    long FilesSkipped,
    long FilesVerified,
    long BytesCopied,
    TimeSpan Elapsed,
    IReadOnlyList<ItemFailure> Failures,
    IReadOnlyList<string> Notes)
{
    public double FilesPerSecond => Elapsed.TotalSeconds > 0 ? FilesCopied / Elapsed.TotalSeconds : 0;
    public double BytesPerSecond => Elapsed.TotalSeconds > 0 ? BytesCopied / Elapsed.TotalSeconds : 0;
}

public sealed class InsufficientSpaceException(long required, long available, string destination)
    : IOException($"Not enough free space on {destination}: {ByteFormat.Format(required)} needed, {ByteFormat.Format(available)} free.")
{
    public long Required { get; } = required;
    public long Available { get; } = available;
}

public static class ByteFormat
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    public static string Format(double bytes)
    {
        var unit = 0;
        while (bytes >= 1024 && unit < Units.Length - 1)
        {
            bytes /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes:0} {Units[unit]}" : $"{bytes:0.0} {Units[unit]}";
    }
}
