using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace NaxCopy.Core;

public sealed class AppSettings
{
    public ConflictPolicy DefaultConflict { get; set; } = ConflictPolicy.Ask;
    public bool Verify { get; set; }
    public bool QueuePerDisk { get; set; } = true;

    /// <summary>Close the window (and exit) when all jobs finished without errors.</summary>
    public bool CloseWhenDone { get; set; } = true;

    public CopyOptions CreateOptions() => new() { Conflict = DefaultConflict, Verify = Verify };
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NaxCopy");

    private static string SettingsPath => Path.Combine(DataDirectory, "settings.json");

    /// <summary>UI language, kept apart from settings.json because it must be read before any XAML loads.</summary>
    public static string LanguagePath => Path.Combine(DataDirectory, "language.txt");

    public static AppSettings Load()
    {
        try
        {
            return File.Exists(SettingsPath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), JsonOptions) ?? new AppSettings()
                : new AppSettings();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(DataDirectory);
        var temporary = SettingsPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temporary, SettingsPath, overwrite: true);
    }

    private const string RegistryKey = @"Software\NaxCopy";

    /// <summary>Per-user switch read by the Explorer handler on every paste and drop (HKCU\Software\NaxCopy\ExplorerIntegration).</summary>
    public static bool ExplorerIntegration
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKey);
            return key?.GetValue("ExplorerIntegration") is not int value || value != 0;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKey);
            key.SetValue("ExplorerIntegration", value ? 1 : 0, RegistryValueKind.DWord);
        }
    }

    /// <summary>
    /// Per-user switch read by the copy hook on every delete (HKCU\Software\NaxCopy\DeleteIntegration): take over
    /// permanent deletes of folders. Only acts while <see cref="ExplorerIntegration"/> is on too.
    /// </summary>
    public static bool DeleteIntegration
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKey);
            return key?.GetValue("DeleteIntegration") is not int value || value != 0;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKey);
            key.SetValue("DeleteIntegration", value ? 1 : 0, RegistryValueKind.DWord);
        }
    }

    /// <summary>Whether the Explorer handler is registered at all (by the installer in HKLM, or for development in HKCU).</summary>
    public static bool ExplorerHandlerInstalled
    {
        get
        {
            using var key = Registry.ClassesRoot.OpenSubKey(@"Directory\shellex\DragDropHandlers\NaxCopy");
            return key is not null;
        }
    }
}
