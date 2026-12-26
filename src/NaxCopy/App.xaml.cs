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
            // Every instance, the elevated ones too: each writes this user's data folder (or its administrator's).
            if (InstalledHere())
                AppDomain.CurrentDomain.ProcessExit += static (_, _) => RemoveUserDataIfUninstalled();

            if (arguments.Contains(ScheduledSync.RemoveAllSwitch))
            {
                // Run by the uninstall for the uninstalling user: remove this user's scheduled sync tasks, nothing else.
                ScheduledSync.UnregisterAll();
                Exit();
                return;
            }
            if (arguments.IndexOf(ScheduledSync.RunSwitch) is var runIndex and >= 0)
            {
                await RunScheduleAsync(runIndex + 1 < arguments.Count ? arguments[runIndex + 1] : "");
                return;
            }

            if (arguments.Contains(ElevatedJob.Switch))
            {
                // Elevated instance: exactly the approved job, no pipe (nothing else may drive an elevated copier).
                if (!IsElevated || ElevatedJob.Load(arguments, JobDirectory) is not { } job)
                {
                    WriteCrashLog(new InvalidOperationException($"Elevated start refused (elevated={IsElevated}, job valid=false)."));
                    Exit();
                    return;
                }
                Queue.QueuePerDisk = Settings.QueuePerDisk;
                Window = new MainWindow();
                Window.ShowAndActivate();
                var elevatedOptions = Settings.CreateOptions();
                if (job.ReplaceableTargets.Count > 0)
                    elevatedOptions.ReplaceableTargets = job.ReplaceableTargets.ToHashSet(StringComparer.OrdinalIgnoreCase);
                _ = Task.Run(() => Queue.Enqueue(job, elevatedOptions, ConflictPrompt.AskAsync));
                return;
            }

            var background = arguments.Remove("--background");
            var request = ParseRequest(arguments);
            if (ReferenceEquals(request, RefusedCommandLine))
            {
                MessageBox(0, LocalizationService.Get("CommandLineRefused"), "Nax-Copy", 0x30 | MessageBoxSetForeground);
                Exit();
                return;
            }

            // Started with "Run as administrator" (or with UAC off): no hand-off pipe. Its access list names the user,
            // not the integrity level, so any program of the user could otherwise make this elevated instance copy or
            // delete without a UAC prompt (review 2026-10-28). It runs only what it was started with, in its own window,
            // and Explorer starts an ordinary Nax-Copy for its hand-offs.
            _server = IsElevated ? null : HandoffServer.TryStart(OnHandoff);
            if (_server is null && !IsElevated)
            {
                // Another Nax-Copy runs in this session: give it the job (or ask it to show itself) and leave. If it
                // doesn't take it, say so: the request would otherwise vanish without a trace.
                if (!await HandoffProtocol.SendAsync(request ?? HandoffRequest.Activate, TimeSpan.FromSeconds(5)) && request is not null)
                    MessageBox(0, LocalizationService.Get("HandoffFailed"), "Nax-Copy", 0x30 | MessageBoxSetForeground);
                Exit();
                return;
            }
            _instance = this;

            Queue.QueuePerDisk = Settings.QueuePerDisk;
            Window = new MainWindow();
            if (request is not null)
            {
                // The same checks and the same question as a hand-off from Explorer or another program.
                if (!OnHandoff(request))
                {
                    MessageBox(0, LocalizationService.Get("CommandLineRefused"), "Nax-Copy", 0x30 | MessageBoxSetForeground);
                    Window.ShowAndActivate();
                }
            }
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

    /// <summary>
    /// Hand-offs accepted (acknowledged to Explorer, which then leaves the items alone) but not in the queue yet:
    /// waiting in the delete batch, for the "delete with Nax-Copy" question, or for the access check. While any is
    /// in flight the window must not close by itself and the process must not exit, or the work would be lost.
    /// </summary>
    private static int _handoffsInFlight;

    public static bool HasPendingHandoffs => Volatile.Read(ref _handoffsInFlight) > 0;

    // Accepting a hand-off and deciding to exit happen under one lock. Once Nax-Copy has decided to close, it refuses
    // every further hand-off (Explorer then does the work itself), so nothing can be acknowledged and then lost with
    // the process (review 2026-10-27).
    private static readonly Lock ExitGate = new();
    private static readonly CancellationTokenSource ExitCancellation = new();
    private static bool _exiting;
    private static int _closeQuestionsOpen;
    private static App? _instance;

    /// <summary>
    /// While a "close anyway?" question is open or waiting to be shown, hand-offs are refused as if Nax-Copy were
    /// closing already: one accepted during the question would be acknowledged to Explorer and then cancelled or lost
    /// when the user confirms. A count, because a second close (a click plus the installer's WM_CLOSE) queues a second
    /// question, and answering the first must not reopen hand-offs while the second is still to come.
    /// </summary>
    public static void SetCloseQuestionOpen(bool open)
    {
        lock (ExitGate)
            _closeQuestionsOpen = Math.Max(0, _closeQuestionsOpen + (open ? 1 : -1));
    }

    /// <summary>
    /// Called before the window closes or the process exits. False when a job or an accepted hand-off is still open
    /// (unless <paramref name="force"/>, after the user confirmed closing anyway). From true on, hand-offs are refused
    /// and the pipe is closed.
    /// </summary>
    public static bool TryBeginExit(bool force)
    {
        lock (ExitGate)
        {
            if (!force && (_handoffsInFlight > 0 || Queue.HasActiveJobs))
                return false;
            _exiting = true;
        }
        ExitCancellation.Cancel();
        if (_instance?._server is { } server)
        {
            _instance._server = null;
            _ = server.DisposeAsync().AsTask();
        }
        return true;
    }

    private static string JobDirectory => Path.Combine(SettingsStore.DataDirectory, "jobs");

    private const uint MessageBoxSetForeground = 0x00010000;
    private static int _emptyRecycleBinInProgress;
    private static int _emptyBinNoticesOpen;

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int MessageBox(nint owner, string text, string caption, uint type);

    private static void HandoffsDone(int count)
    {
        if (count > 0 && Interlocked.Add(ref _handoffsInFlight, -count) == 0)
            Dispatcher.TryEnqueue(() => Window?.RecheckAutoClose());
    }

    /// <summary>Pipe thread. Answers quickly: the Explorer handler waits for the acknowledgement.</summary>
    private bool OnHandoff(HandoffRequest request)
    {
        if (request.Mode == CopyMode.Delete)
        {
            if (request.EmptyRecycleBin && request.Destination.Length == 0 && request.Sources.Count == 0)
                return Accept(request, () => _ = ConfirmEmptyRecycleBinAsync());
            if (request.Sources.Count == 0 || !request.Sources.All(IsDeletablePath)
                || (request.Destination.Length > 0 && !IsDeletablePath(request.Destination)))
                return false;
            // Mode 2 comes from the copy hook, which only ever reports folders on local drives; anything else is not
            // Explorer talking and is refused (review 2026-10-27). Mode 3 asks the user first, so files are fine there.
            if (!request.Confirm && !request.Sources.All(IsLocalFolder))
                return false;
            return Accept(request, request.Confirm ? () => _ = ConfirmDeleteAsync(request) : () => CollectDelete(request));
        }
        if (request.Sources.Count == 0)
        {
            Dispatcher.TryEnqueue(() => Window?.ShowAndActivate());
            return true;
        }
        // Sources too: a relative one would be resolved against this process's current folder (review 2026-10-28).
        if (string.IsNullOrWhiteSpace(request.Destination) || !Path.IsPathFullyQualified(request.Destination)
            || !request.Sources.All(Path.IsPathFullyQualified))
            return false;
        return Accept(request, () => Enqueue(request, handoffs: 1));
    }

    /// <summary>
    /// Counts the hand-off as in flight and passes it to the UI thread, where it runs once the client has the answer
    /// (<see cref="HandoffRequest.Delivered"/>); a client that gave up first lets Explorer do the work, so it is
    /// dropped here. Refused while Nax-Copy is closing, or when the UI thread is gone; Explorer then does the work itself.
    /// </summary>
    private static bool Accept(HandoffRequest request, Action work)
    {
        lock (ExitGate)
        {
            if (_exiting || _closeQuestionsOpen > 0)
                return false;
            Interlocked.Increment(ref _handoffsInFlight);
            if (Dispatcher.TryEnqueue(async () =>
                {
                    if (!await request.Delivered)
                    {
                        HandoffsDone(1);
                        return;
                    }
                    work();
                }))
                return true;
            Interlocked.Decrement(ref _handoffsInFlight);
            return false;
        }
    }

    private static bool IsLocalFolder(string path)
    {
        try
        {
            return Directory.Exists(path) && new DriveInfo(path).DriveType is DriveType.Fixed or DriveType.Removable;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            return false;
        }
    }

    /// <summary>"Delete with Nax-Copy" from the context menu: nobody has asked yet, so Nax-Copy does, like Explorer's Shift+Del.</summary>
    private static async Task ConfirmDeleteAsync(HandoffRequest request)
    {
        var confirmed = false;
        try
        {
            var preview = await Task.Run(() => CopyJob.BuildDeletePreview(request.Sources));
            Window?.ShowAndActivate();
            await DialogGate.WaitAsync();
            try
            {
                confirmed = Window is not null && await DeletePrompt.AskAsync(Window, request.Sources, precomputedPreview: preview);
            }
            finally
            {
                DialogGate.Release();
            }
        }
        catch (Exception ex)
        {
            WriteCrashLog(ex);
        }
        if (confirmed)
            Enqueue(new CopyRequest(request.Sources, request.Destination, request.Mode), isRetry: false, handoffs: 1, confirmedInApp: true);
        else
            HandoffsDone(1);
    }

    /// <summary>"Empty Recycle Bin with Nax-Copy" from the Recycle Bin menu: collects all local $RECYCLE.BIN items and asks once.</summary>
    private static async Task ConfirmEmptyRecycleBinAsync()
    {
        // Deduplicate rapid repeat clicks so a second request does not stack a second confirmation or an "already empty" prompt.
        if (Interlocked.CompareExchange(ref _emptyRecycleBinInProgress, 1, 0) != 0)
        {
            if (Window is { IsShown: true })
                Window.ShowAndActivate();
            HandoffsDone(1);
            return;
        }

        var ownsGuard = true;
        try
        {
            List<string> paths;
            try
            {
                paths = await Task.Run(() => CopyJob.CollectRecycleBinItems());
            }
            catch (Exception ex)
            {
                WriteCrashLog(ex);
                HandoffsDone(1);
                return;
            }

            if (paths.Count == 0)
            {
                // Release both the hand-off and the in-progress guard before showing the informational notice so it
                // never counts as a running job on close and never blocks a subsequent empty-bin request.
                ownsGuard = false;
                Volatile.Write(ref _emptyRecycleBinInProgress, 0);
                HandoffsDone(1);
                try
                {
                    var emptyMessage = LocalizationService.Get("RecycleBinAlreadyEmpty");
                    CopyJob.RefreshRecycleBinIcon();
                    if (Window is { IsShown: true } window)
                    {
                        window.ShowAndActivate();
                        await DialogGate.WaitAsync();
                        try
                        {
                            var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog
                            {
                                Title = "Nax-Copy",
                                Content = emptyMessage,
                                CloseButtonText = LocalizationService.Get("Close"),
                                DefaultButton = Microsoft.UI.Xaml.Controls.ContentDialogButton.Close,
                            };
                            await window.ShowDialogAsync(dialog);
                        }
                        finally
                        {
                            DialogGate.Release();
                        }
                    }
                    else
                    {
                        Interlocked.Increment(ref _emptyBinNoticesOpen);
                        try
                        {
                            await Task.Run(() => MessageBox(0, emptyMessage, "Nax-Copy", 0x40 | MessageBoxSetForeground));
                        }
                        finally
                        {
                            Interlocked.Decrement(ref _emptyBinNoticesOpen);
                        }
                        if (Queue.Jobs.Count == 0 && !HasPendingHandoffs && Volatile.Read(ref _emptyBinNoticesOpen) == 0
                            && Window is { IsShown: false } && TryBeginExit(force: false))
                            Current.Exit();
                    }
                }
                catch (Exception ex)
                {
                    WriteCrashLog(ex);
                }
                return;
            }

            var confirmed = false;
            try
            {
                var preview = await Task.Run(() => CopyJob.BuildDeletePreview(paths));
                Window?.ShowAndActivate();
                await DialogGate.WaitAsync();
                try
                {
                    confirmed = Window is not null && await DeletePrompt.AskAsync(Window, paths, emptyRecycleBin: true, precomputedPreview: preview);
                }
                finally
                {
                    DialogGate.Release();
                }
            }
            catch (Exception ex)
            {
                WriteCrashLog(ex);
            }
            if (confirmed)
                Enqueue(new CopyRequest(paths, "", CopyMode.Delete), isRetry: false, handoffs: 1, confirmedInApp: true);
            else
                HandoffsDone(1);
        }
        finally
        {
            if (ownsGuard)
                Volatile.Write(ref _emptyRecycleBinInProgress, 0);
        }
    }

    /// <summary>A full path that is not a drive's root folder.</summary>
    private static bool IsDeletablePath(string path) =>
        Path.IsPathFullyQualified(path)
        && !string.Equals(Path.GetPathRoot(path)?.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static readonly Dictionary<(string Cleanup, string Parent), (List<string> Sources, int Handoffs)> PendingDeletes = [];
    private static DispatcherQueueTimer? _deleteBatchTimer;
    private static readonly System.Diagnostics.Stopwatch _deleteBatchAge = new();

    /// <summary>
    /// UI thread. Explorer reports every folder of a delete on its own (one hand-off each, milliseconds apart); one job
    /// per folder would be one card per folder. What arrives within 400 ms of the previous one becomes one job per
    /// parent folder; a batch waits at most 2 s, even while folders keep arriving.
    /// </summary>
    private static void CollectDelete(HandoffRequest request)
    {
        var key = (request.Destination, Path.GetDirectoryName(request.Sources[0].TrimEnd('\\')) ?? "");
        if (PendingDeletes.Count == 0)
            _deleteBatchAge.Restart();
        var (sources, handoffs) = PendingDeletes.TryGetValue(key, out var pending) ? pending : ([], 0);
        sources.AddRange(request.Sources.Where(source => !sources.Contains(source, StringComparer.OrdinalIgnoreCase)));
        PendingDeletes[key] = (sources, handoffs + 1);

        if (_deleteBatchTimer is null)
        {
            _deleteBatchTimer = Dispatcher.CreateTimer();
            _deleteBatchTimer.Interval = TimeSpan.FromMilliseconds(400);
            _deleteBatchTimer.IsRepeating = false;
            _deleteBatchTimer.Tick += (_, _) =>
            {
                var batches = PendingDeletes.ToList();
                PendingDeletes.Clear();
                foreach (var ((cleanup, _), (paths, count)) in batches)
                    Enqueue(new HandoffRequest(CopyMode.Delete, cleanup, paths), handoffs: count);
            };
        }
        if (_deleteBatchAge.Elapsed < TimeSpan.FromSeconds(2) || !_deleteBatchTimer.IsRunning)
        {
            _deleteBatchTimer.Stop();
            _deleteBatchTimer.Start();
        }
    }

    /// <summary>True in the elevated instance (or when UAC is off and the user is an administrator).</summary>
    public static bool IsElevated { get; } =
        new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);

    internal static void Enqueue(HandoffRequest request, int handoffs = 0) =>
        Enqueue(new CopyRequest(request.Sources, request.Destination, request.Mode), isRetry: false, handoffs);

    /// <param name="handoffs">Accepted hand-offs this job carries; they stop counting as in flight once it is queued.</param>
    /// <param name="confirmedInApp">
    /// The user confirmed this delete inside Nax-Copy ("Delete with Nax-Copy", or "Retry failed"). A delete that
    /// nobody confirmed here and that needs administrator rights is listed in a Nax-Copy question before the UAC
    /// prompt, which itself only says "Nax-Copy" (review 2026-10-27).
    /// </param>
    internal static void Enqueue(CopyRequest copyRequest, bool isRetry, int handoffs = 0, bool confirmedInApp = false, bool forceElevation = false)
    {
        var options = Settings.CreateOptions();
        var declined = LocalizationService.Get("ElevationDeclined"); // resources are read on the UI thread
        var failed = LocalizationService.Get("ElevationFailed");
        // Access checks and volume probing touch the devices; keep them off the UI thread.
        _ = Task.Run(() =>
        {
            try
            {
                if (!IsElevated && (forceElevation || FolderAccess.NeedsElevation(copyRequest, ExitCancellation.Token)))
                {
                    if (copyRequest.Mode == CopyMode.Delete && !confirmedInApp && !AskBeforeElevatedDelete(copyRequest))
                        return;
                    if (StartElevated(copyRequest, declined, failed) is { } failure)
                    {
                        Dispatcher.TryEnqueue(() => Window?.ShowAndActivate());
                        Queue.AddElevationFailure(copyRequest, failure.Message, failure.Code);
                    }
                    return;
                }
                Dispatcher.TryEnqueue(() => Window?.ShowAndActivate());
                Queue.Enqueue(copyRequest, options, ConflictPrompt.AskAsync, isRetry);
            }
            catch (OperationCanceledException) when (ExitCancellation.IsCancellationRequested)
            {
                // Exiting while checking permissions; nothing queued.
            }
            catch (Exception ex)
            {
                WriteCrashLog(ex);
            }
            finally
            {
                HandoffsDone(handoffs); // queued (or shown as failed) now: the queue keeps the window open from here
            }
        });
    }

    /// <summary>Worker thread: shows the delete question on the UI thread and waits for the answer.</summary>
    private static bool AskBeforeElevatedDelete(CopyRequest request)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Dispatcher.TryEnqueue(async () =>
            {
                try
                {
                    Window?.ShowAndActivate();
                    await DialogGate.WaitAsync();
                    try
                    {
                        answer.TrySetResult(Window is not null && await DeletePrompt.AskAsync(Window, request.Sources, needsAdministrator: true));
                    }
                    finally
                    {
                        DialogGate.Release();
                    }
                }
                catch (Exception ex)
                {
                    WriteCrashLog(ex);
                    answer.TrySetResult(false);
                }
            }))
            return false;
        return answer.Task.GetAwaiter().GetResult();
    }

    /// <summary>Starts an elevated Nax-Copy for this one job (UAC prompt). Null when it started, else why not.</summary>
    private static (string Message, int Code)? StartElevated(CopyRequest request, string declined, string failed)
    {
        string? jobFile = null;
        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            var arguments = ElevatedJob.Prepare(request, JobDirectory);
            jobFile = arguments[arguments.ToList().IndexOf("--job") + 1];
            foreach (var argument in arguments)
                startInfo.ArgumentList.Add(argument);
            System.Diagnostics.Process.Start(startInfo);
            return null;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED: UAC declined
        {
            DeleteJobFile(jobFile);
            return (declined, 1223);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            DeleteJobFile(jobFile);
            return (string.Format(System.Globalization.CultureInfo.CurrentCulture, failed, ex.Message), ex.HResult);
        }
    }

    /// <summary>The job file of an elevated start that didn't happen: it holds paths and would otherwise stay.</summary>
    private static void DeleteJobFile(string? file)
    {
        try
        {
            if (file is not null)
                File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Harmless: a job file only ever runs with its own hash.
        }
    }

    /// <summary>
    /// "copy|move &lt;sources…&gt; &lt;destination&gt;" or "delete &lt;paths…&gt;". Only full paths count: a relative path
    /// or "D:" would mean a current folder nobody sees ("Nax-Copy.exe delete D:" deleted the content of the current
    /// folder on D:, review 2026-10-28). A delete from the command line asks first, like "Delete with Nax-Copy".
    /// Null when there is no command; <see cref="RefusedCommandLine"/> when there is one with paths that aren't full.
    /// </summary>
    private static HandoffRequest? ParseRequest(List<string> arguments)
    {
        if (arguments.Count == 1 && arguments[0].Equals("empty-recycle-bin", StringComparison.OrdinalIgnoreCase))
            return new HandoffRequest(CopyMode.Delete, "", []) { Confirm = true, EmptyRecycleBin = true };
        var isDelete = arguments.Count >= 2 && arguments[0].Equals("delete", StringComparison.OrdinalIgnoreCase);
        var isCopy = arguments.Count >= 3 && arguments[0].ToLowerInvariant() is "copy" or "move";
        if (!isDelete && !isCopy)
            return null;
        if (!arguments.Skip(1).All(Path.IsPathFullyQualified))
            return RefusedCommandLine;
        if (isDelete)
            return new HandoffRequest(CopyMode.Delete, "", arguments[1..].Select(Path.GetFullPath).ToList()) { Confirm = true };
        var mode = arguments[0].Equals("move", StringComparison.OrdinalIgnoreCase) ? CopyMode.Move : CopyMode.Copy;
        return new HandoffRequest(mode, Path.GetFullPath(arguments[^1]), arguments[1..^1].Select(Path.GetFullPath).ToList());
    }

    private static readonly HandoffRequest RefusedCommandLine = new(CopyMode.Copy, "", (string[])["<refused>"]);

    /// <summary>Started by Explorer but the hand-off never came (e.g. it timed out and Explorer copied itself): don't linger.</summary>
    private static async void ExitIfNothingArrives()
    {
        await Task.Delay(TimeSpan.FromSeconds(30));
        if (Queue.Jobs.Count == 0 && Volatile.Read(ref _emptyBinNoticesOpen) == 0 && Window is { IsShown: false } && TryBeginExit(force: false))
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

    /// <summary>
    /// A run started by the Windows Task Scheduler. It works quietly: no window and no hand-off pipe (Explorer starts
    /// an ordinary Nax-Copy for its own work), and it ends by itself when the sync finished without errors. Only when
    /// something failed does the window open, so that the user sees what and why.
    /// </summary>
    private async Task RunScheduleAsync(string id)
    {
        if (ScheduleStore.TryLoad() is not { } schedules)
        {
            // The schedules exist but can't be read: say so, or the sync would silently stop happening (review 2026-10-30).
            MessageBox(0, LocalizationService.Format("SchedulesUnreadable", ScheduleStore.FilePath), "Nax-Copy", 0x30 | MessageBoxSetForeground);
            Exit();
            return;
        }
        var schedule = schedules.FirstOrDefault(s => s.Id == id);
        if (schedule is not null && schedule.Enabled && ScheduledSync.Problem(schedule) is { } problem)
        {
            // A schedule that can't run as it is (two sources of the same name in a file edited by hand, for example)
            // says so instead of stopping without a trace (review 2026-10-30).
            MessageBox(0, $"{schedule.Name}: {LocalizationService.Get("ScheduleProblem" + problem)}", "Nax-Copy", 0x30 | MessageBoxSetForeground);
            Exit();
            return;
        }
        if (schedule is null || !schedule.Enabled)
        {
            WriteCrashLog(new InvalidOperationException($"Scheduled sync {id} not run: {(schedule is null ? "unknown" : "switched off")}."));
            Exit();
            return;
        }
        Queue.QueuePerDisk = Settings.QueuePerDisk;
        Window = new MainWindow(); // stays hidden unless the sync fails
        var options = ScheduledSync.CreateOptions(Settings);
        var job = await Task.Run(() => Queue.Enqueue(ScheduledSync.Request(schedule), options));
        while (!job.Completion!.IsCompleted)
        {
            await Task.WhenAny(job.Completion, Task.Delay(500));
            if (!Window.IsShown && job.Job.Progress.Snapshot().WaitingFor is not null)
                Window.ShowAndActivate();
        }
        var result = await job.Completion;
        for (var i = 0; i < 100 && !Window.HasRecorded(job.Id); i++)
            await Task.Delay(50); // the window writes the history entry when it sees the job finish
        await Window.HistoryWritten();
        if (result.State == JobState.Completed && result.Failures.Count == 0)
        {
            Exit();
            return;
        }
        Window.ShowAndActivate(); // the card shows what failed; closing the window ends the run
    }

    /// <summary>
    /// Starts a schedule's sync now in this instance, with a visible card ("Run now" in the schedules dialog).
    /// </summary>
    internal static void RunScheduleNow(SyncSchedule schedule)
    {
        var options = ScheduledSync.CreateOptions(Settings);
        _ = Task.Run(() => Queue.Enqueue(ScheduledSync.Request(schedule), options));
    }

    /// <summary>This exe is the one the installer registered (not a development build somewhere else).</summary>
    private static bool InstalledHere()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"Software\NaxCopy");
        return key?.GetValue("InstallFolder") is string folder && Environment.ProcessPath is { } exe
            && string.Equals(Path.GetDirectoryName(exe)?.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Nax-Copy was uninstalled while it ran (it stays open while a job runs, and the installer never kills it): the
    /// uninstall removed this user's data folder and settings, and this instance would write them again on its way
    /// out (history, settings, logs). So it removes them once more when it exits (review 2026-10-28). An upgrade
    /// keeps the installer's registry values, so this only happens after a real uninstall.
    /// </summary>
    private static void RemoveUserDataIfUninstalled()
    {
        try
        {
            using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"Software\NaxCopy"))
            {
                if (key?.GetValue("InstallFolder") is not null || key?.GetValue("AppPath") is not null)
                    return; // still installed (or an upgrade is in progress)
            }
            JobHistory.Stop(); // an entry still being written finishes first, and none follows
            if (Directory.Exists(SettingsStore.DataDirectory))
                Directory.Delete(SettingsStore.DataDirectory, recursive: true);
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\NaxCopy", throwOnMissingSubKey: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Best effort while the process ends.
        }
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
