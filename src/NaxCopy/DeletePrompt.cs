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
    /// <param name="needsAdministrator">The delete needs administrator rights, so Windows asks next (UAC); say so.</param>
    public static async Task<bool> AskAsync(MainWindow window, IReadOnlyList<string> paths, bool needsAdministrator = false)
    {
        var panel = new StackPanel { Spacing = 10, MaxWidth = 520 };
        panel.Children.Add(new TextBlock { Text = L.Get("DeleteConfirmBody"), TextWrapping = TextWrapping.Wrap });
        if (needsAdministrator)
            panel.Children.Add(new TextBlock { Text = L.Get("DeleteConfirmAdmin"), TextWrapping = TextWrapping.Wrap });
        // One folder: names, then the folder. Items from several folders: full paths, so none is hidden behind the
        // first item's folder (review 2026-10-27).
        var folders = paths.Select(static p => Path.GetDirectoryName(p.TrimEnd('\\'))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var shown = folders.Count == 1
            ? paths.Take(NamesShown).Select(static p => Path.GetFileName(p.TrimEnd('\\')))
            : paths.Take(NamesShown).Select(static p => p.TrimEnd('\\'));
        var names = string.Join(Environment.NewLine, shown);
        if (paths.Count > NamesShown)
            names += Environment.NewLine + L.Format("DeleteConfirmMore", paths.Count - NamesShown);
        panel.Children.Add(new TextBlock { Text = names, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Style = (Style)Application.Current.Resources["MutedTextStyle"] });
        if (folders.Count == 1)
        {
            panel.Children.Add(new TextBlock
            {
                Text = folders[0],
                TextWrapping = TextWrapping.Wrap,
                Style = (Style)Application.Current.Resources["MutedTextStyle"],
            });
        }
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