using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NaxCopy.Core;
using L = NaxCopy.LocalizationService;

namespace NaxCopy;

/// <summary>
/// The question before "Delete with Nax-Copy" or "Empty Recycle Bin with Nax-Copy" (context menu) deletes anything.
/// Explorer's Shift+Del asks itself before the copy hook hands over; these entries come straight from the menu, so
/// Nax-Copy asks. Cancel is the default button.
/// </summary>
public static class DeletePrompt
{
    private const int NamesShown = 5;

    /// <summary>UI thread, inside <see cref="App.DialogGate"/>.</summary>
    /// <param name="needsAdministrator">The delete needs administrator rights, so Windows asks next (UAC); say so.</param>
    /// <param name="emptyRecycleBin">True when emptying the Recycle Bin rather than deleting a selected path.</param>
    public static async Task<bool> AskAsync(MainWindow window, IReadOnlyList<string> paths, bool needsAdministrator = false, bool emptyRecycleBin = false)
    {
        var panel = new StackPanel { Spacing = 10, MaxWidth = 520 };
        panel.Children.Add(new TextBlock { Text = L.Get("DeleteConfirmBody"), TextWrapping = TextWrapping.Wrap });
        if (needsAdministrator)
            panel.Children.Add(new TextBlock { Text = L.Get("DeleteConfirmAdmin"), TextWrapping = TextWrapping.Wrap });
        // One folder: names, then the folder. Items from several folders: full paths, so none is hidden behind the
        // first item's folder (review 2026-10-27). Recycle Bin items display their original path when readable.
        var displayPaths = paths.Select(static p => CopyJob.IsRecycleBinPath(p) ? CopyJob.ReadRecycleBinOriginalPath(p) ?? p : p).ToList();
        var folders = displayPaths.Select(static p => Path.GetDirectoryName(p.TrimEnd('\\'))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var shown = folders.Count == 1
            ? displayPaths.Take(NamesShown).Select(static p => Path.GetFileName(p.TrimEnd('\\')))
            : displayPaths.Take(NamesShown).Select(static p => p.TrimEnd('\\'));
        var names = string.Join(Environment.NewLine, shown);
        if (displayPaths.Count > NamesShown)
            names += Environment.NewLine + L.Format("DeleteConfirmMore", displayPaths.Count - NamesShown);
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
        var countText = paths.Count.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
        var dialog = new ContentDialog
        {
            Title = L.Plural(emptyRecycleBin ? "EmptyBinConfirmTitle" : "DeleteConfirmTitle", paths.Count, countText),
            Content = panel,
            PrimaryButtonText = L.Get(emptyRecycleBin ? "EmptyBinConfirmButton" : "DeleteConfirmButton"),
            CloseButtonText = L.Get("DialogCancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        return await window.ShowDialogAsync(dialog) == ContentDialogResult.Primary;
    }
}