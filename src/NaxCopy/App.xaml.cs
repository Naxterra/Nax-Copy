using System.Globalization;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using NaxCopy.Core;

namespace NaxCopy;

/// <summary>
/// Start modes:
///   NaxCopy.exe --background                 started by the Explorer handler; the hand-off follows over the pipe
///   NaxCopy.exe copy|move <source>... <dest>  queue a job (handed to a running instance if there is one)
///   NaxCopy.exe                               open the window
/// The first instance owns the session's hand-off pipe; later instances forward to it and exit.
/// </summary>
public partial class App : Application
{
    public static MainWindow? Window { get; private set; }
    public static JobQueue Queue { get; } = new();
    public static AppSettings Settings { get; set; } = SettingsStore.Load();
    public static string CurrentLanguage { get; private set; } = "en-US";
    public static DispatcherQueue Dispatcher { get; private set; } = null!;

    /// <summary>Only one ContentDialog may be open per window; every dialog waits here.</summary>
    public static SemaphoreSlim DialogGate { get; } = new(1, 1);

    private HandoffServer? _server;

    public App()
    {
        CurrentLanguage = LoadLanguage();
        Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = CurrentLanguage;
        var culture = CultureInfo.GetCultureInfo(CurrentLanguage);
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;

        InitializeComponent();
        UnhandledException += (_, args) => WriteCrashLog(args.Exception);
        TaskScheduler.UnobservedTaskException += (_, args) => WriteCrashLog(args.Exception);
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            Dispatcher = DispatcherQueue.GetForCurrentThread();
            var arguments = Environment.GetCommandLineArgs().Skip(1).ToList();
            var background = arguments.Remove("--background");
            var request = ParseRequest(arguments);

            _server = HandoffServer.TryStart(OnHandoff);
            if (_server is null)
            {
                // Another Nax-Copy runs in this session: give it the job (or ask it to show itself) and leave.
                await HandoffProtocol.SendAsync(request ?? HandoffRequest.Activate, TimeSpan.FromSeconds(5));
                Exit();
                return;
            }

            Queue.QueuePerDisk = Settings.QueuePerDisk;
            Window = new MainWindow();
            if (request is not null)
                Enqueue(request);
            else if (!background)
                Window.ShowAndActivate();
            else
                ExitIfNothingArrives();
        }
        catch (Exception exception)
        {
            WriteCrashLog(exception);
            throw;
        }
    }

    /// <summary>Pipe thread. Answers quickly: the Explorer handler waits for the acknowledgement.</summary>
    private bool OnHandoff(HandoffRequest request)
    {
        if (request.Sources.Count > 0 && (string.IsNullOrWhiteSpace(request.Destination) || !Path.IsPathFullyQualified(request.Destination)))
            return false;
        Dispatcher.TryEnqueue(() =>
        {
            if (request.Sources.Count == 0)
                Window?.ShowAndActivate();
            else
                Enqueue(request);
        });
        return true;
    }

    internal static void Enqueue(HandoffRequest request)
    {
        Window?.ShowAndActivate();
        var copyRequest = new CopyRequest(request.Sources, request.Destination, request.Mode);
        var options = Settings.CreateOptions();
        // Probing the volumes touches the devices; keep it off the UI thread.
        _ = Task.Run(() => Queue.Enqueue(copyRequest, options, ConflictPrompt.AskAsync));
    }

    private static HandoffRequest? ParseRequest(List<string> arguments)
    {
        if (arguments.Count < 3 || arguments[0].ToLowerInvariant() is not ("copy" or "move"))
            return null;
        var mode = arguments[0].Equals("move", StringComparison.OrdinalIgnoreCase) ? CopyMode.Move : CopyMode.Copy;
        return new HandoffRequest(mode, Path.GetFullPath(arguments[^1]), arguments[1..^1].Select(Path.GetFullPath).ToList());
    }

    /// <summary>Started by Explorer but the hand-off never came (e.g. it timed out and Explorer copied itself): don't linger.</summary>
    private static async void ExitIfNothingArrives()
    {
        await Task.Delay(TimeSpan.FromSeconds(30));
        if (Queue.Jobs.Count == 0 && Window is { IsShown: false })
            Current.Exit();
    }

    public static void SaveLanguage(string language)
    {
        if (language is not ("en-US" or "de-DE"))
            return;
        Directory.CreateDirectory(SettingsStore.DataDirectory);
        File.WriteAllText(SettingsStore.LanguagePath, language);
    }

    private static string LoadLanguage()
    {
        var environmentOverride = Environment.GetEnvironmentVariable("NAXCOPY_LANGUAGE");
        if (environmentOverride is "en-US" or "de-DE")
            return environmentOverride;
        try
        {
            if (File.Exists(SettingsStore.LanguagePath) && File.ReadAllText(SettingsStore.LanguagePath).Trim() is "en-US" or "de-DE")
                return File.ReadAllText(SettingsStore.LanguagePath).Trim();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Fall back to the Windows UI language.
        }
        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("de", StringComparison.OrdinalIgnoreCase) ? "de-DE" : "en-US";
    }

    internal static void WriteCrashLog(Exception exception)
    {
        try
        {
            Directory.CreateDirectory(SettingsStore.DataDirectory);
            File.AppendAllText(Path.Combine(SettingsStore.DataDirectory, "crash.log"), $"[{DateTimeOffset.Now:O}] {exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (IOException)
        {
            // Nothing sensible left to do.
        }
    }
}
