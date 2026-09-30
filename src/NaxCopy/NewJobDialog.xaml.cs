using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NaxCopy.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using L = NaxCopy.LocalizationService;

namespace NaxCopy;

/// <summary>Starts a copy or move from inside the app: sources from pickers or drag-and-drop, a destination folder, the mode.</summary>
public sealed partial class NewJobDialog : ContentDialog
{
    private readonly ObservableCollection<string> _sources = [];

    public NewJobDialog()
    {
        InitializeComponent();
        SourceList.ItemsSource = _sources;
        _sources.CollectionChanged += (_, _) => Validate();
        ModeBox.Items.Add(L.Get("NewJobModeCopy"));
        ModeBox.Items.Add(L.Get("NewJobModeMove"));
        ModeBox.SelectedIndex = 0;
        DestinationBox.Text = App.Settings.LastDestination ?? "";
        Validate();
    }

    /// <summary>The job to queue, set when the dialog was closed with "Start".</summary>
    public HandoffRequest? Request { get; private set; }

    private static nint WindowHandle => WinRT.Interop.WindowNative.GetWindowHandle(App.Window);

    private async void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker { ViewMode = PickerViewMode.List };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
        foreach (var file in await picker.PickMultipleFilesAsync())
            AddSource(file.Path);
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        if (await PickFolderAsync() is { } folder)
            AddSource(folder);
    }

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        if (await PickFolderAsync() is { } folder)
            DestinationBox.Text = folder;
    }

    private static async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    private void RemoveSources_Click(object sender, RoutedEventArgs e)
    {
        foreach (var path in SourceList.SelectedItems.Cast<string>().ToList())
            _sources.Remove(path);
    }

    private void SourceList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        RemoveSourcesButton.IsEnabled = SourceList.SelectedItems.Count > 0;

    private void Sources_DragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;
        e.AcceptedOperation = DataPackageOperation.Link; // we only take the paths; nothing happens to the files yet
        e.DragUIOverride.Caption = L.Get("NewJobDropCaption");
    }

    private async void Sources_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;
        foreach (var item in await e.DataView.GetStorageItemsAsync())
        {
            if (item is IStorageItem { Path.Length: > 0 } storageItem)
                AddSource(storageItem.Path);
        }
    }

    private void AddSource(string path)
    {
        if (!string.IsNullOrEmpty(path) && !_sources.Contains(path, StringComparer.OrdinalIgnoreCase))
            _sources.Add(path);
    }

    private void Input_Changed(object sender, TextChangedEventArgs e) => Validate();

    private void Validate()
    {
        SourcesEmpty.Visibility = _sources.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var destination = DestinationBox.Text.Trim().Trim('"');
        string? error = null;
        if (destination.Length > 0 && !IsFullPath(destination))
            error = L.Get("NewJobDestinationNotFull");
        else if (destination.Length > 0 && File.Exists(destination))
            error = L.Get("NewJobDestinationIsFile");
        else if (destination.Length > 0 && !FolderAccess.CanCreateIn(destination))
            error = L.Get("NewJobDestinationNeedsAdmin");
        DestinationError.Text = error ?? "";
        DestinationError.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
        IsPrimaryButtonEnabled = _sources.Count > 0 && destination.Length > 0 && error is null;
    }

    private static bool IsFullPath(string path)
    {
        try
        {
            return Path.IsPathFullyQualified(path) && Path.GetFullPath(path).Length > 0;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private void Start_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var destination = Path.GetFullPath(DestinationBox.Text.Trim().Trim('"'));
        Request = new HandoffRequest(ModeBox.SelectedIndex == 1 ? CopyMode.Move : CopyMode.Copy, destination, _sources.ToList());
        App.Settings.LastDestination = destination;
        try
        {
            SettingsStore.Save(App.Settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            App.WriteCrashLog(ex);
        }
    }
}
