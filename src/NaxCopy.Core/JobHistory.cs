using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NaxCopy.Core;

public sealed record HistoryFailure(string Source, string Message);

/// <summary>One finished job, as the "History" list shows it.</summary>
public sealed record HistoryEntry(
    DateTimeOffset Finished,
    CopyMode Mode,
    JobState State,
    bool IsRetry,
    string Destination,
    IReadOnlyList<string> Sources,
    int SourceCount,
    long Files,
    long Skipped,
    long Failed,
    long Verified,
    long Bytes,
    double Seconds,
    IReadOnlyList<HistoryFailure> Failures);

/// <summary>
/// Finished jobs, newest last, one JSON object per line in %LOCALAPPDATA%\NaxCopy\history.jsonl. The normal and the
/// elevated instance append to the same file. Kept to the newest <see cref="MaxEntries"/>.
/// </summary>
public static class JobHistory
{
    public const int MaxEntries = 1000;
    private const int SourcesKept = 5;
    private const int FailuresKept = 20;
    private const long TrimAboveBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
    private static readonly Lock Gate = new();

    public static string FilePath { get; set; } = Path.Combine(SettingsStore.DataDirectory, "history.jsonl");

    /// <param name="describe">How a failure is worded in the list (the app passes its UI-language text); the English message otherwise.</param>
    public static HistoryEntry FromJob(QueuedJob job, Func<ItemFailure, string>? describe = null)
    {
        describe ??= static f => f.Message;
        var result = job.Result ?? throw new InvalidOperationException("The job hasn't finished.");
        var sources = job.Request.Mode == CopyMode.Delete && job.Request.Sources.Count == 0 ? job.Request.RemoveIfEmpty : job.Request.Sources;
        return new HistoryEntry(
            DateTimeOffset.Now, job.Request.Mode, result.State, job.IsRetry, job.Request.Destination,
            [.. sources.Take(SourcesKept)], sources.Count,
            result.FilesCopied, result.FilesSkipped, result.Failures.Count, result.FilesVerified, result.BytesCopied,
            result.Elapsed.TotalSeconds,
            [.. result.Failures.Take(FailuresKept).Select(f => new HistoryFailure(f.Source.Length > 0 ? f.Source : f.Target, describe(f)))]);
    }

    /// <summary>
    /// Appends one line. The file is opened for writing by one process at a time (the normal and the elevated instance
    /// share it), the line is written and the file trimmed through that one handle, and the line is written exactly
    /// once: before, a failed trim retried the whole append (a doubled line), two writers could interleave, and a trim
    /// through a temporary file dropped what the other instance appended meanwhile (review 2026-10-28).
    /// </summary>
    public static void Append(HistoryEntry entry)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry, Json) + "\n");
        lock (Gate)
        {
            if (_stopped)
                return;
            var waiting = System.Diagnostics.Stopwatch.StartNew();
            for (;;)
            {
                FileStream stream;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                    // Read sharing for the history list; delete sharing so that Trim can rename its file over this one.
                    stream = new FileStream(FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
                }
                catch (IOException) when (waiting.Elapsed < TimeSpan.FromSeconds(15))
                {
                    // A busy writer or scanner can hold the file beyond the old two-second budget. Keep the
                    // entry pending for a bounded interval instead of silently dropping it under brief contention.
                    Thread.Sleep(50);
                    continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return; // the history is a convenience; a job never fails over it
                }
                using (stream)
                {
                    try
                    {
                        stream.Seek(0, SeekOrigin.End);
                        stream.Write(bytes);
                        stream.Flush();
                        if (stream.Length > TrimAboveBytes)
                            Trim(stream);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Disk full or the like: the line or the trim is lost, but never written twice.
                    }
                }
                return;
            }
        }
    }

    /// <summary>Newest first.</summary>
    public static IReadOnlyList<HistoryEntry> Load(int max = 500)
    {
        string[] lines;
        try
        {
            if (!File.Exists(FilePath))
                return [];
            using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        var entries = new List<HistoryEntry>();
        for (var i = lines.Length - 1; i >= 0 && entries.Count < max; i--)
        {
            try
            {
                if (JsonSerializer.Deserialize<HistoryEntry>(lines[i], Json) is { } entry)
                    entries.Add(entry);
            }
            catch (JsonException)
            {
                // A line cut off by a crash: skip it.
            }
        }
        return entries;
    }

    private static bool _stopped;

    /// <summary>
    /// Waits for an append in progress and lets no further one write: used before the app removes its data folder
    /// after an uninstall, so that no entry recreates the folder afterwards (review 2026-10-28).
    /// </summary>
    public static void Stop()
    {
        lock (Gate)
            _stopped = true;
    }

    /// <summary>
    /// FileRenameInfoEx with REPLACE_IF_EXISTS and POSIX_SEMANTICS: the open file is renamed over the target in one
    /// step, even while the target is open with delete sharing (Windows 10 1809+, NTFS).
    /// </summary>
    private static unsafe bool RenameReplacing(Microsoft.Win32.SafeHandles.SafeFileHandle handle, string target)
    {
        const int fileRenameInfoEx = 22;
        const uint replaceIfExists = 0x1, posixSemantics = 0x2;
        var nameBytes = (target.Length + 1) * sizeof(char);
        var size = 20 + nameBytes; // Flags (4), padding (4), RootDirectory (8), FileNameLength (4), FileName
        var buffer = new byte[size];
        fixed (byte* pointer = buffer)
        {
            *(uint*)pointer = replaceIfExists | posixSemantics;
            *(nint*)(pointer + 8) = 0;
            *(uint*)(pointer + 16) = (uint)(target.Length * sizeof(char));
            fixed (char* name = target)
                Buffer.MemoryCopy(name, pointer + 20, nameBytes, target.Length * sizeof(char));
            return Native.Win32.SetFileInformationByHandle(handle, fileRenameInfoEx, pointer, (uint)size);
        }
    }

    public static void Clear()
    {
        lock (Gate)
        {
            try
            {
                File.Delete(FilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not there, or in use by the other instance: nothing to clear now.
            }
        }
    }

    /// <summary>
    /// Keeps the newest <see cref="MaxEntries"/> lines. They are read through the handle that holds the file, so no
    /// other writer can add a line meanwhile, written to a temporary file and renamed over the history in one step,
    /// so a crash leaves either the old or the new file and never a mix (review 2026-10-28).
    /// </summary>
    private static void Trim(FileStream stream)
    {
        stream.Seek(0, SeekOrigin.Begin);
        var text = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true).ReadToEnd();
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var temporary = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var kept = Encoding.UTF8.GetBytes(string.Concat(lines.Skip(Math.Max(0, lines.Length - MaxEntries)).Select(static l => l + "\n")));
            // A POSIX rename: a plain rename can't replace a file that is still open, and this one is (it is the lock).
            using var handle = Native.Win32.CreateFile(Native.Win32.Extended(temporary), 0x40000000 /* GENERIC_WRITE */ | Native.Win32.Delete, 0, 0,
                2 /* CREATE_ALWAYS */, 0, 0);
            if (handle.IsInvalid)
                throw new IOException("Could not create the temporary history file.", Marshal.GetLastPInvokeError());
            RandomAccess.Write(handle, kept, 0);
            RandomAccess.FlushToDisk(handle); // on disk before the rename, so a power loss can't leave an empty history either
            if (!RenameReplacing(handle, Path.GetFullPath(FilePath)))
                throw new IOException("Could not replace the history file.", Marshal.GetLastPInvokeError());
        }
        finally
        {
            try
            {
                File.Delete(temporary); // only left when writing or renaming failed
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A leftover temporary file is harmless.
            }
        }
    }
}
