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

    public static bool Matches(string source, string target, CancellationToken cancellationToken = default) =>
        Hash(source, unbuffered: false, cancellationToken) == Hash(target, unbuffered: true, cancellationToken);

    public static UInt128 Hash(string path, bool unbuffered, CancellationToken cancellationToken = default)
    {
        var buffer = (byte*)NativeMemory.AlignedAlloc(BufferSize, Alignment);
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                FileOptions.SequentialScan | (unbuffered ? NoBuffering : FileOptions.None));
            return Hash(handle, new Span<byte>(buffer, BufferSize), cancellationToken);
        }
        finally
        {
            NativeMemory.AlignedFree(buffer);
        }
    }

    private static UInt128 Hash(SafeFileHandle handle, Span<byte> buffer, CancellationToken cancellationToken)
    {
        var hasher = new XxHash128();
        long offset = 0;
        int read;
        while ((read = RandomAccess.Read(handle, buffer, offset)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hasher.Append(buffer[..read]);
            offset += read;
            if (read < buffer.Length)
                break; // end of file; another unbuffered read at this unaligned offset would fail
        }
        return hasher.GetCurrentHashAsUInt128();
    }
}
