using System.Globalization;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using NaxCopy.Core;

namespace NaxCopy;

/// <summary>
/// Start modes:
///   Nax-Copy.exe --background                 started by the Explorer handler; the hand-off follows over the pipe
///   Nax-Copy.exe copy|move <source>... <dest>  queue a job (handed to a running instance if there is one)
///   Nax-Copy.exe delete <path>...              delete permanently (what Explorer's copy hook hands over)
///   Nax-Copy.exe                               open the window
///   Nax-Copy.exe --elevated --job … --sha256 … one job that needs administrator rights, started through UAC
/// The first instance owns the session's hand-off pipe; later instances forward to it and exit.
/// Nax-Copy runs unelevated. A job whose target (or a move's originals) needs administrator rights goes to a separate
/// elevated instance via UAC, one prompt per job; that instance runs only its job and listens to nothing.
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

            if (arguments.Contains(ElevatedJob.Switch))
            {
                // Elevated instance: exactly the approved job, no pipe (nothing else may drive an elevated copier).
                if (!IsElevated || ElevatedJob.Load(arguments) is not { } job)
                {
                    WriteCrashLog(new InvalidOperationException($"Elevated start refused (elevated={IsElevated}, job valid=false)."));
                    Exit();
                    return;
                }
                Queue.QueuePerDisk = Settings.QueuePerDisk;
                Window = new MainWindow();
                Window.ShowAndActivate();
                var elevatedRequest = new CopyRequest(job.Sources, job.Destination, job.Mode);
                var elevatedOptions = Settings.CreateOptions();
                _ = Task.Run(() => Queue.Enqueue(elevatedRequest, elevatedOptions, ConflictPrompt.AskAsync));
                return;
            }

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
        if (request.Mode == CopyMode.Delete)
        {
            if (request.Sources.Count == 0 || !request.Sources.All(IsDeletablePath)
                || (request.Destination.Length > 0 && !IsDeletablePath(request.Destination)))
                return false;
            Dispatcher.TryEnqueue(() => CollectDelete(request));
            return true;
        }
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

    /// <summary>A full path that is not a drive's root folder.</summary>
    private static bool IsDeletablePath(string path) =>
        Path.IsPathFullyQualified(path)
        && !string.Equals(Path.GetPathRoot(path)?.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static readonly Dictionary<(string Cleanup, string Parent), List<string>> PendingDeletes = [];
    private static Microsoft.UI.Dispatching.DispatcherQueueTimer? _deleteBatchTimer;

    /// <summary>
    /// UI thread. Explorer reports every folder of a delete on its own (one hand-off each, milliseconds apart); one job
    /// per folder would be one card per folder. What arrives within 400 ms becomes one job per parent folder.
    /// </summary>
    private static void CollectDelete(HandoffRequest request)
    {
        var key = (request.Destination, Path.GetDirectoryName(request.Sources[0].TrimEnd('\\')) ?? "");
        if (!PendingDeletes.TryGetValue(key, out var sources))
            PendingDeletes[key] = sources = [];
        sources.AddRange(request.Sources.Where(source => !sources.Contains(source, StringComparer.OrdinalIgnoreCase)));

        if (_deleteBatchTimer is null)
        {
            _deleteBatchTimer = Dispatcher.CreateTimer();
            _deleteBatchTimer.Interval = TimeSpan.FromMilliseconds(400);
            _deleteBatchTimer.IsRepeating = false;
            _deleteBatchTimer.Tick += (_, _) =>
            {
                var batches = PendingDeletes.ToList();
                PendingDeletes.Clear();
                foreach (var ((cleanup, _), paths) in batches)
                    Enqueue(new HandoffRequest(CopyMode.Delete, cleanup, paths));
            };
        }
        _deleteBatchTimer.Stop();
        _deleteBatchTimer.Start();
    }

    /// <summary>True in the elevated instance (or when UAC is off and the user is an administrator).</summary>
    public static bool IsElevated { get; } =
        new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);

    internal static void Enqueue(HandoffRequest request)
    {
        var copyRequest = new CopyRequest(request.Sources, request.Destination, request.Mode);
        var options = Settings.CreateOptions();
        var declined = LocalizationService.Get("ElevationDeclined"); // resources are read on the UI thread
        var failed = LocalizationService.Get("ElevationFailed");
        // Access checks and volume probing touch the devices; keep them off the UI thread.
        _ = Task.Run(() =>
        {
            if (!IsElevated && FolderAccess.NeedsElevation(copyRequest))
            {
                if (StartElevated(request, declined, failed) is { } failure)
                {
                    Dispatcher.TryEnqueue(() => Window?.ShowAndActivate());
                    Queue.AddElevationFailure(copyRequest, failure.Message, failure.Code);
                }
                return;
            }
            Dispatcher.TryEnqueue(() => Window?.ShowAndActivate());
            Queue.Enqueue(copyRequest, options, ConflictPrompt.AskAsync);
        });
    }

    /// <summary>Starts an elevated Nax-Copy for this one job (UAC prompt). Null when it started, else why not.</summary>
    private static (string Message, int Code)? StartElevated(HandoffRequest request, string declined, string failed)
    {
        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            foreach (var argument in ElevatedJob.Prepare(request, Path.Combine(SettingsStore.DataDirectory, "jobs")))
                startInfo.ArgumentList.Add(argument);
            System.Diagnostics.Process.Start(startInfo);
            return null;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED: UAC declined
        {
            return (declined, 1223);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            return (string.Format(System.Globalization.CultureInfo.CurrentCulture, failed, ex.Message), ex.HResult);
        }
    }

    private static HandoffRequest? ParseRequest(List<string> arguments)
    {
        if (arguments.Count >= 2 && arguments[0].Equals("delete", StringComparison.OrdinalIgnoreCase))
            return new HandoffRequest(CopyMode.Delete, "", arguments[1..].Select(Path.GetFullPath).ToList());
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
