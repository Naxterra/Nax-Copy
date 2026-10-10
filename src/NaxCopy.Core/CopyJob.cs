using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NaxCopy.Core.Native;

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

    public CopyJob(CopyRequest request, CopyOptions? options = null)
    {
        Request = request;
        Options = options ?? new CopyOptions();
    }

    public CopyJob(CopyPlan plan, CopyOptions? options = null)
    {
        Plan = plan;
        Options = options ?? new CopyOptions();
    }

    public CopyRequest? Request { get; }
    public CopyPlan? Plan { get; private set; }
    public CopyOptions Options { get; }
    public CopyProgress Progress { get; } = new();
    public JobState State => Progress.State;
    public CopyTuning Tuning => _tuning;

    /// <summary>Asked for each conflict while the policy is <see cref="ConflictPolicy.Ask"/>. Calls are serialized. Without a resolver, conflicts are skipped.</summary>
    public Func<ConflictInfo, CancellationToken, Task<ConflictResolution>>? ConflictResolver { get; set; }

    public bool IsPaused => !_running.IsSet;

    public void Pause()
    {
        _running.Reset();
        if (Progress.State == JobState.Running)
            Progress.State = JobState.Paused;
    }

    public void Resume()
    {
        if (Progress.State == JobState.Paused)
            Progress.State = JobState.Running;
        _running.Set();
    }

    public Task<CopyResult> RunAsync(CancellationToken cancellationToken = default) =>
        Task.Factory.StartNew(() => Run(cancellationToken), cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private CopyResult Run(CancellationToken cancellationToken)
    {
        _cancellation = cancellationToken;
        Progress.Clock.Start();
        _cancelFlag = (int*)NativeMemory.AllocZeroed(sizeof(int));
        var cancelFlag = _cancelFlag;
        using var registration = cancellationToken.Register(() =>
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

            Progress.TotalFiles = plan.Files.Count;
            Progress.TotalBytes = plan.TotalBytes;

            if (Options.CheckFreeSpace && plan.TotalBytes > 0 && VolumeProbe.GetFreeBytes(ExistingAncestor(plan.Destination)) is { } free && free < plan.TotalBytes)
            {
                AddFailure(new ItemFailure("", plan.Destination, new InsufficientSpaceException(plan.TotalBytes, free, plan.Destination).Message, 112));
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
            AddFailure(new ItemFailure("", Plan?.Destination ?? "", ex.Message, ex.HResult));
            Progress.State = JobState.Failed;
        }
        finally
        {
            Progress.Clock.Stop();
            Progress.CurrentFile = null;
            NativeMemory.Free(cancelFlag);
            _cancelFlag = null;
        }

        return Result();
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

        while (true)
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
                code = file.Rename ? MoveOnce(file.Source, target, overwrite) : CopyOnce(file, target, overwrite, state);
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
                break;

            if (code is Win32.ErrorFileExists or Win32.ErrorAlreadyExists && !overwrite)
            {
                switch (ResolveConflict(file, target))
                {
                    case ConflictAction.Skip:
                        Complete(file, ItemOutcome.Skipped, state);
                        return;
                    case ConflictAction.KeepBoth:
                        target = PathNames.Unique(target);
                        continue;
                    case ConflictAction.Overwrite when file.IsDirectory:
                        Fail(file, target, "A folder cannot replace an existing file.", code, state);
                        return;
                    case ConflictAction.Overwrite:
                        ClearBlockingAttributes(target);
                        overwrite = true;
                        continue;
                }
            }

            if (code == Win32.ErrorRequestAborted && _cancellation.IsCancellationRequested)
                return;

            if (code is Win32.ErrorSharingViolation or Win32.ErrorLockViolation && attempt++ < Options.Retries)
            {
                Thread.Sleep(Options.RetryDelay);
                continue;
            }

            Fail(file, target, new Win32Exception(code).Message, code, state);
            return;
        }

        if (!file.Rename && _verify)
        {
            try
            {
                if (!Verify(file, target, state))
                {
                    Fail(file, target, "Verification failed: the copy differs from the source.", 0, state, verification: true);
                    return;
                }
                Interlocked.Increment(ref Progress.FilesVerified);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Fail(file, target, "Verification failed: " + ex.Message, ex.HResult & 0xFFFF, state, verification: true);
                return;
            }
        }

        if (!file.Rename && Plan!.Mode == CopyMode.Move)
        {
            try
            {
                ClearBlockingAttributes(file.Source);
                File.Delete(file.Source);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Fail(file, target, "Copied, but the source could not be deleted: " + ex.Message, ex.HResult & 0xFFFF, state);
                return;
            }
        }

        Complete(file, ItemOutcome.Copied, state);
    }

    private int CopyOnce(PlannedFile file, string target, bool overwrite, LargeCopyState state)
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
    private bool Verify(PlannedFile file, string target, LargeCopyState state)
    {
        var expected = 2 * file.Size;
        long sourceRead = 0, targetRead = 0, read = 0;
        var gate = new Lock();
        Interlocked.Add(ref Progress.VerifyingReads, expected);
        Progress.Verifying.Enter();
        try
        {
            return FileVerifier.Matches(file.Source, target, _cancellation, _verifyInParallel, (bytes, isCopy) =>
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
                    var now = _verifyInParallel ? 2 * Math.Min(sourceRead, targetRead) : sourceRead + targetRead;
                    delta = now - read;
                    read = now;
                }
                if (delta != 0)
                {
                    Interlocked.Add(ref Progress.VerifyingDoneReads, delta);
                    Interlocked.Add(ref Progress.VerifiedReads, delta);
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
            Interlocked.Add(ref Progress.VerifiedReads, expected - done);
            state.VerifyCounted = true;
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
                    _ => ConflictPolicy.Skip,
                }));
            }
            return resolution.Action;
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
            Interlocked.Increment(ref Progress.FilesSkipped);
        }
        else
        {
            Interlocked.Increment(ref Progress.FilesCopied);
            Interlocked.Add(ref Progress.BytesCopied, size);
        }
        Interlocked.Increment(ref Progress.FilesDone);
    }

    private void Fail(PlannedFile file, string target, string message, int code, LargeCopyState? state, bool verification = false)
    {
        Interlocked.Add(ref Progress.BytesDone, (file.Rename ? 0 : file.Size) - (state?.Reported ?? 0));
        SettleVerify(file, state);
        Interlocked.Increment(ref Progress.FilesDone);
        _failures.Enqueue(new ItemFailure(file.Source, target, message, code, verification));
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
                AddFailure(new ItemFailure(directory.Source, directory.Target, ex.Message, ex.HResult & 0xFFFF));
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
            try
            {
                if (Options.PreserveDirectoryTimestamps)
                    Directory.SetLastWriteTimeUtc(directory.Target, directory.LastWriteUtc);
                if ((directory.Attributes & carried) != 0)
                    File.SetAttributes(directory.Target, File.GetAttributes(directory.Target) | (directory.Attributes & carried));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                plan.Notes.Add($"Could not set folder attributes on {directory.Target}: {ex.Message}");
            }
        }
    }

    private static void RemoveEmptySourceDirectories(CopyPlan plan)
    {
        foreach (var directory in plan.SourceDirectoriesToRemove)
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(directory).Any())
                    continue; // something was skipped or failed; leave it where it is
                File.SetAttributes(directory, FileAttributes.Directory);
                Directory.Delete(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                plan.Notes.Add($"Could not remove source folder {directory}: {ex.Message}");
            }
        }
    }

    private static void ClearBlockingAttributes(string path)
    {
        // CopyFile2 and DeleteFile refuse read-only (and CopyFile2 hidden) targets.
        var attributes = File.GetAttributes(path);
        const FileAttributes blocking = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;
        if ((attributes & blocking) != 0 && (attributes & FileAttributes.Directory) == 0)
            File.SetAttributes(path, attributes & ~blocking);
    }

    private static string ExistingAncestor(string path)
    {
        var current = path;
        while (!Directory.Exists(current) && Path.GetDirectoryName(current) is { } parent)
            current = parent;
        return current;
    }
}
