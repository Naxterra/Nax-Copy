using System.Security.Cryptography;
using System.Text.Json;

namespace NaxCopy.Core;

/// <summary>
/// Hands one job to an elevated Nax-Copy (started through UAC). The job travels as a file, and its SHA-256 on the
/// command line: the elevated process runs only the exact job the user approved, even though any process of the
/// user could write to the file in between. The elevated instance accepts nothing else — no pipe — so it can't be
/// used to copy anywhere without a UAC prompt.
/// </summary>
public static class ElevatedJob
{
    public const string Switch = "--elevated";

    private sealed record Payload(CopyMode Mode, string Destination, List<string> Sources, List<string>? RemoveIfEmpty = null);

    /// <summary>Writes the job file and returns the arguments for the elevated process.</summary>
    public static IReadOnlyList<string> Prepare(CopyRequest request, string jobDirectory)
    {
        Directory.CreateDirectory(jobDirectory);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Payload(request.Mode, request.Destination, [.. request.Sources], [.. request.RemoveIfEmpty]));
        var file = Path.Combine(jobDirectory, $"{Guid.NewGuid():N}.json");
        File.WriteAllBytes(file, bytes);
        return [Switch, "--job", file, "--sha256", Convert.ToHexString(SHA256.HashData(bytes))];
    }

    /// <summary>
    /// Reads the job named in <paramref name="arguments"/> and deletes the file. Null when the switch is missing, the
    /// file is gone, or its content doesn't match the hash it was started with.
    /// </summary>
    public static CopyRequest? Load(IReadOnlyList<string> arguments)
    {
        var list = arguments.ToList();
        var jobIndex = list.IndexOf("--job");
        var hashIndex = list.IndexOf("--sha256");
        if (!list.Contains(Switch) || jobIndex < 0 || hashIndex < 0 || jobIndex + 1 >= list.Count || hashIndex + 1 >= list.Count)
            return null;

        var file = list[jobIndex + 1];
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Leftover job files are harmless; the hash protects against reuse with other content.
            }
        }

        // Hash the bytes that are deserialized, not the file again, so nothing can change in between.
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), list[hashIndex + 1], StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            var payload = JsonSerializer.Deserialize<Payload>(bytes);
            var destinationValid = payload?.Mode == CopyMode.Delete
                ? payload.Destination.Length == 0 || Path.IsPathFullyQualified(payload.Destination)
                : payload is not null && Path.IsPathFullyQualified(payload.Destination);
            var removeIfEmpty = payload?.RemoveIfEmpty ?? [];
            return payload is null || payload.Sources.Count == 0 || !destinationValid || !payload.Sources.All(Path.IsPathFullyQualified)
                    || !removeIfEmpty.All(Path.IsPathFullyQualified) || (removeIfEmpty.Count > 0 && payload.Mode != CopyMode.Delete)
                ? null
                : new CopyRequest(payload.Sources, payload.Destination, payload.Mode) { RemoveIfEmpty = removeIfEmpty };
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
