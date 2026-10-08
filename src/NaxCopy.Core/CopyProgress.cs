using System.Diagnostics;

namespace NaxCopy.Core;

/// <param name="VerifyTotalBytes">Bytes the job checks after copying (all copied files when it verifies, else 0).</param>
/// <param name="BytesVerified">Of <paramref name="VerifyTotalBytes"/>, the part checked (or no longer to check: skipped or failed files).</param>
/// <param name="VerifyingBytes">Size of the files being checked right now.</param>
/// <param name="VerifyingDone">Of <paramref name="VerifyingBytes"/>, the part checked so far.</param>
/// <param name="BytesCompared">Bytes actually read back and compared so far (the speed of the check; skipped files don't count).</param>
/// <param name="Copying">A worker is inside a copy right now (false while every busy worker is only checking).</param>
public readonly record struct ProgressSnapshot(
    JobState State,
    long TotalFiles,
    long TotalBytes,
    long FilesDone,
    long BytesDone,
    long FilesCopied,
    long FilesSkipped,
    long FilesFailed,
    long BytesCopied,
    string? CurrentFile,
    TimeSpan Elapsed,
    long VerifyTotalBytes = 0,
    long BytesVerified = 0,
    long VerifyingBytes = 0,
    long VerifyingDone = 0,
    long BytesCompared = 0,
    bool Copying = true)
{
    /// <summary>Copying and checking together: a move to a slow disk spends about as long reading the copy back as writing it.</summary>
    public double Fraction =>
        TotalBytes + VerifyTotalBytes > 0 ? Math.Min(1, (double)(BytesDone + BytesVerified) / (TotalBytes + VerifyTotalBytes))
        : TotalFiles > 0 ? (double)FilesDone / TotalFiles : 0;

    public bool IsVerifying => VerifyingBytes > 0;
}

/// <summary>Counters updated lock-free by the workers; readers take a <see cref="Snapshot"/> on their own schedule.</summary>
public sealed class CopyProgress
{
    internal long TotalFiles;
    internal long TotalBytes;
    internal long FilesDone;
    internal long BytesDone;
    internal long FilesCopied;
    internal long FilesSkipped;
    internal long FilesFailed;
    internal long FilesVerified;
    internal long BytesCopied;
    internal volatile string? CurrentFile;
    internal volatile JobState State;
    internal readonly Stopwatch Clock = new();

    // Verification reads every byte twice (source and copy); these count bytes read, so they run to twice the file sizes.
    internal long VerifyTotalReads;
    internal long VerifiedReads;
    internal long VerifyingReads;
    internal long VerifyingDoneReads;
    internal long ComparedReads;
    internal int Copying;

    public ProgressSnapshot Snapshot() => new(
        State,
        Interlocked.Read(ref TotalFiles),
        Interlocked.Read(ref TotalBytes),
        Interlocked.Read(ref FilesDone),
        Interlocked.Read(ref BytesDone),
        Interlocked.Read(ref FilesCopied),
        Interlocked.Read(ref FilesSkipped),
        Interlocked.Read(ref FilesFailed),
        Interlocked.Read(ref BytesCopied),
        CurrentFile,
        Clock.Elapsed,
        Interlocked.Read(ref VerifyTotalReads) / 2,
        Interlocked.Read(ref VerifiedReads) / 2,
        Interlocked.Read(ref VerifyingReads) / 2,
        Interlocked.Read(ref VerifyingDoneReads) / 2,
        Interlocked.Read(ref ComparedReads) / 2,
        Volatile.Read(ref Copying) > 0);
}
