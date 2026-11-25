using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NaxCopy.Core;
using L = NaxCopy.LocalizationService;

namespace NaxCopy;

public sealed partial class MainWindow : Window
{
    private readonly ObservableCollection<JobViewModel> _jobs = [];
    private readonly DispatcherQueueTimer _timer;
    private bool _closeConfirmed;
    private int _autoCloseVersion;

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        SystemBackdrop = new MicaBackdrop();
        // Width is fixed; the height follows the content (FitToContent).
        AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(Pixels(WindowWidth), Pixels(MinimumHeight)));
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        if (App.IsElevated)
            AppWindow.Title = TitleText.Text = L.Get("TitleElevated");
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = Pixels(480);
            presenter.PreferredMinimumHeight = Pixels(MinimumHeight);
        }

        JobList.ItemsSource = _jobs;
        // After every layout pass: refit when the content height changed (a job added, a card losing its file line).
        RootGrid.LayoutUpdated += OnLayoutUpdated;
        _jobs.CollectionChanged += (_, _) => UpdateSummary();
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(250);
        _timer.Tick += (_, _) => RefreshRunning();
        App.Queue.JobChanged += job => DispatcherQueue.TryEnqueue(() => OnJobChanged(job));
        AppWindow.Closing += OnClosing;
        Closed += OnClosed;
        UpdateSummary();
    }

    /// <summary>
    /// Set once the window is closed. Layout passes, timer ticks and queue events can still arrive afterwards;
    /// touching the window then throws RO_E_CLOSED and takes the process down (seen in 0.1.1 on every close).
    /// </summary>
    private bool _closed;

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        RootGrid.LayoutUpdated -= OnLayoutUpdated;
        _timer.Stop();
    }

    private void OnLayoutUpdated(object? sender, object e) => FitToContent();

    public bool IsShown { get; private set; }

    public void ShowAndActivate()
    {
        if (_closed)
            return;
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        IsShown = true;
        Activate();
        SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
    }

    private void RootGrid_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateSummary();
        FitToContent();
        _loaded.TrySetResult();
    }

    /// <summary>
    /// Completes on the first layout. A dialog needs the window's XamlRoot, which a window started a moment ago for a
    /// hand-off doesn't have yet ("Delete with Nax-Copy" asks right away; without waiting the dialog failed).
    /// </summary>
    private readonly TaskCompletionSource _loaded = new();

    private const double WindowWidth = 640;
    private const double MinimumHeight = 200;
    private const double DialogHeight = 620;
    private int _dialogs;

    private double Scale => Content?.XamlRoot?.RasterizationScale
        ?? GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;

    private int Pixels(double dips) => (int)Math.Ceiling(dips * Scale);

    /// <summary>
    /// Makes the window exactly as tall as title bar + job cards + footer: no empty area under one job, more room as
    /// jobs are added, up to 80% of the screen (then the cards scroll). Skipped while maximized or a dialog is open.
    /// </summary>
    private void FitToContent()
    {
        if (_closed || _dialogs > 0 || Content?.XamlRoot is null || AppWindow.Presenter is OverlappedPresenter { State: not OverlappedPresenterState.Restored })
            return;

        // DesiredSize comes from the last layout pass; the ScrollViewer measures the cards with unlimited height,
        // so it is their full height even when they don't fit.
        var body = _jobs.Count == 0 ? EmptyPanel.DesiredSize.Height : JobList.DesiredSize.Height + JobScroller.Padding.Top + JobScroller.Padding.Bottom;
        var height = Math.Max(MinimumHeight, AppTitleBar.Height + body + Footer.DesiredSize.Height);
        if (Math.Abs(height - _fittedHeight) < 1)
            return;
        _fittedHeight = height;
        SetClientHeight(height);
    }

    private double _fittedHeight;

    private void SetClientHeight(double dips)
    {
        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var pixels = Math.Min(Pixels(dips), (int)(workArea.Height * 0.8));
        if (Math.Abs(AppWindow.ClientSize.Height - pixels) <= 1)
            return;
        AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(AppWindow.ClientSize.Width, pixels));
        // Growing must not push the window off the bottom of the screen.
        var position = AppWindow.Position;
        var bottom = workArea.Y + workArea.Height;
        if (position.Y + AppWindow.Size.Height > bottom)
            AppWindow.Move(new Windows.Graphics.PointInt32(position.X, Math.Max(workArea.Y, bottom - AppWindow.Size.Height)));
    }

    /// <summary>A ContentDialog can't be taller than its window; grow for the dialog, shrink back afterwards.</summary>
    public async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        await _loaded.Task;
        _dialogs++;
        if (AppWindow.ClientSize.Height < Pixels(DialogHeight))
            SetClientHeight(DialogHeight);
        try
        {
            dialog.XamlRoot = Content.XamlRoot;
            return await dialog.ShowAsync();
        }
        finally
        {
            _dialogs--;
            _fittedHeight = 0; // the window was enlarged for the dialog; fit it back
            FitToContent();
        }
    }

    private void OnJobChanged(QueuedJob job)
    {
        if (_closed)
            return;
        var row = _jobs.FirstOrDefault(r => r.Job == job);
        if (row is null)
        {
            row = new JobViewModel(job);
            _jobs.Add(row);
        }
        row.Refresh();
        UpdateSummary();
        if (!_timer.IsRunning && _jobs.Any(static r => !r.IsFinished))
            _timer.Start();
        if (job.IsFinished)
        {
            if (_recorded.Add(job.Id))
            {
                var entry = JobHistory.FromJob(job, FailureText.Of);
                _historyWrites.RemoveAll(static task => task.IsCompletedSuccessfully);
                _historyWrites.Add(Task.Run(() => JobHistory.Append(entry)));
            }
            _ = AutoCloseWhenDoneAsync();
        }
    }

    private readonly HashSet<int> _recorded = [];
    private readonly List<Task> _historyWrites = [];

    /// <summary>UI thread: whether the history entry of this finished job was started.</summary>
    public bool HasRecorded(int jobId) => _recorded.Contains(jobId);

    /// <summary>UI thread: completes when every history entry started so far is written (a scheduled run exits after it).</summary>
    public Task HistoryWritten() => Task.WhenAll([.. _historyWrites]);

    private async void Schedules_Click(object sender, RoutedEventArgs e)
    {
        await App.DialogGate.WaitAsync();
        try
        {
            await SchedulesDialog.ShowAsync(this);
        }
        finally
        {
            App.DialogGate.Release();
        }
    }

    private async void History_Click(object sender, RoutedEventArgs e)
    {
        await App.DialogGate.WaitAsync();
        try
        {
            await HistoryDialog.ShowAsync(this);
        }
        finally
        {
            App.DialogGate.Release();
        }
    }

    private void RefreshRunning()
    {
        if (_closed)
            return;
        foreach (var row in _jobs.Where(static r => !r.IsFinished))
            row.Refresh();
        UpdateSummary();
        if (_jobs.All(static r => r.IsFinished))
            _timer.Stop();
    }

    private void UpdateSummary()
    {
        EmptyPanel.Visibility = _jobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearFinishedButton.Visibility = _jobs.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyBody.Text = !SettingsStore.ExplorerHandlerInstalled ? L.Get("EmptyNoIntegration")
            : !SettingsStore.ExplorerIntegration ? L.Get("EmptyIntegrationOff")
            : L.Get("EmptyIntegrationOn");

        var running = _jobs.Count(static r => !r.IsFinished && !r.Job.IsWaiting);
        var waiting = _jobs.Count(static r => r.Job.IsWaiting);
        var finished = _jobs.Count(static r => r.IsFinished);
        var parts = new List<string>();
        if (running > 0)
            parts.Add(L.Plural("SummaryRunning", running, running));
        if (waiting > 0)
            parts.Add(L.Plural("SummaryWaiting", waiting, waiting));
        if (finished > 0)
            parts.Add(L.Format("SummaryFinished", finished));
        SummaryText.Text = string.Join(" · ", parts);
        ClearFinishedButton.IsEnabled = finished > 0;
    }

    /// <summary>With "close when done": once everything finished cleanly, close after a moment (the process exits with the window).</summary>
    private async Task AutoCloseWhenDoneAsync()
    {
        var version = ++_autoCloseVersion;
        if (!App.Settings.CloseWhenDone || !CleanlyDone())
            return;
        await Task.Delay(1500);
        if (!_closed && version == _autoCloseVersion && CleanlyDone() && App.DialogGate.CurrentCount == 1 && App.TryBeginExit(force: false))
        {
            _closeConfirmed = true; // decided under the exit lock; OnClosing must not ask again
            Close();
        }
    }

    /// <summary>Called when the last accepted hand-off reached the queue: the auto-close check skipped while it was in flight.</summary>
    public void RecheckAutoClose() => _ = AutoCloseWhenDoneAsync();

    private bool CleanlyDone() =>
        !App.Queue.HasActiveJobs && !App.HasPendingHandoffs && _jobs.Count > 0
        && _jobs.All(static r => r.Job.Result is { Failures.Count: 0, State: JobState.Completed or JobState.Cancelled });

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        // Nothing running and nothing accepted but not yet queued: close, and refuse hand-offs from now on.
        if (_closeConfirmed || App.TryBeginExit(force: false))
            return;

        args.Cancel = true;
        App.SetCloseQuestionOpen(true); // no new hand-offs while the user decides
        // A hidden or minimized window (a scheduled sync, background start, or minimized taskbar window) may get a close
        // request from the installer or taskbar: restore and show it first so the prompt is visible (review 2026-10-30).
        ShowAndActivate();
        var confirmed = false;
        await App.DialogGate.WaitAsync();
        try
        {
            var dialog = new ContentDialog
            {

                Title = L.Get("CloseRunningTitle"),
                Content = L.Get("CloseRunningBody"),
                PrimaryButtonText = L.Get("CloseRunningConfirm"),
                CloseButtonText = L.Get("CloseRunningKeep"),
                DefaultButton = ContentDialogButton.Close,
            };
            confirmed = await ShowDialogAsync(dialog) == ContentDialogResult.Primary;
        }
        finally
        {
            App.DialogGate.Release();
            if (!confirmed)
                App.SetCloseQuestionOpen(false);
        }
        if (!confirmed)
            return;

        App.TryBeginExit(force: true);
        // Let running files stop cleanly before the process goes: a cancelled copy removes its temporary file, and an
        // interrupted delete or move stops between items. A hand-off accepted before the question may still reach the
        // queue meanwhile; it is cancelled too. Up to 30 s in all (it was 5 s per job before 0.1.14).
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            foreach (var job in App.Queue.Jobs.Where(static j => !j.IsFinished))
                App.Queue.Cancel(job);
            var running = App.Queue.Jobs.Where(static j => !j.IsFinished).Select(static j => j.Completion).OfType<Task<CopyResult>>().ToList();
            if ((running.Count == 0 && !App.HasPendingHandoffs) || DateTime.UtcNow >= deadline)
                break;
            await (running.Count == 0 ? Task.Delay(250) : Task.WhenAny(Task.WhenAll(running), Task.Delay(250)));
        }
        _closeConfirmed = true;
        Close();
    }

    private static JobViewModel Row(object sender) => (JobViewModel)((FrameworkElement)sender).DataContext;

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        var row = Row(sender);
        if (row.Job.Job.IsPaused)
            row.Job.Job.Resume();
        else
            row.Job.Job.Pause();
        row.Refresh();
    }

    private void StartNow_Click(object sender, RoutedEventArgs e) => App.Queue.StartNow(Row(sender).Job);

    private void Cancel_Click(object sender, RoutedEventArgs e) => App.Queue.Cancel(Row(sender).Job);

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        var row = Row(sender);
        var job = row.Job;
        if (job.NeedsElevation)
        {
            // Nothing ran (UAC was declined): ask again with the same job, in place of this card. The stored request
            // itself, so a delete keeps its folders to remove if empty (review 2026-10-28: rebuilding it from the
            // sources dropped them, and a retry of only such folders became an empty delete that "succeeded").
            App.Queue.Remove(job);
            _jobs.Remove(row);
            App.Enqueue(job.Request, isRetry: job.IsRetry, confirmedInApp: true, forceElevation: true); // the user asked for it again on this card
            return;
        }
        if (job.Request.Mode == CopyMode.Delete)
        {
            // Exactly the failed items; through the access check, so items that failed with "access denied" go to an
            // elevated Nax-Copy (UAC) instead of failing again.
            if (JobQueue.DeleteRetryRequest(job) is { } retry)
                App.Enqueue(retry, isRetry: true, confirmedInApp: true); // the user just asked for exactly these items
            return;
        }
        if (!App.IsElevated && job.Result is { } result && result.Failures.Any(static f => f.ErrorCode == 5 && f.Kind is FailureKind.Error or FailureKind.SourceNotDeleted or FailureKind.SourceFolderLeft))
        {
            var retrySources = result.Failures.Any(static f => f.Kind == FailureKind.NoSpace)
                ? []
                : result.Failures.Where(static f => f.Source.Length > 0 && f.Kind != FailureKind.SourceFolderLeft && f.ErrorCode != 0)
                    .Select(static f => f.Source).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (retrySources.Count == 0 && result.FilesCopied > 0)
            {
                var leftoverFolders = result.Failures
                    .Where(static f => f.Kind == FailureKind.SourceFolderLeft && f.ErrorCode == 5 && f.Source.Length > 0 && Directory.Exists(f.Source))
                    .Select(static f => f.Source)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (leftoverFolders.Count > 0)
                {
                    App.Enqueue(new CopyRequest([], "", CopyMode.Delete) { RemoveIfEmpty = leftoverFolders },
                        isRetry: true, confirmedInApp: true, forceElevation: true);
                    return;
                }
                _ = Task.Run(() => App.Queue.EnqueueRetry(job, App.Settings.CreateOptions(), ConflictPrompt.AskAsync));
                return;
            }
            var replaceable = job.Job.CreatedTargets.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (job.Request.ReplaceableTargets.Count > 0)
                replaceable.UnionWith(job.Request.ReplaceableTargets);
            var elevatedRetry = job.Request with { RetrySources = retrySources, ReplaceableTargets = replaceable.ToArray() };
            App.Enqueue(elevatedRetry, isRetry: true, confirmedInApp: true, forceElevation: true);
            return;
        }
        // Existing targets the first attempt didn't create go through the conflict question, not "replace all".
        _ = Task.Run(() => App.Queue.EnqueueRetry(job, App.Settings.CreateOptions(), ConflictPrompt.AskAsync));
    }

    private void OpenTarget_Click(object sender, RoutedEventArgs e)
    {
        var destination = Row(sender).Job.Request.Destination;
        if (!Directory.Exists(destination)) return;
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
            { UseShellExecute = false };
        start.ArgumentList.Add(destination);
        using var process = Process.Start(start);
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        var row = Row(sender);
        App.Queue.Remove(row.Job);
        _jobs.Remove(row);
    }

    private void ClearFinished_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _jobs.Where(static r => r.IsFinished).ToList())
        {
            App.Queue.Remove(row.Job);
            _jobs.Remove(row);
        }
    }

    private async void ShowErrors_Click(object sender, RoutedEventArgs e)
    {
        var job = Row(sender).Job;
        var failures = job.Result?.Failures ?? [];
        // Every message wraps in full; a list of single lines cut "The process cannot access the" off mid-sentence (2026-10-22).
        var list = new StackPanel { Spacing = 12, MaxWidth = 520 };
        foreach (var failure in failures)
        {
            var item = new StackPanel { Spacing = 2 };
            item.Children.Add(new TextBlock { Text = FailureText.Of(failure), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            item.Children.Add(new TextBlock
            {
                Text = failure.Source.Length > 0 ? failure.Source : failure.Target,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Style = (Style)Application.Current.Resources["MutedTextStyle"],
            });
            list.Children.Add(item);
        }
        var content = new ScrollViewer { Content = list, MaxHeight = 420, Padding = new Thickness(0, 0, 12, 0) };
        await App.DialogGate.WaitAsync();
        try
        {
            var dialog = new ContentDialog
            {
                Title = L.Plural("ErrorsTitle", failures.Count, failures.Count),
                Content = content,
                PrimaryButtonText = L.Get("ErrorsCopy"),
                CloseButtonText = L.Get("Close"),
            };
            if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary)
            {
                var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                package.SetText(string.Join(Environment.NewLine, failures.Select(static f => $"{f.Source}\t{f.Target}\t{FailureText.Of(f)}")));
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            }
        }
        finally
        {
            App.DialogGate.Release();
        }
    }

    private async void Settings_Click(object sender, RoutedEventArgs e)
    {
        await App.DialogGate.WaitAsync();
        try
        {
            var dialog = new SettingsDialog();
            await ShowDialogAsync(dialog);
        }
        finally
        {
            App.DialogGate.Release();
        }
        UpdateSummary();
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);
}
