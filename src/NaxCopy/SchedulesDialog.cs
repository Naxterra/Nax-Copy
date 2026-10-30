using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NaxCopy.Core;
using L = NaxCopy.LocalizationService;

namespace NaxCopy;

/// <summary>
/// The scheduled syncs: a list with edit, run now and delete, and a form for a new or changed schedule. Saving writes
/// %LOCALAPPDATA%\NaxCopy\schedules.json and creates or updates the task in the Windows Task Scheduler.
/// </summary>
public sealed class SchedulesDialog
{
    private readonly MainWindow _window;
    private readonly ContentDialog _dialog;
    private List<SyncSchedule> _schedules = [];
    private SyncSchedule? _editing;

    // The form's controls, filled when a schedule is edited.
    private readonly TextBox _name = new() { Header = L.Get("ScheduleName") };
    private readonly TextBlock _source = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private string _sourcePath = "";
    private readonly TextBlock _destination = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private string _destinationPath = "";
    private readonly TimePicker _time = new() { Header = L.Get("ScheduleTime"), ClockIdentifier = "24HourClock" };
    private readonly List<(DayOfWeek Day, CheckBox Box)> _days = [];
    private readonly ToggleSwitch _enabled = new() { Header = L.Get("ScheduleEnabled") };
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };

    private SchedulesDialog(MainWindow window)
    {
        _window = window;
        _dialog = new ContentDialog { Title = L.Get("SchedulesTitle"), DefaultButton = ContentDialogButton.None };
        _dialog.PrimaryButtonClick += OnPrimary;
        _dialog.SecondaryButtonClick += OnSecondary;
        var firstDay = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
        for (var i = 0; i < 7; i++)
        {
            var day = (DayOfWeek)(((int)firstDay + i) % 7);
            _days.Add((day, new CheckBox { Content = CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedDayName(day), MinWidth = 0 }));
        }
    }

    /// <summary>UI thread, inside <see cref="App.DialogGate"/>.</summary>
    public static async Task ShowAsync(MainWindow window)
    {
        var dialog = new SchedulesDialog(window);
        if (await Task.Run(ScheduleStore.TryLoad) is { } schedules)
        {
            dialog._schedules = schedules;
            dialog.ShowList();
        }
        else
        {
            // Unreadable: show that, and offer no way to save, which would replace the schedules that are there.
            dialog.ShowList(L.Format("SchedulesUnreadable", ScheduleStore.FilePath));
            dialog._dialog.PrimaryButtonText = "";
        }
        await window.ShowDialogAsync(dialog._dialog);
    }

    private static Style Muted => (Style)Application.Current.Resources["MutedTextStyle"];

    private void ShowList(string? error = null)
    {
        _editing = null;
        var list = new StackPanel { Spacing = 14, MaxWidth = 540 };
        if (error is not null)
            list.Children.Add(new TextBlock { Text = error, TextWrapping = TextWrapping.Wrap });
        if (_schedules.Count == 0 && error is null)
            list.Children.Add(new TextBlock { Text = L.Get("SchedulesEmpty"), TextWrapping = TextWrapping.Wrap, Style = Muted });
        foreach (var schedule in _schedules)
            list.Children.Add(Row(schedule));
        _dialog.Content = new ScrollViewer { Content = list, MaxHeight = 460, Padding = new Thickness(0, 0, 12, 0) };
        _dialog.PrimaryButtonText = L.Get("ScheduleNew");
        _dialog.SecondaryButtonText = "";
        _dialog.CloseButtonText = L.Get("DialogClose");
        _dialog.DefaultButton = ContentDialogButton.Close;
    }

    private StackPanel Row(SyncSchedule schedule)
    {
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(new TextBlock { Text = schedule.Name, TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
        panel.Children.Add(new TextBlock { Text = L.Format("ScheduleSummary", string.Join(", ", schedule.Sources), schedule.Destination), TextWrapping = TextWrapping.Wrap, Style = Muted });
        var when = When(schedule);
        panel.Children.Add(new TextBlock { Text = schedule.Enabled ? when : $"{when} ({L.Get("ScheduleOff")})", Style = Muted });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        buttons.Children.Add(MakeButton(L.Get("ScheduleEdit"), () => ShowForm(schedule)));
        buttons.Children.Add(MakeButton(L.Get("ScheduleRunNow"), () =>
        {
            // The same check as before saving: a schedule saved by an older build (two folders, for example) is not
            // run as it is, because its folders' contents would mix in the destination (review 2026-10-30).
            if (ScheduledSync.Problem(schedule) is { } problem)
            {
                ShowList(L.Get("ScheduleProblem" + problem));
                return;
            }
            App.RunScheduleNow(schedule);
            _dialog.Hide(); // the card in the window shows the run
        }));
        buttons.Children.Add(MakeButton(L.Get("ScheduleDelete"), () => _ = DeleteAsync(schedule)));
        panel.Children.Add(buttons);
        return panel;
    }

    private static Button MakeButton(string text, Action action)
    {
        var button = new Button { Content = text };
        button.Click += (_, _) => action();
        return button;
    }

    private static string When(SyncSchedule schedule)
    {
        var time = schedule.Time.ToString("t", CultureInfo.CurrentCulture);
        if (schedule.Days.Distinct().Count() == 7)
            return L.Format("ScheduleDaily", time);
        var firstDay = (int)CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
        var days = schedule.Days.Distinct().OrderBy(d => ((int)d - firstDay + 7) % 7)
            .Select(static d => CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedDayName(d));
        return L.Format("ScheduleOnDays", string.Join(", ", days), time);
    }

    /// <summary>The form is built once and only refilled: a XAML element can't be put into a second parent.</summary>
    private ScrollViewer? _form;

    private ScrollViewer BuildForm()
    {
        var days = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        foreach (var (_, box) in _days)
            days.Children.Add(box);

        var form = new StackPanel { Spacing = 10, MaxWidth = 540 };
        form.Children.Add(_name);
        form.Children.Add(new TextBlock { Text = L.Get("ScheduleSource") });
        form.Children.Add(FolderRow(_source, async () =>
        {
            if (await PickFolderAsync() is { } folder)
            {
                _sourcePath = folder;
                RefreshFolders();
            }
        }));
        form.Children.Add(new TextBlock { Text = L.Get("ScheduleDestination") });
        form.Children.Add(FolderRow(_destination, async () =>
        {
            if (await PickFolderAsync() is { } folder)
            {
                _destinationPath = folder;
                RefreshFolders();
            }
        }));
        form.Children.Add(_time);
        form.Children.Add(new TextBlock { Text = L.Get("ScheduleDays") });
        form.Children.Add(days);
        form.Children.Add(_enabled);
        form.Children.Add(new TextBlock { Text = L.Get("ScheduleHint"), TextWrapping = TextWrapping.Wrap, Style = Muted });
        form.Children.Add(_message);
        return new ScrollViewer { Content = form, MaxHeight = 460, Padding = new Thickness(0, 0, 12, 0) };
    }

    private void ShowForm(SyncSchedule? schedule)
    {
        _editing = schedule ?? new SyncSchedule();
        _name.Text = _editing.Name;
        _sourcePath = _editing.Sources.FirstOrDefault() ?? "";
        _destinationPath = _editing.Destination;
        _time.Time = _editing.Time.ToTimeSpan();
        foreach (var (day, box) in _days)
            box.IsChecked = _editing.Days.Contains(day);
        _enabled.IsOn = _editing.Enabled;
        _message.Visibility = Visibility.Collapsed;
        RefreshFolders();
        _dialog.Content = _form ??= BuildForm();
        _dialog.PrimaryButtonText = L.Get("ScheduleSave");
        _dialog.SecondaryButtonText = L.Get("ScheduleBack");
        _dialog.CloseButtonText = "";
        _dialog.DefaultButton = ContentDialogButton.Primary;
    }

    /// <summary>A folder path with its "Choose…" button.</summary>
    private static Grid FolderRow(TextBlock path, Func<Task> choose)
    {
        var button = new Button { Content = L.Get("ScheduleChooseFolder") };
        button.Click += async (_, _) => await choose();
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(button, 1);
        row.Children.Add(path);
        row.Children.Add(button);
        return row;
    }

    private void RefreshFolders()
    {
        _source.Text = _sourcePath.Length > 0 ? _sourcePath : L.Get("ScheduleNoSource");
        _source.Style = _sourcePath.Length > 0 ? null : Muted;
        _destination.Text = _destinationPath.Length > 0 ? _destinationPath : L.Get("ScheduleNoDestination");
        _destination.Style = _destinationPath.Length > 0 ? null : Muted;
    }

    private async Task<string?> PickFolderAsync()
    {
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(_window.AppWindow.Id);
            return (await picker.PickSingleFolderAsync())?.Path;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException)
        {
            ShowMessage(ex.Message);
            return null;
        }
    }


    private void ShowMessage(string text)
    {
        _message.Text = text;
        _message.Visibility = Visibility.Visible;
    }

    private async void OnPrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true; // the dialog stays open and switches between the list and the form
        if (_editing is null)
        {
            ShowForm(null);
            return;
        }

        var schedule = new SyncSchedule
        {
            Id = _editing.Id,
            Name = _name.Text.Trim(),
            Sources = _sourcePath.Length > 0 ? [_sourcePath] : [],
            Destination = _destinationPath,
            Time = TimeOnly.FromTimeSpan(_time.Time),
            Days = [.. _days.Where(static d => d.Box.IsChecked == true).Select(static d => d.Day)],
            Enabled = _enabled.IsOn,
        };
        if (ScheduledSync.Problem(schedule) is { } problem)
        {
            ShowMessage(L.Get("ScheduleProblem" + problem));
            return;
        }

        var deferral = args.GetDeferral();
        try
        {
            var schedules = _schedules.Where(s => s.Id != schedule.Id).Append(schedule).OrderBy(static s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            try
            {
                await Task.Run(() => ScheduleStore.Save(schedules));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ShowMessage(L.Format("ScheduleSaveFailed", ItemFailure.SystemText(ex)));
                return;
            }
            _schedules = schedules; // saved: the list follows the file even if Windows refuses the task below

            string? error;
            try
            {
                var exe = Environment.ProcessPath ?? "";
                error = await Task.Run(() => ScheduledSync.Register(schedule, exe));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                error = ItemFailure.SystemText(ex);
            }
            if (error is not null)
            {
                ShowMessage(L.Format("ScheduleRegisterFailed", error));
                return;
            }
            ShowList();
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void OnSecondary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        ShowList();
    }

    private async Task DeleteAsync(SyncSchedule schedule)
    {
        var schedules = _schedules.Where(s => s.Id != schedule.Id).ToList();
        try
        {
            // The task first: if Windows keeps it, the schedule stays too, or the task would go on starting runs of a
            // schedule that no longer exists (review 2026-10-30).
            if (await Task.Run(() => ScheduledSync.Unregister(schedule)) is { } error)
            {
                ShowList(L.Format("ScheduleDeleteFailed", error));
                return;
            }
            await Task.Run(() => ScheduleStore.Save(schedules));
            _schedules = schedules;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowList(L.Format("ScheduleSaveFailed", ItemFailure.SystemText(ex)));
            return;
        }
        ShowList();
    }
}
