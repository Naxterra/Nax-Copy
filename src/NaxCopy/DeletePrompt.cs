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
    /// <param name="precomputedPreview">Optional preview already built off the UI thread via <see cref="CopyJob.BuildDeletePreview"/>.</param>
    public static async Task<bool> AskAsync(
        MainWindow window,
        IReadOnlyList<string> paths,
        bool needsAdministrator = false,
        bool emptyRecycleBin = false,
        (IReadOnlyList<string> Lines, string? CommonFolder)? precomputedPreview = null)
    {
        // Build preview off the UI thread so reading Recycle Bin $I records never stalls rendering.
        var (lines, commonFolder) = precomputedPreview ?? await Task.Run(() => CopyJob.BuildDeletePreview(paths, NamesShown));
        var panel = new StackPanel { Spacing = 10, MaxWidth = 520 };
        panel.Children.Add(new TextBlock { Text = L.Get("DeleteConfirmBody"), TextWrapping = TextWrapping.Wrap });
        if (needsAdministrator)
            panel.Children.Add(new TextBlock { Text = L.Get("DeleteConfirmAdmin"), TextWrapping = TextWrapping.Wrap });
        var names = string.Join(Environment.NewLine, lines);
        if (paths.Count > lines.Count)
            names += Environment.NewLine + L.Format("DeleteConfirmMore", paths.Count - lines.Count);
        panel.Children.Add(new TextBlock { Text = names, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Style = (Style)Application.Current.Resources["MutedTextStyle"] });
        if (commonFolder is not null)
        {
            panel.Children.Add(new TextBlock
            {
                Text = commonFolder,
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