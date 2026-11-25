using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NaxCopy.Core;
using L = NaxCopy.LocalizationService;

namespace NaxCopy;

/// <summary>Finished jobs from <see cref="JobHistory"/>, newest first; the list survives closing Nax-Copy.</summary>
public static class HistoryDialog
{
    private const int Shown = 200;
    private const int FailuresShown = 3;

    /// <summary>UI thread, inside <see cref="App.DialogGate"/>.</summary>
    public static async Task ShowAsync(MainWindow window)
    {
        var entries = await Task.Run(() => JobHistory.Load(Shown));
        var list = new StackPanel { Spacing = 12 };
        if (entries.Count == 0)
            list.Children.Add(new TextBlock { Text = L.Get("HistoryEmpty"), Style = Muted });
        foreach (var entry in entries)
            list.Children.Add(Describe(entry));

        var dialog = new ContentDialog
        {
            Title = L.Get("HistoryTitle"),
            Content = new ScrollViewer { Content = list, MaxHeight = 440, Padding = new Thickness(0, 0, 12, 0) },
            CloseButtonText = L.Get("DialogClose"),
            SecondaryButtonText = entries.Count > 0 ? L.Get("HistoryClear") : "",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await window.ShowDialogAsync(dialog) == ContentDialogResult.Secondary)
            await Task.Run(JobHistory.Clear);
    }

    private static Style Muted => (Style)Application.Current.Resources["MutedTextStyle"];

    private static StackPanel Describe(HistoryEntry entry)
    {
        var panel = new StackPanel { Spacing = 2, MaxWidth = 520 };
        var title = entry.Mode switch
        {
            CopyMode.Delete => L.Plural("TitleDelete", entry.SourceCount, N(entry.SourceCount), Folder(entry)),
            CopyMode.Move => L.Plural("TitleMove", entry.SourceCount, N(entry.SourceCount), entry.Destination),
            _ => L.Plural("TitleCopy", entry.SourceCount, N(entry.SourceCount), entry.Destination),
        };
        if (entry.IsRetry)
            title = L.Get("RetryPrefix") + title;
        panel.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });

        var state = entry.State switch
        {
            JobState.Completed when entry.Failed > 0 => L.Plural("StateDoneWithErrors", entry.Failed, N(entry.Failed)),
            JobState.Completed => L.Get("StateDone"),
            JobState.Cancelled => L.Get("StateCancelled"),
            _ => L.Get("StateFailed"),
        };
        var duration = TimeSpan.FromSeconds(entry.Seconds);
        var parts = new List<string> { entry.Finished.LocalDateTime.ToString("g", CultureInfo.CurrentCulture), state };
        if (entry.Mode == CopyMode.Delete)
        {
            parts.Add(L.Format("DoneDeleted", N(entry.Files)));
        }
        else
        {
            parts.Add(L.Format(entry.Mode == CopyMode.Move ? "DoneMoved" : "DoneCopied", N(entry.Files)));
            if (entry.Skipped > 0)
                parts.Add(L.Format("DoneSkipped", N(entry.Skipped)));
            if (entry.Verified > 0)
                parts.Add(L.Format("DoneVerified", N(entry.Verified)));
        }
        parts.Add(ByteFormat.Format(entry.Bytes) + ", " + (duration.TotalHours >= 1 ? $"{(int)duration.TotalHours}:{duration.Minutes:00}:{duration.Seconds:00}" : $"{duration.Minutes}:{duration.Seconds:00}"));
        panel.Children.Add(new TextBlock { Text = string.Join(" · ", parts), TextWrapping = TextWrapping.Wrap, Style = Muted });

        foreach (var failure in entry.Failures.Take(FailuresShown))
            panel.Children.Add(new TextBlock { Text = $"{failure.Message} ({failure.Source})", TextWrapping = TextWrapping.Wrap, Style = Muted });
        if (entry.Failed > FailuresShown)
            panel.Children.Add(new TextBlock { Text = L.Format("HistoryMoreFailures", N(entry.Failed - FailuresShown)), Style = Muted });
        return panel;
    }

    private static string Folder(HistoryEntry entry)
    {
        if (entry.Destination.Length > 0)
            return entry.Destination;
        if (entry.Sources.Count == 0)
            return "";
        var first = entry.Sources[0];
        if (CopyJob.IsRecycleBinPath(first))
        {
            var drives = string.Join(", ", entry.Sources.Where(CopyJob.IsRecycleBinPath)
                .Select(static item => Path.GetPathRoot(item)?.TrimEnd('\\'))
                .Where(static root => !string.IsNullOrEmpty(root))
                .Distinct(StringComparer.OrdinalIgnoreCase));
            return L.Format("FromRecycleBin", drives);
        }
        return Path.GetDirectoryName(first.TrimEnd('\\')) ?? first;
    }

    private static string N(long value) => value.ToString("N0", CultureInfo.CurrentCulture);
}