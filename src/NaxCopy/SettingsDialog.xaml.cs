using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NaxCopy.Core;
using L = NaxCopy.LocalizationService;

namespace NaxCopy;

public sealed partial class SettingsDialog : ContentDialog
{
    private static readonly ConflictPolicy[] Policies = [ConflictPolicy.Ask, ConflictPolicy.Overwrite, ConflictPolicy.OverwriteIfChanged, ConflictPolicy.OverwriteIfNewer, ConflictPolicy.Skip, ConflictPolicy.KeepBoth];
    private static readonly string[] Languages = [.. SettingsTransfer.Languages];

    public SettingsDialog()
    {
        InitializeComponent();
        var settings = App.Settings;

        var installed = SettingsStore.ExplorerHandlerInstalled;
        IntegrationSwitch.IsOn = installed && SettingsStore.ExplorerIntegration;
        IntegrationSwitch.IsEnabled = installed;
        IntegrationSwitch.Toggled += (_, _) => DeleteSwitch.IsEnabled = SettingsStore.ExplorerHandlerInstalled && IntegrationSwitch.IsOn;
        IntegrationHint.Text = L.Get(installed ? "SettingsIntegrationHint" : "SettingsIntegrationMissing");
        DeleteSwitch.IsOn = installed && SettingsStore.DeleteIntegration;
        DeleteSwitch.IsEnabled = installed && IntegrationSwitch.IsOn;

        foreach (var policy in Policies)
            ConflictBox.Items.Add(L.Get("Policy" + policy));
        ConflictBox.SelectedIndex = Math.Max(0, Array.IndexOf(Policies, settings.DefaultConflict));

        VerifySwitch.IsOn = settings.Verify;
        QueueSwitch.IsOn = settings.QueuePerDisk;
        CloseSwitch.IsOn = settings.CloseWhenDone;

        LanguageBox.Items.Add("Deutsch");
        LanguageBox.Items.Add("English");
        LanguageBox.SelectedIndex = Math.Max(0, Array.IndexOf(Languages, App.CurrentLanguage));
    }

    /// <summary>What the dialog shows right now: exported as it is, and the base that an import fills in.</summary>
    private SettingsSnapshot Shown() => new(
        new AppSettings
        {
            DefaultConflict = Policies[Math.Max(0, ConflictBox.SelectedIndex)],
            Verify = VerifySwitch.IsOn,
            QueuePerDisk = QueueSwitch.IsOn,
            CloseWhenDone = CloseSwitch.IsOn,
        },
        Languages[Math.Max(0, LanguageBox.SelectedIndex)],
        IntegrationSwitch.IsOn,
        DeleteSwitch.IsOn);

    /// <summary>Puts imported settings into the dialog; nothing is applied until the user saves.</summary>
    private void Show(SettingsSnapshot snapshot)
    {
        ConflictBox.SelectedIndex = Math.Max(0, Array.IndexOf(Policies, snapshot.Settings.DefaultConflict));
        VerifySwitch.IsOn = snapshot.Settings.Verify;
        QueueSwitch.IsOn = snapshot.Settings.QueuePerDisk;
        CloseSwitch.IsOn = snapshot.Settings.CloseWhenDone;
        LanguageBox.SelectedIndex = Math.Max(0, Array.IndexOf(Languages, snapshot.Language));
        // Without the Explorer extension the switches stay off and disabled, whatever the file says.
        if (IntegrationSwitch.IsEnabled)
            IntegrationSwitch.IsOn = snapshot.ExplorerIntegration;
        if (SettingsStore.ExplorerHandlerInstalled)
        {
            DeleteSwitch.IsEnabled = IntegrationSwitch.IsOn;
            DeleteSwitch.IsOn = snapshot.DeleteIntegration;
        }
    }

    private void ShowStatus(string text)
    {
        TransferStatus.Text = text;
        TransferStatus.Visibility = Visibility.Visible;
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (App.Window is not { } window)
            return;
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(window.AppWindow.Id)
            {
                SuggestedFileName = "Nax-Copy-Settings",
                DefaultFileExtension = SettingsTransfer.FileExtension,
            };
            picker.FileTypeChoices.Add(L.Get("SettingsFileType"), [SettingsTransfer.FileExtension]);
            if (await picker.PickSaveFileAsync() is not { } picked)
                return;
            var shown = Shown();
            await Task.Run(() => SettingsTransfer.Export(picked.Path, shown)); // a slow network or cloud path must not freeze the window
            ShowStatus(L.Format("SettingsExported", picked.Path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            ShowStatus(L.Format("SettingsExportFailed", ItemFailure.SystemText(ex))); // Windows' own text, in the Windows language
        }
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        if (App.Window is not { } window)
            return;
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(window.AppWindow.Id);
            picker.FileTypeFilter.Add(SettingsTransfer.FileExtension);
            if (await picker.PickSingleFileAsync() is not { } picked)
                return;
            var shown = Shown();
            Show(await Task.Run(() => SettingsTransfer.Import(picked.Path, shown)));
            ShowStatus(L.Format("SettingsImported", picked.Path));
        }
        catch (SettingsImportException ex)
        {
            ShowStatus(L.Format("SettingsImportFailed", L.Format("SettingsImport" + ex.Error, ex.Detail ?? "")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            ShowStatus(L.Format("SettingsImportFailed", ItemFailure.SystemText(ex)));
        }
    }

    private void Save_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var shown = Shown();
        var settings = shown.Settings;
        try
        {
            SettingsStore.Save(settings);
            if (SettingsStore.ExplorerHandlerInstalled)
            {
                SettingsStore.ExplorerIntegration = shown.ExplorerIntegration;
                SettingsStore.DeleteIntegration = shown.DeleteIntegration;
            }
            App.SaveLanguage(shown.Language);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            App.WriteCrashLog(ex);
            args.Cancel = true;
            ShowStatus(L.Format("SettingsSaveFailed", ItemFailure.SystemText(ex)));
            return;
        }
        App.Settings = settings;
        App.Queue.QueuePerDisk = settings.QueuePerDisk;
    }
}
