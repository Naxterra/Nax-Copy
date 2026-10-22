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
        return new HistoryEntry(
            DateTimeOffset.Now, job.Request.Mode, result.State, job.IsRetry, job.Request.Destination,
            [.. job.Request.Sources.Take(SourcesKept)], job.Request.Sources.Count,
            result.FilesCopied, result.FilesSkipped, result.Failures.Count, result.FilesVerified, result.BytesCopied,
            result.Elapsed.TotalSeconds,
            [.. result.Failures.Take(FailuresKept).Select(f => new HistoryFailure(f.Source.Length > 0 ? f.Source : f.Target, describe(f)))]);
    }

    public static void Append(HistoryEntry entry)
    {
        var line = JsonSerializer.Serialize(entry, Json) + "\n";
        lock (Gate)
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                    using (var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                        stream.Write(Encoding.UTF8.GetBytes(line));
                    if (new FileInfo(FilePath).Length > TrimAboveBytes)
                        Trim();
                    return;
                }
                catch (IOException) when (attempt < 4)
                {
                    Thread.Sleep(50); // the other instance is writing
                }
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

    private static void Trim()
    {
        var lines = File.ReadAllLines(FilePath);
        var temporary = FilePath + ".tmp";
        File.WriteAllLines(temporary, lines.Skip(Math.Max(0, lines.Length - MaxEntries)));
        File.Move(temporary, FilePath, overwrite: true);
    }
}