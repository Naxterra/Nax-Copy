using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using L = NaxCopy.LocalizationService;

namespace NaxCopy;

/// <summary>
/// The question before "Delete with Nax-Copy" (context menu) deletes anything. Explorer's Shift+Del asks itself before
/// the copy hook hands over; this entry comes straight from the menu, so Nax-Copy asks. Cancel is the default button.
/// </summary>
public static class DeletePrompt
{
    private const int NamesShown = 5;

    /// <summary>UI thread, inside <see cref="App.DialogGate"/>.</summary>
    public static async Task<bool> AskAsync(MainWindow window, IReadOnlyList<string> paths)
    {
        var panel = new StackPanel { Spacing = 10, MaxWidth = 520 };
        panel.Children.Add(new TextBlock { Text = L.Get("DeleteConfirmBody"), TextWrapping = TextWrapping.Wrap });
        var names = string.Join(Environment.NewLine, paths.Take(NamesShown).Select(static p => Path.GetFileName(p.TrimEnd('\\'))));
        if (paths.Count > NamesShown)
            names += Environment.NewLine + L.Format("DeleteConfirmMore", paths.Count - NamesShown);
        panel.Children.Add(new TextBlock { Text = names, TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["MutedTextStyle"] });
        panel.Children.Add(new TextBlock
        {
            Text = Path.GetDirectoryName(paths[0].TrimEnd('\\')),
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["MutedTextStyle"],
        });
        var dialog = new ContentDialog
        {
            Title = L.Plural("DeleteConfirmTitle", paths.Count, paths.Count.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)),
            Content = panel,
            PrimaryButtonText = L.Get("DeleteConfirmButton"),
            CloseButtonText = L.Get("DialogCancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        return await window.ShowDialogAsync(dialog) == ContentDialogResult.Primary;
    }
}