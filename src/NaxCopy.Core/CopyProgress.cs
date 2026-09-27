using System.Diagnostics;

namespace NaxCopy.Core;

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
    TimeSpan Elapsed)
{
    public double Fraction => TotalBytes > 0 ? Math.Min(1, (double)BytesDone / TotalBytes) : TotalFiles > 0 ? (double)FilesDone / TotalFiles : 0;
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
        Clock.Elapsed);
}
