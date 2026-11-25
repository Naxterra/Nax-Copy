using System.IO.Hashing;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NaxCopy.Core;

/// <summary>
/// Compares a source file with its copy by XXH128. The copy is read with FILE_FLAG_NO_BUFFERING so the
/// hash comes from the disk, not from the cache pages the copy just wrote.
/// </summary>
public static unsafe class FileVerifier
{
    private const FileOptions NoBuffering = (FileOptions)0x20000000;
    private const int BufferSize = 1024 * 1024;
    private const int Alignment = 4096; // multiple of every sector size in use (512 and 4K)

    /// <param name="parallel">Read both files at once. Only when they are on different disks (or SSDs): two reads on one hard disk make its heads seek back and forth.</param>
    /// <param name="progress">Called with the bytes of each chunk read and whether it was the copy's (true) or the source's; may be called from two threads.</param>
    public static bool Matches(string source, string target, CancellationToken cancellationToken = default, bool parallel = false, Action<long, bool>? progress = null)
    {
        Action<long>? sourceProgress = progress is null ? null : n => progress(n, false);
        Action<long>? targetProgress = progress is null ? null : n => progress(n, true);
        if (!parallel)
            return Hash(source, unbuffered: false, cancellationToken, sourceProgress) == Hash(target, unbuffered: true, cancellationToken, targetProgress);

        var sourceHash = Task.Factory.StartNew(() => Hash(source, unbuffered: false, cancellationToken, sourceProgress),
            cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        UInt128 targetHash;
        try
        {
            targetHash = Hash(target, unbuffered: true, cancellationToken, targetProgress);
        }
        catch
        {
            // Don't leave the source read running (and its exception unobserved) behind a failed target read.
            try { sourceHash.Wait(cancellationToken); } catch { }
            throw;
        }
        return sourceHash.GetAwaiter().GetResult() == targetHash;
    }

    private static readonly int[] ShareRetryDelaysMs = [100, 250, 500, 1000];

    public static UInt128 Hash(string path, bool unbuffered, CancellationToken cancellationToken = default, Action<long>? progress = null)
    {
        var extended = Native.Win32.Extended(Path.GetFullPath(path));
        var buffer = RentBuffer();
        try
        {
            var useUnbuffered = unbuffered;
            var shareAttempt = 0;
            while (true)
            {
                long attemptReported = 0;
                Action<long>? attemptProgress = progress is null ? null : n => { attemptReported += n; progress(n); };
                try
                {
                    using var handle = File.OpenHandle(extended, FileMode.Open, FileAccess.Read, FileShare.Read,
                        FileOptions.SequentialScan | (useUnbuffered ? NoBuffering : FileOptions.None));
                    return Hash(handle, new Span<byte>((void*)buffer, BufferSize), cancellationToken, attemptProgress);
                }
                catch (IOException ex) when (useUnbuffered && (ex.HResult & 0xFFFF) is Native.Win32.ErrorInvalidParameter
                    or Native.Win32.ErrorInvalidFunction or Native.Win32.ErrorNotSupported)
                {
                    if (attemptReported > 0)
                        progress?.Invoke(-attemptReported);
                    useUnbuffered = false;
                }
                catch (IOException ex) when ((ex.HResult & 0xFFFF) is Native.Win32.ErrorSharingViolation or Native.Win32.ErrorLockViolation
                    && shareAttempt < ShareRetryDelaysMs.Length)
                {
                    if (attemptReported > 0)
                        progress?.Invoke(-attemptReported);
                    if (cancellationToken.WaitHandle.WaitOne(ShareRetryDelaysMs[shareAttempt++]))
                        throw new OperationCanceledException(cancellationToken);
                }
            }
        }
        finally
        {
            ReturnBuffer(buffer);
        }
    }

    // Aligned 1 MB buffers, reused: allocating and freeing two per file cost noticeable time with thousands of small
    // files. At most MaxPooled stay allocated (about one per worker thread).
    private const int MaxPooled = 32;
    private static readonly System.Collections.Concurrent.ConcurrentBag<nint> Pool = [];

    private static nint RentBuffer() => Pool.TryTake(out var buffer) ? buffer : (nint)NativeMemory.AlignedAlloc(BufferSize, Alignment);

    private static void ReturnBuffer(nint buffer)
    {
        if (Pool.Count < MaxPooled)
            Pool.Add(buffer);
        else
            NativeMemory.AlignedFree((void*)buffer);
    }

    private static UInt128 Hash(SafeFileHandle handle, Span<byte> buffer, CancellationToken cancellationToken, Action<long>? progress)
    {
        var hasher = new XxHash128();
        long offset = 0;
        int read;
        while ((read = RandomAccess.Read(handle, buffer, offset)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hasher.Append(buffer[..read]);
            offset += read;
            progress?.Invoke(read);
            if (read < buffer.Length)
                break; // end of file; another unbuffered read at this unaligned offset would fail
        }
        return hasher.GetCurrentHashAsUInt128();
    }
}
