using Microsoft.UI.Xaml.Controls;
using NaxCopy.Core;
using L = NaxCopy.LocalizationService;

namespace NaxCopy;

public sealed partial class SettingsDialog : ContentDialog
{
    private static readonly ConflictPolicy[] Policies = [ConflictPolicy.Ask, ConflictPolicy.Overwrite, ConflictPolicy.OverwriteIfNewer, ConflictPolicy.Skip, ConflictPolicy.KeepBoth];
    private static readonly string[] Languages = ["de-DE", "en-US"];

    public SettingsDialog()
    {
        InitializeComponent();
        var settings = App.Settings;

        var installed = SettingsStore.ExplorerHandlerInstalled;
        IntegrationSwitch.IsOn = installed && SettingsStore.ExplorerIntegration;
        IntegrationSwitch.IsEnabled = installed;
        IntegrationHint.Text = L.Get(installed ? "SettingsIntegrationHint" : "SettingsIntegrationMissing");
        DeleteSwitch.IsOn = installed && SettingsStore.DeleteIntegration;
        DeleteSwitch.IsEnabled = installed;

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

    private void Save_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var settings = new AppSettings
        {
            DefaultConflict = Policies[Math.Max(0, ConflictBox.SelectedIndex)],
            Verify = VerifySwitch.IsOn,
            QueuePerDisk = QueueSwitch.IsOn,
            CloseWhenDone = CloseSwitch.IsOn,
        };
        try
        {
            SettingsStore.Save(settings);
            if (SettingsStore.ExplorerHandlerInstalled)
            {
                SettingsStore.ExplorerIntegration = IntegrationSwitch.IsOn;
                SettingsStore.DeleteIntegration = DeleteSwitch.IsOn;
            }
            App.SaveLanguage(Languages[Math.Max(0, LanguageBox.SelectedIndex)]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            App.WriteCrashLog(ex);
        }
        App.Settings = settings;
        App.Queue.QueuePerDisk = settings.QueuePerDisk;
    }
}
