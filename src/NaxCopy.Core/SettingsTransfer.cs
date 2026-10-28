using System.Text.Json;
using System.Text.Json.Serialization;

namespace NaxCopy.Core;

/// <summary>Everything the settings dialog shows: the app settings, the UI language and the two Explorer switches.</summary>
public sealed record SettingsSnapshot(AppSettings Settings, string Language, bool ExplorerIntegration, bool DeleteIntegration);

public enum SettingsImportError { NotSettings, NoVersion, NewerVersion, UnknownConflictPolicy, UnknownLanguage, TooLarge }

/// <summary>Why a settings file was refused; the app words it in its own language.</summary>
public sealed class SettingsImportException(SettingsImportError error, string? detail = null, Exception? inner = null)
    : IOException($"{error}{(detail is null ? "" : ": " + detail)}", inner)
{
    public SettingsImportError Error { get; } = error;
    public string? Detail { get; } = detail;
}

/// <summary>
/// Settings export and import as a small JSON file, for moving them to another PC or keeping a copy. The file names its
/// format and version, so that an unrelated JSON file or one from a newer Nax-Copy is refused instead of half applied.
/// A value the file leaves out keeps what the dialog shows; a value that is present but invalid refuses the whole file.
/// </summary>
public static class SettingsTransfer
{
    public const string Format = "Nax-Copy settings";
    public const int Version = 1;
    public const string FileExtension = ".json";
    public static readonly IReadOnlyList<string> Languages = ["de-DE", "en-US"];

    /// <summary>Larger files are refused unread: a real export is a few hundred bytes.</summary>
    public const long MaxFileBytes = 64 * 1024;

    private sealed class FileData
    {
        public string? Format { get; set; }
        public int? Version { get; set; }
        public ConflictPolicy? DefaultConflict { get; set; }
        public bool? Verify { get; set; }
        public bool? QueuePerDisk { get; set; }
        public bool? CloseWhenDone { get; set; }
        public string? Language { get; set; }
        public bool? ExplorerIntegration { get; set; }
        public bool? DeleteIntegration { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
    };

    public static string Serialize(SettingsSnapshot snapshot) => JsonSerializer.Serialize(new FileData
    {
        Format = Format,
        Version = Version,
        DefaultConflict = snapshot.Settings.DefaultConflict,
        Verify = snapshot.Settings.Verify,
        QueuePerDisk = snapshot.Settings.QueuePerDisk,
        CloseWhenDone = snapshot.Settings.CloseWhenDone,
        Language = snapshot.Language,
        ExplorerIntegration = snapshot.ExplorerIntegration,
        DeleteIntegration = snapshot.DeleteIntegration,
    }, JsonOptions);

    /// <summary>The imported settings on top of <paramref name="current"/>. Throws <see cref="SettingsImportException"/> with the reason.</summary>
    public static SettingsSnapshot Parse(string json, SettingsSnapshot current)
    {
        FileData? data;
        try
        {
            data = JsonSerializer.Deserialize<FileData>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new SettingsImportException(SettingsImportError.NotSettings, null, ex);
        }
        if (data is null || data.Format != Format)
            throw new SettingsImportException(SettingsImportError.NotSettings);
        if (data.Version is not { } version || version < 1)
            throw new SettingsImportException(SettingsImportError.NoVersion);
        if (version > Version)
            throw new SettingsImportException(SettingsImportError.NewerVersion, version.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (data.DefaultConflict is { } policy && !Enum.IsDefined(policy))
            throw new SettingsImportException(SettingsImportError.UnknownConflictPolicy);
        if (data.Language is { } language && !Languages.Contains(language))
            throw new SettingsImportException(SettingsImportError.UnknownLanguage, language);

        var settings = new AppSettings
        {
            DefaultConflict = data.DefaultConflict ?? current.Settings.DefaultConflict,
            Verify = data.Verify ?? current.Settings.Verify,
            QueuePerDisk = data.QueuePerDisk ?? current.Settings.QueuePerDisk,
            CloseWhenDone = data.CloseWhenDone ?? current.Settings.CloseWhenDone,
        };
        return new SettingsSnapshot(settings, data.Language ?? current.Language,
            data.ExplorerIntegration ?? current.ExplorerIntegration, data.DeleteIntegration ?? current.DeleteIntegration);
    }

    public static void Export(string path, SettingsSnapshot snapshot)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp"; // never a name a user's file could have
        try
        {
            File.WriteAllText(temporary, Serialize(snapshot));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(temporary); // only left when writing or renaming failed
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The original error matters more than a leftover temporary file.
            }
        }
    }

    public static SettingsSnapshot Import(string path, SettingsSnapshot current)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxFileBytes)
            throw new SettingsImportException(SettingsImportError.TooLarge);
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd(), current);
    }
}
