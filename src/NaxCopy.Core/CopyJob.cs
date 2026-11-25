using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NaxCopy.Core.Native;

[assembly: InternalsVisibleTo("NaxCopy.Core.SmokeTests")]

namespace NaxCopy.Core;

/// <summary>
/// One copy or move: plans the work, creates the folder tree, then copies files on dedicated threads.
/// Small files run many at a time (their cost is per-file latency, not bandwidth); large files run few at a time
/// with CopyFile2 progress callbacks. Errors are collected and the job carries on.
/// A <see cref="CopyMode.Delete"/> request runs the delete engine instead (CopyJob.Delete.cs).
/// </summary>
public sealed unsafe partial class CopyJob
{
    private readonly ManualResetEventSlim _running = new(true);
    private readonly SemaphoreSlim _conflictGate = new(1, 1);
    private readonly ConcurrentQueue<ItemFailure> _failures = new();
    private int _conflictOverride = -1; // ConflictPolicy after "apply to all", -1 = none
    private CopyTuning _tuning = CopyTuning.For(new VolumeMedia("", null, MediaKind.Unknown, false, []), new VolumeMedia("", null, MediaKind.Unknown, false, []));
    private CancellationToken _cancellation;
    private int* _cancelFlag;
    private bool _verify;
    private bool _verifyInParallel;
    private int _waitingForDevice;
    private readonly ConcurrentDictionary<string, byte> _createdTargets = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Targets this job put in place itself (complete copies); a retry may replace exactly these without asking.</summary>
    public IReadOnlySet<string> CreatedTargets => _createdTargets.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

    public CopyJob(CopyRequest request, CopyOptions? options = null)
    {
        Request = request;
        Options = options ?? new CopyOptions();
        _sourceParents = new(() => new ParentCache(this), trackAllValues: true);
    }

    public CopyJob(CopyPlan plan, CopyOptions? options = null)
    {
        Plan = plan;
        Options = options ?? new CopyOptions();
        _sourceParents = new(() => new ParentCache(this), trackAllValues: true);
    }

    public CopyRequest? Request { get; }
    public CopyPlan? Plan { get; private set; }
    public CopyOptions Options { get; }
    public CopyProgress Progress { get; } = new();
    public JobState State => Progress.State;
    public CopyTuning Tuning => _tuning;

    /// <summary>Asked for each conflict while the policy is <see cref="ConflictPolicy.Ask"/>. Calls are serialized. Without a resolver, conflicts are skipped.</summary>
    public Func<ConflictInfo, CancellationToken, Task<ConflictResolution>>? ConflictResolver { get; set; }

    /// <summary>Test-only hook called right before <see cref="FileVerifier.Matches"/> runs on <c>target</c>.</summary>
    internal Action<string>? OnBeforeVerify { get; set; }

    private readonly Lock _pauseLock = new();
    private bool _finished;

    public bool IsPaused
    {
        get
        {
            lock (_pauseLock) return !_finished && !_running.IsSet;
        }
    }

    public void Pause()
    {
        lock (_pauseLock)
        {
            if (_finished) return;
            _running.Reset();
            if (Progress.State == JobState.Running) Progress.State = JobState.Paused;
        }
    }

    public void Resume()
    {
        lock (_pauseLock)
        {
            if (_finished) return;
            if (Progress.State == JobState.Paused) Progress.State = JobState.Running;
            _running.Set();
        }
    }

    public Task<CopyResult> RunAsync(CancellationToken cancellationToken = default) =>
        Task.Factory.StartNew(() => Run(cancellationToken), cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private CopyResult Run(CancellationToken cancellationToken)
    {
        _cancellation = cancellationToken;
        Progress.Clock.Start();
        _cancelFlag = (int*)NativeMemory.AllocZeroed(sizeof(int));
        var cancelFlag = _cancelFlag;
        // Disposed in finally before the flag is freed: Dispose waits for a callback that is running right now.
        var registration = cancellationToken.Register(() =>
        {
            *cancelFlag = 1;
            _running.Set(); // wake paused workers so they see the cancellation
        });

        try
        {
            Progress.State = JobState.Planning;
            if (Request is { Mode: CopyMode.Delete })
            {
                RunDelete(cancellationToken);
                Progress.State = cancellationToken.IsCancellationRequested ? JobState.Cancelled : JobState.Completed;
                return Result();
            }

            Plan ??= CopyPlanner.Plan(Request!, cancellationToken);
            var plan = Plan;
            foreach (var problem in plan.Problems)
                AddFailure(problem);
            if (plan.Mode == CopyMode.Move)
                RecordSourceFolders(plan);

            Progress.TotalFiles = plan.Files.Count;
            Progress.TotalBytes = plan.TotalBytes;

            if (Options.CheckFreeSpace && plan.TotalBytes > 0 && VolumeProbe.GetFreeBytes(ExistingAncestor(plan.Destination)) is { } free
                && free < plan.TotalBytes && SpaceNeeded(plan) is var needed && free < needed)
            {
                AddFailure(new ItemFailure("", plan.Destination, new InsufficientSpaceException(needed, free, plan.Destination).Message, 112,
                    Kind: FailureKind.NoSpace, Detail: $"{needed}|{free}"));
                Progress.State = JobState.Failed;
                return Result();
            }

            var copies = plan.Files.Where(static f => !f.Rename).ToList();
            _verify = Options.Verify || (plan.Mode == CopyMode.Move && copies.Count > 0);
            if (_verify)
                Progress.VerifyTotalReads = 2 * plan.TotalBytes;
            Progress.State = IsPaused ? JobState.Paused : JobState.Running;

            CreateDirectories(plan);

            var firstSource = plan.Files.FirstOrDefault()?.Source ?? plan.Directories.FirstOrDefault()?.Source;
            if (firstSource is not null)
            {
                var sourceMedia = VolumeProbe.Probe(firstSource);
                var destinationMedia = VolumeProbe.Probe(plan.Destination);
                _tuning = Options.Tuning ?? CopyTuning.For(sourceMedia, destinationMedia);
                // Reading source and copy at once halves the check when they are on different disks; on one hard disk
                // (or one whose kind is unknown) the two reads would make the heads seek between them.
                _verifyInParallel = !sourceMedia.SharesDiskWith(destinationMedia)
                    || (sourceMedia.Kind == MediaKind.Ssd && destinationMedia.Kind == MediaKind.Ssd);
            }
            else if (Options.Tuning is not null)
            {
                _tuning = Options.Tuning;
            }

            // Renames are metadata-only; do them first and one at a time.
            RunWorkers([plan.Files.Where(static f => f.Rename).ToList()], 1);

            var small = copies.Where(f => f.Size < _tuning.LargeFileThreshold).ToList();
            var large = copies.Where(f => f.Size >= _tuning.LargeFileThreshold).ToList();
            if (_tuning.LargeFilesAfterSmall)
            {
                RunWorkers([small], _tuning.SmallFileWorkers);
                RunWorkers([large], _tuning.LargeFileWorkers);
            }
            else
            {
                RunWorkers([small, large], _tuning.SmallFileWorkers, _tuning.LargeFileWorkers);
            }

            // The workers' folder handles go first: a folder that is still open can't be removed below.
            foreach (var parents in _sourceParents.Values)
                parents.Dispose();

            if (!cancellationToken.IsCancellationRequested)
            {
                FinishDirectories(plan);
                if (plan.Mode == CopyMode.Move)
                    RemoveEmptySourceDirectories(plan);
            }

            Progress.State = cancellationToken.IsCancellationRequested ? JobState.Cancelled : JobState.Completed;
        }
        catch (OperationCanceledException)
        {
            Progress.State = JobState.Cancelled;
        }
        catch (Exception ex)
        {
            AddFailure(new ItemFailure("", Plan?.Destination ?? "", ex.Message, ex.HResult, Detail: ItemFailure.SystemText(ex)));
            Progress.State = JobState.Failed;
        }
        finally
        {
            foreach (var parents in _sourceParents.Values)
                parents.Dispose(); // again, for a job that ended early (disposing twice does nothing)
            _sourceParents.Dispose();
            Progress.Clock.Stop();
            Progress.CurrentFile = null;
            registration.Dispose();
            _conflictGate.Dispose();
            lock (_pauseLock)
            {
                _finished = true;
                _running.Dispose();
            }
            NativeMemory.Free(cancelFlag);
            _cancelFlag = null;
        }

        return Result();
    }

    /// <summary>
    /// Space a copy really takes: a file that replaces an existing one only needs the difference (a re-copy of an
    /// already copied folder needs almost nothing). Only computed when the plain total doesn't fit, since it reads
    /// every target's size.
    /// </summary>
    private static long SpaceNeeded(CopyPlan plan)
    {
        long needed = 0;
        foreach (var file in plan.Files)
        {
            if (file.Rename)
                continue;
            var existing = new FileInfo(file.Target);
            needed += Math.Max(0, file.Size - (existing.Exists ? existing.Length : 0));
        }
        return needed;
    }

    /// <summary>
    /// Deletes a move's original once its copy is verified. An original that another program has open (a browser
    /// finishing a download, a virus scan, Explorer's preview) is tried again for up to
    /// <see cref="CopyOptions.SourceInUseWait"/>. Null when deleted, else the last error.
    /// </summary>
    /// <remarks>
    /// The original is deleted by name relative to a handle on its folder, and only when that folder is still the one
    /// the move planned (<see cref="CopyPlan.SourceFolders"/>). Deleting by path followed a folder that another program
    /// had replaced by a junction in the meantime, and an elevated move could then delete a file of the same name
    /// anywhere (review 2026-10-28). In a folder without an identity (FAT, or one whose ID can't be read) originals are
    /// deleted by path, but never once that folder has become a link.
    /// </remarks>
    private Exception? DeleteSource(string source)
    {
        var parent = Path.GetDirectoryName(source);
        Microsoft.Win32.SafeHandles.SafeFileHandle? folder = null;
        if (parent is not null && _plannedFolders.ContainsKey(parent))
        {
            var parents = _sourceParents.Value!;
            folder = parents.Open(parent);
            if (folder is null)
                return parents.LastError == 0
                    ? new IOException($"The folder {parent} was replaced after the move was planned (for example by a link), so the original was not deleted.")
                    : new IOException(new System.ComponentModel.Win32Exception(parents.LastError).Message, parents.LastError);
        }
        else if (parent is not null && _unidentifiedFolders.Contains(parent) && _sourceParents.Value!.BecameLink(parent, cached: false) is { } changed)
        {
            // No identity (FAT, or a folder whose ID can't be read): at least never through a folder that became a link.
            return new IOException($"The folder {changed} was replaced by a link after the move was planned, so the original was not deleted.");
        }

        var waited = System.Diagnostics.Stopwatch.StartNew();
        var pause = TimeSpan.FromMilliseconds(250);
        while (true)
        {
            int code;
            Exception? error = null;
            if (folder is not null)
            {
                // One open without following a link at the name, and a POSIX delete that ignores read-only.
                code = DeleteInFolder(folder, new DeleteEntry(source, 0, FileAttributes.Normal));
                if (code is 0)
                    return null;
                error = new IOException(new System.ComponentModel.Win32Exception(code).Message, code);
            }
            else
            {
                code = DeleteOnce(new DeleteEntry(source, 0, FileAttributes.Normal));
                if (code is 0 or Win32.ErrorFileNotFound or Win32.ErrorPathNotFound) return null;
                error = new IOException(new Win32Exception(code).Message, code);
            }
            if (code is not (Win32.ErrorSharingViolation or Win32.ErrorLockViolation) || waited.Elapsed + pause > Options.SourceInUseWait
                || _cancellation.WaitHandle.WaitOne(pause))
                return error;
            pause = TimeSpan.FromMilliseconds(Math.Min(pause.TotalMilliseconds * 2, 2000));
        }
    }

    /// <summary>Each worker's handle on the source folder it is deleting originals in (moves only).</summary>
    private readonly ThreadLocal<ParentCache> _sourceParents;

    /// <summary>Sources this run left in place: skipped, failed, or refused while planning.</summary>
    private readonly ConcurrentDictionary<string, byte> _left = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>All folders of a move, for the link check that walks up from a folder without identity.</summary>
    private readonly HashSet<string> _moveFolders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What this run left in place, for a retry to account for.</summary>
    public IReadOnlySet<string> LeftSources => _left.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The identity of every folder that holds an original of this move, taken right after planning. A retry starts
    /// with the identities of the first run and only adds folders it hasn't seen.
    /// </summary>
    private void RecordSourceFolders(CopyPlan plan)
    {
        foreach (var folder in plan.Files.Select(static f => Path.GetDirectoryName(f.Source)).OfType<string>() // renames too: an equal target deletes their original
                     .Concat(plan.SourceDirectoriesToRemove)
                     .Concat(plan.SourceDirectoriesToRemove.Select(static path => Path.GetDirectoryName(path)).OfType<string>())
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (plan.SourceFolders.ContainsKey(folder))
                continue;
            if (FileIdentity.Of(folder) is { } identity)
                plan.SourceFolders[folder] = identity;
            else
                _unidentifiedFolders.Add(folder); // checked for having become a link before each delete by path
        }
        foreach (var (folder, identity) in plan.SourceFolders)
            _plannedFolders[folder] = identity;
        // Every folder of the move, files or not: the link check before a delete by path walks up through all of them
        // to the selected folder, so a grandparent replaced by a link is caught too (review 2026-10-28).
        _moveFolders.UnionWith(plan.Directories.Select(static d => d.Source));
        _moveFolders.UnionWith(plan.SourceFolders.Keys);
        _moveFolders.UnionWith(_unidentifiedFolders);
    }

    private CopyResult Result() => new(
        Progress.State,
        Interlocked.Read(ref Progress.FilesCopied),
        Interlocked.Read(ref Progress.FilesSkipped),
        Interlocked.Read(ref Progress.FilesVerified),
        Interlocked.Read(ref Progress.BytesCopied),
        Progress.Clock.Elapsed,
        [.. _failures],
        Plan?.Notes ?? _notes);

    /// <summary>Runs lists[i] on counts[i] threads each, all lists at the same time, and waits for all of them.</summary>
    private void RunWorkers(List<PlannedFile>[] lists, params int[] counts)
    {
        var threads = new List<Thread>();
        for (var l = 0; l < lists.Length; l++)
        {
            var list = lists[l];
            if (list.Count == 0)
                continue;
            var next = new StrongBox<int>(-1);
            for (var t = 0; t < Math.Clamp(counts[l], 1, list.Count); t++)
            {
                var thread = new Thread(() => WorkerLoop(list, next)) { IsBackground = true, Name = "NaxCopy worker" };
                threads.Add(thread);
                thread.Start();
            }
        }
        foreach (var thread in threads)
            thread.Join();
    }

    private void WorkerLoop(List<PlannedFile> list, StrongBox<int> next)
    {
        while (!_cancellation.IsCancellationRequested)
        {
            try
            {
                _running.Wait(_cancellation);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            var index = Interlocked.Increment(ref next.Value);
            if (index >= list.Count)
                return;
            LargeCopyState? state = null;
            try
            {
                Process(list[index], state = new LargeCopyState(this));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Anything unexpected fails this file only; a worker thread must never take the process down.
                Fail(list[index], list[index].Target, ex.Message, ex.HResult & 0xFFFF, state);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void Process(PlannedFile file, LargeCopyState state)
    {
        Progress.CurrentFile = file.Source;
        var target = file.Target;
        var overwrite = false;
        var attempt = 0;
        var deviceRetries = 0;
        // Targets of direct copies (small file, no conflict) cut off by a lost drive: each may hold a partial file.
        HashSet<string>? cutOff = null;
        var alreadyThere = false; // a move's target was found equal to the source: nothing to copy, the original goes
        var verifiedBeforeSwap = false;

        while (!alreadyThere)
        {
            if (state.Reported != 0)
            {
                Interlocked.Add(ref Progress.BytesDone, -state.Reported); // a retry starts the file over
                state.Reported = 0;
            }

            int code;
            // A large file counts as copying from its first chunk to its last (OnLargeFileProgress): opening and
            // preparing a 2 GB file on a USB disk, and closing it, take a moment with no bytes moving, which made the
            // copy rate dip at every file and start near 0. Everything else counts for the whole call.
            var timedByChunks = !file.Rename && file.Size >= _tuning.LargeFileThreshold;
            if (!timedByChunks)
                Progress.Copying.Enter();
            try
            {
                code = file.Rename ? MoveOnce(file.Source, target, overwrite) : CopyOnce(file, target, overwrite, state, out verifiedBeforeSwap);
            }
            catch (StagedVerificationException ex)
            {
                var cause = ex.InnerException;
                Fail(file, target, ex.Message, cause is null ? 0 : cause.HResult & 0xFFFF, state, verification: true,
                    kind: cause is null ? FailureKind.VerifyMismatch : FailureKind.VerifyError,
                    detail: cause is null ? null : ItemFailure.SystemText(cause));
                return;
            }
            finally
            {
                if (!timedByChunks)
                    Progress.Copying.Exit();
                else if (state.Working)
                {
                    state.Working = false;
                    Progress.Copying.Exit();
                }
            }
            if (code == 0)
            {
                if (!file.Rename)
                    _createdTargets.TryAdd(target, 0);
                break;
            }

            if ((code is Win32.ErrorFileExists or Win32.ErrorAlreadyExists
                    || (code == Win32.ErrorAccessDenied && !file.IsDirectory && Directory.Exists(Win32.Extended(target))))
                && !overwrite)
            {
                // The "existing target" may be the source itself under another path (a SUBST letter, a junction).
                // Replacing it would copy the file onto itself, and a move would then delete the only copy.
                if (FileIdentity.Same(file.Source, target))
                {
                    Fail(file, target, "Source and target are the same file; nothing was changed.", code, state, kind: FailureKind.SameFile);
                    return;
                }
                var targetIsDirectory = Directory.Exists(Win32.Extended(target));
                if (file.IsDirectory != targetIsDirectory)
                {
                    var effectivePolicy = _conflictOverride >= 0 ? (ConflictPolicy)_conflictOverride : Options.Conflict;
                    if (effectivePolicy == ConflictPolicy.KeepBoth)
                    {
                        target = PathNames.Unique(target);
                        continue;
                    }
                    if (file.IsDirectory)
                        Fail(file, target, "A folder cannot replace an existing file.", code, state, kind: FailureKind.FolderReplacesFile);
                    else
                        Fail(file, target, "A file cannot replace an existing folder.", code, state, kind: FailureKind.FileReplacesFolder);
                    return;
                }
                // A retry replaces what its own earlier attempt created; anything else may be the user's file.
                if (!file.Rename && Options.ReplaceableTargets?.Contains(target) == true)
                {
                    overwrite = true;
                    continue;
                }
                // A direct copy cut off by a lost drive may have left a partial file, which it can't remove from a
                // vanished drive. Whether the file there now is that partial copy or someone else's file (created while
                // the drive was away, or on another disk under the same letter) can't be told reliably: creation times
                // depend on clocks and NTFS name tunnelling (review 2026-10-28). So it is never replaced without the
                // user's policy, and never kept silently as "skipped" either. A file equal to the source is a finished
                // copy; with "replace" it is replaced as usual; anything else fails visibly.
                if (!file.Rename && cutOff?.Contains(target) == true)
                {
                    if (SameContent(file.Source, target))
                        break; // the cut-off attempt had finished, or the file is identical anyway
                    // "Replace" as the policy, or as an answer given with "apply to all" (review 2026-10-28).
                    if ((_conflictOverride >= 0 ? (ConflictPolicy)_conflictOverride : Options.Conflict) is ConflictPolicy.Overwrite or ConflictPolicy.OverwriteIfChanged)
                    {
                        overwrite = true;
                        continue;
                    }
                    Fail(file, target, "After the drive came back, a different file was at the target: an incomplete copy from the interrupted attempt, or another file. Nothing was replaced.",
                        code, state, kind: FailureKind.PartialAfterLostDrive);
                    return;
                }
                switch (ResolveConflict(file, target))
                {
                    case ConflictAction.Skip:
                        Complete(file, ItemOutcome.Skipped, state);
                        return;
                    case ConflictAction.KeepBoth:
                        target = PathNames.Unique(target);
                        continue;
                    case ConflictAction.Overwrite when file.IsDirectory:
                        Fail(file, target, "A folder cannot replace an existing file.", code, state, kind: FailureKind.FolderReplacesFile);
                        return;
                    case ConflictAction.Overwrite:
                        if (file.Rename)
                            ClearBlockingAttributes(target); // a staged copy clears them only right before the swap (CopyOnce)
                        overwrite = true;
                        continue;
                    case ConflictAction.AlreadyThere:
                        // A move whose target looks unchanged: compare the contents first. Equal, the original is
                        // deleted below without copying. Different after all, the target is replaced like any changed file.
                        try
                        {
                            if (!Verify(file, target, state, precheck: true))
                            {
                                overwrite = true;
                                continue;
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            Fail(file, target, "Verification failed: " + ex.Message, ex.HResult & 0xFFFF, state, verification: true,
                                kind: FailureKind.VerifyError, detail: ItemFailure.SystemText(ex));
                            return;
                        }
                        SettleVerify(file, state);
                        Interlocked.Increment(ref Progress.FilesVerified);
                        alreadyThere = true;
                        continue;
                }
            }

            if (code == Win32.ErrorRequestAborted && _cancellation.IsCancellationRequested)
                return;

            // An unplugged or not-ready drive: wait until it is back, then copy the file again from the start.
            if (IsDeviceLost(code, file.Source, target) && deviceRetries++ < MaxDeviceRetries)
            {
                // A staged copy left at most a temporary file; a direct one may have left a partial target.
                if (!file.Rename && !overwrite && file.Size < _tuning.LargeFileThreshold)
                    (cutOff ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(target);
                if (!WaitForDevices(file.Source, target))
                    return; // cancelled while waiting
                continue;
            }

            if (code is Win32.ErrorSharingViolation or Win32.ErrorLockViolation && attempt++ < Options.Retries)
            {
                Thread.Sleep(Options.RetryDelay);
                continue;
            }

            Fail(file, target, new Win32Exception(code).Message, code, state);
            return;
        }

        if (!file.Rename && Plan!.Mode == CopyMode.Move && file.CreationUtc != default && !alreadyThere)
        {
            // Windows' own move between drives keeps the creation time; CopyFile2 gives the copy a new one.
            try
            {
                File.SetCreationTimeUtc(target, file.CreationUtc);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // The data is what matters; a creation time that couldn't be set doesn't fail the file.
            }
        }

        if (!file.Rename && _verify && !alreadyThere) // an equal target was compared already
        {
            var isUnstagedNewTarget = !verifiedBeforeSwap && !overwrite && file.Size < _tuning.LargeFileThreshold;
            try
            {
                if (!verifiedBeforeSwap && !Verify(file, target, state))
                {
                    if (isUnstagedNewTarget)
                    {
                        DeleteQuietly(target);
                        _createdTargets.TryRemove(target, out _);
                    }
                    Fail(file, target, "Verification failed: the copy differs from the source.", 0, state, verification: true, kind: FailureKind.VerifyMismatch);
                    return;
                }
                Interlocked.Increment(ref Progress.FilesVerified);
            }
            catch (OperationCanceledException)
            {
                if (isUnstagedNewTarget)
                {
                    DeleteQuietly(target);
                    _createdTargets.TryRemove(target, out _);
                }
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (isUnstagedNewTarget)
                {
                    DeleteQuietly(target);
                    _createdTargets.TryRemove(target, out _);
                }
                Fail(file, target, "Verification failed: " + ex.Message, ex.HResult & 0xFFFF, state, verification: true,
                    kind: FailureKind.VerifyError, detail: ItemFailure.SystemText(ex));
                return;
            }
        }

        // A copied original goes once its copy is checked. So does the original of a rename (a move within one drive)
        // whose target was found equal to it, since the rename itself couldn't happen (review 2026-10-30).
        var deletesOriginal = Plan!.Mode == CopyMode.Move && (!file.Rename || alreadyThere);
        if (deletesOriginal && FileIdentity.Same(file.Source, target))
        {
            // Last guard before deleting an original: never when "the copy" is the original itself.
            Fail(file, target, "Source and target are the same file; nothing was deleted.", 0, state, kind: FailureKind.SameFile);
            return;
        }

        if (deletesOriginal && DeleteSource(file.Source) is { } deleteError)
        {
            Fail(file, target, "Copied, but the source could not be deleted: " + deleteError.Message, deleteError.HResult & 0xFFFF, state,
                kind: FailureKind.SourceNotDeleted, detail: ItemFailure.SystemText(deleteError));
            return;
        }

        Complete(file, ItemOutcome.Copied, state);
    }

    /// <summary>
    /// A large file, and every file that replaces an existing one, is written under a unique temporary name next to the
    /// target and renamed to the target name only once it is complete. A copy that is killed, crashes or loses power
    /// half way therefore leaves no damaged large file under the real name (CopyFile2 sets the full length first, so
    /// such a file looked complete and newer), and a replaced original stays until the new copy is whole.
    /// Small files without a conflict are copied directly: the extra rename cost 60% of the small-file rate
    /// (from 4,400 to 1,780 files/s, measured 2026-10-27), and a small file takes about a millisecond, so a crash can leave
    /// at most one incomplete small file per worker.
    /// </summary>
    private int CopyOnce(PlannedFile file, string target, bool overwrite, LargeCopyState state, out bool verified)
    {
        verified = false;
        if (!overwrite && file.Size < _tuning.LargeFileThreshold)
            return CopyOnceDirect(file, target, overwrite: false, state);
        var extendedTarget = Win32.Extended(target);
        if (!overwrite && Path.Exists(extendedTarget))
            return Win32.ErrorFileExists; // before copying anything; the rename below catches a target that appears meanwhile
        if (file.Size >= _tuning.LargeFileThreshold)
            RemoveStaleStaging(target);
        string staging = "";
        int code = 0;
        for (var stagingAttempt = 0; stagingAttempt < 4; stagingAttempt++)
        {
            staging = StagingName(target);
            code = CopyOnceDirect(file, staging, overwrite: false, state);
            if (code is not (Win32.ErrorFileExists or Win32.ErrorAlreadyExists))
                break;
        }
        if (code != 0)
        {
            if (code is not (Win32.ErrorFileExists or Win32.ErrorAlreadyExists)) DeleteQuietly(staging);
            return code;
        }
        try
        {
            if (_verify)
            {
                var pausedCopying = file.Size < _tuning.LargeFileThreshold;
                if (pausedCopying)
                    Progress.Copying.Exit();
                try
                {
                    verified = Verify(file, staging, state);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new StagedVerificationException("Verification failed: " + ex.Message, ex);
                }
                finally
                {
                    if (pausedCopying)
                        Progress.Copying.Enter();
                }
                if (!verified)
                    throw new StagedVerificationException("Verification failed: the copy differs from the source.");
            }
            _cancellation.ThrowIfCancellationRequested();

            // The file being replaced keeps its attributes until the new copy is complete: they are cleared only now
            // (a read-only target can't be replaced) and put back if the swap fails (review 2026-10-28).
            var cleared = overwrite ? ClearBlockingAttributesFor(extendedTarget) : null;
            if (!Win32.MoveFileEx(Win32.Extended(staging), extendedTarget, overwrite ? Win32.MoveFileReplaceExisting : 0))
            {
                code = Marshal.GetLastPInvokeError();
                if (cleared is { Identity: { } identity } original)
                {
                    using var handle = Win32.CreateFile(extendedTarget, Win32.FileReadAttributes | Win32.FileWriteAttributes,
                        Win32.ShareAll, 0, Win32.OpenExisting, Win32.FlagOpenReparsePoint, 0);
                    if (!handle.IsInvalid && FileIdentity.Of(handle) == identity)
                        SetHandleAttributes(handle, original.Attributes);
                }
            }
        }
        finally
        {
            DeleteQuietly(staging);
        }
        return code;
    }

    private sealed class StagedVerificationException(string message, Exception? cause = null) : IOException(message, cause);

    /// <summary>Clears read-only, hidden and system on a file; returns its attributes before, or null when nothing changed.</summary>
    private static (FileIdentity? Identity, FileAttributes Attributes)? ClearBlockingAttributesFor(string path)
    {
        const FileAttributes blocking = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;
        using var handle = Win32.CreateFile(Win32.Extended(path), Win32.FileReadAttributes | Win32.FileWriteAttributes,
            Win32.ShareAll, 0, Win32.OpenExisting, Win32.FlagOpenReparsePoint, 0);
        if (!handle.IsInvalid && ReadHandleAttributes(handle) is { } attributes &&
            (attributes & blocking) != 0 && (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0 &&
            SetHandleAttributes(handle, attributes & ~blocking))
            return (FileIdentity.Of(handle), attributes);
        return null;
    }

    private static FileAttributes? ReadHandleAttributes(Microsoft.Win32.SafeHandles.SafeFileHandle file)
    {
        Win32.FileBasicInformation info;
        return Win32.GetFileInformationByHandleEx(file, Win32.FileBasicInfo, &info, (uint)sizeof(Win32.FileBasicInformation))
            ? info.Attributes : null;
    }

    private static bool SetHandleAttributes(Microsoft.Win32.SafeHandles.SafeFileHandle file, FileAttributes attributes)
    {
        var info = new Win32.FileBasicInformation { Attributes = attributes == 0 ? FileAttributes.Normal : attributes };
        return Win32.SetFileInformationByHandle(file, Win32.FileBasicInfo, &info, (uint)sizeof(Win32.FileBasicInformation));
    }

    private const string StagingMarker = ".naxcopy-";
    private const int MaxNameLength = 255;
    private const int StagingSuffixLength = 21; // ".naxcopy-1a2b3c4d.tmp"

    /// <summary>
    /// "name.ext.naxcopy-1a2b3c4d.tmp": unique per attempt, so it never meets a user's file or another worker's. A name
    /// too long for the suffix (more than 234 characters) gets the short form ".naxcopy-1a2b3c4d.tmp" in the same folder,
    /// because a name part may have at most 255 characters and the copy would otherwise fail although its target is valid.
    /// </summary>
    private static string StagingName(string target)
    {
        var suffix = $"{StagingMarker}{Random.Shared.Next():x8}.tmp";
        return Path.GetFileName(target).Length + StagingSuffixLength <= MaxNameLength
            ? target + suffix
            : Path.Join(Path.GetDirectoryName(target), suffix);
    }

    /// <summary>
    /// Temporary files of this target left by a copy that was killed earlier (checked for large files only, where they
    /// cost space). One that a running copy still has open (another job copying to the same name) is left alone. The
    /// short temporary names of very long targets can't be told apart and are not cleaned up.
    /// </summary>
    private static void RemoveStaleStaging(string target)
    {
        if (Path.GetFileName(target).Length + StagingSuffixLength > MaxNameLength)
            return;
        try
        {
            var folder = Path.GetDirectoryName(target)!;
            var prefix = Path.GetFileName(target) + StagingMarker;
            foreach (var leftover in Directory.EnumerateFiles(Win32.Extended(folder), prefix + "*.tmp"))
            {
                var tail = Path.GetFileName(leftover)[prefix.Length..];
                if (tail.Length == 12 && tail.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && uint.TryParse(tail[..8], System.Globalization.NumberStyles.HexNumber, null, out _)
                    && !InUse(leftover))
                    DeleteQuietly(leftover);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing to clean, or not now.
        }
    }

    /// <summary>True when another handle has the file open (opening it without sharing fails then).</summary>
    private static bool InUse(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 1);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            var extended = Win32.Extended(path);
            if (File.Exists(extended))
            {
                File.SetAttributes(extended, FileAttributes.Normal);
                File.Delete(extended);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left over; a later copy of a large file to this name removes it.
        }
    }

    /// <summary>True when both files have the same length and bytes (used for small files only, so they are read whole).</summary>
    private static bool SameContent(string source, string target)
    {
        try
        {
            var first = new FileInfo(Win32.Extended(source));
            var second = new FileInfo(Win32.Extended(target));
            return first.Length == second.Length && first.Length <= 64L * 1024 * 1024
                && File.ReadAllBytes(first.FullName).AsSpan().SequenceEqual(File.ReadAllBytes(second.FullName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private const int MaxDeviceRetries = 20;

    /// <summary>
    /// The drive of the source or target is gone (unplugged USB disk, card reader, drive not ready). Codes such as
    /// "path not found" count only when the drive's root is really missing, so an ordinary missing folder still fails.
    /// </summary>
    private static bool IsDeviceLost(int code, string source, string target)
    {
        if (code is 21 /* NOT_READY */ or 55 /* DEV_NOT_EXIST */ or 433 /* NO_SUCH_DEVICE */ or 1167 /* DEVICE_NOT_CONNECTED */
            or 1005 /* UNRECOGNIZED_VOLUME */ or 1117 /* IO_DEVICE */ or 31 /* GEN_FAILURE */ or 15 /* INVALID_DRIVE */)
            return true;
        return code is Win32.ErrorFileNotFound or Win32.ErrorPathNotFound && (!RootReachable(source) || !RootReachable(target));
    }

    private static bool RootReachable(string path) => Path.GetPathRoot(path) is { Length: > 0 } root && Directory.Exists(root);

    /// <summary>Waits (job shows "waiting for drive") until both drives answer again. False when cancelled.</summary>
    private bool WaitForDevices(string source, string target)
    {
        var missing = !RootReachable(source) ? Path.GetPathRoot(source) : !RootReachable(target) ? Path.GetPathRoot(target) : null;
        if (missing is null)
        {
            Thread.Sleep(1000); // the drive answers again already (or never stopped): one short pause before trying again
            return !_cancellation.IsCancellationRequested;
        }
        Interlocked.Increment(ref _waitingForDevice);
        Progress.WaitingFor = missing;
        try
        {
            while (!_cancellation.IsCancellationRequested)
            {
                if (RootReachable(source) && RootReachable(target))
                {
                    Thread.Sleep(1000); // a drive that just reappeared is often not ready for writes yet
                    return !_cancellation.IsCancellationRequested;
                }
                _cancellation.WaitHandle.WaitOne(1000);
            }
            return false;
        }
        finally
        {
            if (Interlocked.Decrement(ref _waitingForDevice) == 0)
                Progress.WaitingFor = null;
        }
    }

    private int CopyOnceDirect(PlannedFile file, string target, bool overwrite, LargeCopyState state)
    {
        var parameters = new Win32.CopyFile2ExtendedParameters
        {
            Size = (uint)sizeof(Win32.CopyFile2ExtendedParameters),
            CopyFlags = overwrite ? 0 : Win32.CopyFileFailIfExists,
            Cancel = _cancelFlag,
        };

        if (file.Size < _tuning.LargeFileThreshold)
            return Win32.Win32FromHResult(Win32.CopyFile2(Win32.Extended(file.Source), Win32.Extended(target), &parameters));

        if (Options.UnbufferedLargeFiles)
            parameters.CopyFlags |= Win32.CopyFileNoBuffering;
        var handle = GCHandle.Alloc(state);
        try
        {
            parameters.ProgressRoutine = &OnLargeFileProgress;
            parameters.CallbackContext = (void*)GCHandle.ToIntPtr(handle);
            return Win32.Win32FromHResult(Win32.CopyFile2(Win32.Extended(file.Source), Win32.Extended(target), &parameters));
        }
        finally
        {
            handle.Free();
        }
    }

    private static int MoveOnce(string source, string target, bool overwrite) =>
        Win32.MoveFileEx(Win32.Extended(source), Win32.Extended(target), overwrite ? Win32.MoveFileReplaceExisting : 0)
            ? 0
            : Marshal.GetLastPInvokeError();

    /// <summary>Reads source and copy back and compares them, counting the reads into the progress. Pausing the job pauses the check.</summary>
    private bool Verify(PlannedFile file, string target, LargeCopyState state, bool precheck = false)
    {
        var expected = 2 * file.Size;
        var countTowardTotal = !precheck && !state.VerifyCounted;
        long sourceRead = 0, targetRead = 0, read = 0;
        var gate = new Lock();
        Interlocked.Add(ref Progress.VerifyingReads, expected);
        Progress.Verifying.Enter();
        try
        {
            // Reading both at once pays off for large files only; for a small file a second thread costs more than it saves.
            OnBeforeVerify?.Invoke(target);
            var parallel = _verifyInParallel && file.Size >= _tuning.LargeFileThreshold;
            return FileVerifier.Matches(file.Source, target, _cancellation, parallel, (bytes, isCopy) =>
            {
                long delta;
                lock (gate)
                {
                    if (isCopy)
                        targetRead += bytes;
                    else
                        sourceRead += bytes;
                    // Read at the same time, the check is as far as the slower of the two (a source on an SSD is
                    // through long before the copy on a hard disk); one after the other, both reads take their time.
                    var now = parallel ? 2 * Math.Min(sourceRead, targetRead) : sourceRead + targetRead;
                    delta = now - read;
                    read = now;
                }
                if (delta != 0)
                {
                    Interlocked.Add(ref Progress.VerifyingDoneReads, delta);
                    if (countTowardTotal) Interlocked.Add(ref Progress.VerifiedReads, delta);
                    Interlocked.Add(ref Progress.ComparedReads, delta);
                }
                if (!_running.IsSet)
                    _running.Wait(_cancellation);
            });
        }
        finally
        {
            // Whatever happened, this file's share of the check is settled now.
            long done;
            lock (gate)
                done = read;
            Progress.Verifying.Exit();
            Interlocked.Add(ref Progress.VerifyingReads, -expected);
            Interlocked.Add(ref Progress.VerifyingDoneReads, -done);
            if (countTowardTotal)
            {
                Interlocked.Add(ref Progress.VerifiedReads, expected - done);
                state.VerifyCounted = true;
            }
        }
    }

    private sealed class LargeCopyState(CopyJob job)
    {
        public readonly CopyJob Job = job;
        public long Reported;
        public bool VerifyCounted;
        public bool Working; // inside Progress.Copying between the first and the last chunk of a large file

    }

    [UnmanagedCallersOnly]
    private static int OnLargeFileProgress(Win32.CopyFile2Message* message, void* context)
    {
        try { return ReportLargeFileProgress(message, context); }
        catch (Exception) { return Win32.CopyFile2ProgressCancel; }
    }

    private static int ReportLargeFileProgress(Win32.CopyFile2Message* message, void* context)
    {
        var state = (LargeCopyState)GCHandle.FromIntPtr((nint)context).Target!;
        var job = state.Job;
        if (message->Type == Win32.CopyFile2CallbackChunkFinished)
        {
            var delta = (long)message->TotalBytesTransferred - state.Reported;
            state.Reported += delta;
            Interlocked.Add(ref job.Progress.BytesDone, delta);
            // The first chunk's own time is lost to the rate (it started before this call); one chunk of a large file is small.
            if (!state.Working && message->TotalBytesTransferred < message->TotalFileSize)
            {
                state.Working = true;
                job.Progress.Copying.Enter();
            }
            else if (state.Working && message->TotalBytesTransferred >= message->TotalFileSize)
            {
                state.Working = false;
                job.Progress.Copying.Exit();
            }
        }

        if (!job._running.IsSet)
        {
            try
            {
                job._running.Wait(job._cancellation); // pause in the middle of a large file
            }
            catch (OperationCanceledException)
            {
                return Win32.CopyFile2ProgressCancel;
            }
        }
        return job._cancellation.IsCancellationRequested ? Win32.CopyFile2ProgressCancel : Win32.CopyFile2ProgressContinue;
    }

    /// <summary>
    /// "Replace only changed files": an existing file with the source's size and modification time (within 2 s, the
    /// precision of FAT and of some network shares) counts as unchanged. A copy skips it, and a move compares the
    /// contents and then deletes the original (<see cref="ConflictAction.AlreadyThere"/>). Any other file is replaced.
    /// </summary>
    private ConflictAction ByChange(PlannedFile file, string target)
    {
        if (file.IsDirectory)
            return ConflictAction.Overwrite; // a folder against an existing file: reported as such, never compared
        var existing = new FileInfo(Win32.Extended(target));
        var unchanged = existing.Exists && existing.Length == file.Size
            && (existing.LastWriteTimeUtc - file.LastWriteUtc).Duration() <= TimeSpan.FromSeconds(2);
        if (!unchanged)
            return ConflictAction.Overwrite;
        return Plan!.Mode == CopyMode.Move ? ConflictAction.AlreadyThere : ConflictAction.Skip;
    }

    private ConflictAction ResolveConflict(PlannedFile file, string target)
    {
        var policy = _conflictOverride >= 0 ? (ConflictPolicy)_conflictOverride : Options.Conflict;
        switch (policy)
        {
            case ConflictPolicy.Overwrite:
                return ConflictAction.Overwrite;
            case ConflictPolicy.Skip:
                return ConflictAction.Skip;
            case ConflictPolicy.KeepBoth:
                return ConflictAction.KeepBoth;
            case ConflictPolicy.OverwriteIfNewer:
                return file.LastWriteUtc > File.GetLastWriteTimeUtc(target) ? ConflictAction.Overwrite : ConflictAction.Skip;
            case ConflictPolicy.OverwriteIfChanged:
                return ByChange(file, target);
        }

        if (ConflictResolver is null)
            return ConflictAction.Skip;

        _conflictGate.Wait(_cancellation);
        try
        {
            if (_conflictOverride >= 0)
                return ResolveConflict(file, target); // another worker's answer now applies to all

            var existing = new FileInfo(target);
            var info = new ConflictInfo(file.Source, target, file.Size, file.LastWriteUtc,
                existing.Exists ? existing.Length : 0, existing.Exists ? existing.LastWriteTimeUtc : default);
            var resolution = ConflictResolver(info, _cancellation).GetAwaiter().GetResult();
            if (resolution.ApplyToAll)
            {
                Interlocked.Exchange(ref _conflictOverride, (int)(resolution.Action switch
                {
                    ConflictAction.Overwrite => ConflictPolicy.Overwrite,
                    ConflictAction.KeepBoth => ConflictPolicy.KeepBoth,
                    ConflictAction.OverwriteIfChanged => ConflictPolicy.OverwriteIfChanged,
                    _ => ConflictPolicy.Skip,
                }));
            }
            return resolution.Action == ConflictAction.OverwriteIfChanged ? ByChange(file, target) : resolution.Action;
        }
        finally
        {
            _conflictGate.Release();
        }
    }

    private void Complete(PlannedFile file, ItemOutcome outcome, LargeCopyState state)
    {
        var size = file.Rename ? 0 : file.Size;
        Interlocked.Add(ref Progress.BytesDone, size - state.Reported);
        SettleVerify(file, state);
        if (outcome == ItemOutcome.Skipped)
        {
            _left.TryAdd(file.Source, 0);
            Interlocked.Increment(ref Progress.FilesSkipped);
        }
        else
        {
            Interlocked.Increment(ref Progress.FilesCopied);
            Interlocked.Add(ref Progress.BytesCopied, size);
        }
        Interlocked.Increment(ref Progress.FilesDone);
    }

    private void Fail(PlannedFile file, string target, string message, int code, LargeCopyState? state, bool verification = false,
        FailureKind kind = FailureKind.Error, string? detail = null)
    {
        Interlocked.Add(ref Progress.BytesDone, (file.Rename ? 0 : file.Size) - (state?.Reported ?? 0));
        SettleVerify(file, state);
        Interlocked.Increment(ref Progress.FilesDone);
        _left.TryAdd(file.Source, 0);
        _failures.Enqueue(new ItemFailure(file.Source, target, message, code, verification, kind, detail ?? (kind == FailureKind.Error ? message : null)));
        Interlocked.Increment(ref Progress.FilesFailed);
    }

    /// <summary>A file that ends without being checked (skipped, failed) no longer has a check ahead of it.</summary>
    private void SettleVerify(PlannedFile file, LargeCopyState? state)
    {
        if (!_verify || file.Rename || state is { VerifyCounted: true })
            return;
        Interlocked.Add(ref Progress.VerifiedReads, 2 * file.Size);
        if (state is not null)
            state.VerifyCounted = true;
    }

    private void AddFailure(ItemFailure failure)
    {
        if (failure.Source.Length > 0)
            _left.TryAdd(failure.Source, 0);
        _failures.Enqueue(failure);
        Interlocked.Increment(ref Progress.FilesFailed);
    }

    private void CreateDirectories(CopyPlan plan)
    {
        Directory.CreateDirectory(plan.Destination);
        foreach (var directory in plan.Directories)
        {
            _cancellation.ThrowIfCancellationRequested();
            try
            {
                Directory.CreateDirectory(directory.Target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AddFailure(new ItemFailure(directory.Source, directory.Target, ex.Message, ex.HResult & 0xFFFF, Detail: ItemFailure.SystemText(ex)));
            }
        }
    }

    /// <summary>Folder timestamps and attributes last: writing files into a folder changes its modified time.</summary>
    private void FinishDirectories(CopyPlan plan)
    {
        const FileAttributes carried = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReadOnly | FileAttributes.NotContentIndexed;
        for (var i = plan.Directories.Count - 1; i >= 0; i--)
        {
            var directory = plan.Directories[i];
            if (directory.KeepTarget)
                continue; // the user's own destination folder keeps its attributes and times
            try
            {
                if (Options.PreserveDirectoryTimestamps)
                    Directory.SetLastWriteTimeUtc(directory.Target, directory.LastWriteUtc);
                if (plan.Mode == CopyMode.Move && directory.CreationUtc != default)
                    Directory.SetCreationTimeUtc(directory.Target, directory.CreationUtc); // as Windows' own move between drives
                if ((directory.Attributes & carried) != 0)
                    File.SetAttributes(directory.Target, File.GetAttributes(directory.Target) | (directory.Attributes & carried));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                plan.Notes.Add($"Could not set folder attributes on {directory.Target}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// The emptied source folders of a move. A folder that can't be removed, or that still has content the move never
    /// planned (a file added during the move, for example), is a failure: the move isn't complete, and as a note the
    /// card still said "done" (review 2026-10-28). Content this move or an earlier run of it really left (a file the
    /// user skipped, a failed one, a refused link) is already accounted for and doesn't count again. A planned file that
    /// was moved and then created anew by another program is not excused.
    /// </summary>
    private void RemoveEmptySourceDirectories(CopyPlan plan)
    {
        var plannedFolders = new HashSet<string>(plan.SourceDirectoriesToRemove, StringComparer.OrdinalIgnoreCase);
        using var parents = new ParentCache(this);
        foreach (var directory in plan.SourceDirectoriesToRemove)
        {
            try
            {
                var extended = Win32.Extended(directory);
                var attributes = File.GetAttributes(extended);
                if ((attributes & FileAttributes.Directory) == 0 ||
                    (attributes & FileAttributes.ReparsePoint) != 0 && DeleteEntry.IsLink(extended))
                    throw new IOException("The source folder was replaced after the move was planned.");
                bool hasIdentity = _plannedFolders.TryGetValue(directory, out var plannedIdentity);
                if (hasIdentity && FileIdentity.Of(directory) != plannedIdentity)
                    throw new IOException("The source folder was replaced after the move was planned.");
                if (Directory.EnumerateFileSystemEntries(extended).Select(entry => Path.Combine(directory, Path.GetFileName(entry))).ToList() is { Count: > 0 } left)
                {
                    // Explained: what this run or an earlier one really left (skipped, failed, refused), and planned
                    // subfolders, which were checked on their own just before (deepest first).
                    if (!left.All(entry => _left.ContainsKey(entry) || plan.LeftByEarlierRun.Contains(entry) || plannedFolders.Contains(entry)))
                        AddFailure(new ItemFailure(directory, "", $"The source folder {directory} was not removed because it still has content that wasn't part of the move.", 0,
                            Kind: FailureKind.SourceFolderLeft));
                    continue; // something was skipped, failed or added; leave it where it is
                }
                var parent = Path.GetDirectoryName(directory);
                var entry = new DeleteEntry(directory, 0, FileAttributes.Directory);
                int error;
                if (parent is not null && _plannedFolders.ContainsKey(parent))
                {
                    var handle = parents.Open(parent) ?? throw new IOException("The source folder's parent changed after the move was planned.");
                    error = DeleteInFolder(handle, entry, hasIdentity ? plannedIdentity : null);
                }
                else
                {
                    if (parent is not null && parents.BecameLink(parent, cached: false) is not null)
                        throw new IOException("The source folder's parent became a link after the move was planned.");
                    error = DeleteOnce(entry, hasIdentity ? plannedIdentity : null);
                }
                if (error != 0 && error is not (Win32.ErrorFileNotFound or Win32.ErrorPathNotFound))
                    throw new IOException(new Win32Exception(error).Message, error);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Already removed on an earlier run or by a rename.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AddFailure(new ItemFailure(directory, "", $"Could not remove source folder {directory}: {ex.Message}", ex.HResult & 0xFFFF,
                    Kind: FailureKind.SourceFolderLeft, Detail: ItemFailure.SystemText(ex)));
            }
        }
    }

    private static void ClearBlockingAttributes(string path) => ClearBlockingAttributesFor(path);

    private static string ExistingAncestor(string path)
    {
        var current = path;
        while (!Directory.Exists(current) && Path.GetDirectoryName(current) is { } parent)
            current = parent;
        return current;
    }
}
