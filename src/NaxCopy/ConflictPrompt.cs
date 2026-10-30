using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NaxCopy.Core;
using L = NaxCopy.LocalizationService;

namespace NaxCopy;

/// <summary>The conflict question for <see cref="CopyJob.ConflictResolver"/>: asked from a worker thread, answered on the UI thread.</summary>
public static class ConflictPrompt
{
    public static Task<ConflictResolution> AskAsync(ConflictInfo conflict, CancellationToken cancellationToken)
    {
        var answer = new TaskCompletionSource<ConflictResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
        ContentDialog? open = null;
        var registration = cancellationToken.Register(() =>
        {
            answer.TrySetResult(new ConflictResolution(ConflictAction.Skip, false));
            App.Dispatcher.TryEnqueue(() => open?.Hide());
        });

        App.Dispatcher.TryEnqueue(async () =>
        {
            await App.DialogGate.WaitAsync();
            try
            {
                if (answer.Task.IsCompleted || App.Window is null)
                    return;
                App.Window.ShowAndActivate();
                var applyToAll = new CheckBox { Content = L.Get("ConflictApplyToAll") };
                // A fourth answer next to the dialog's three buttons: replace only what changed, for the whole job.
                var onlyChanged = false;
                var onlyChangedButton = new Button { Content = L.Get("ConflictOnlyChanged"), HorizontalAlignment = HorizontalAlignment.Stretch };
                onlyChangedButton.Click += (_, _) =>
                {
                    onlyChanged = true;
                    open?.Hide();
                };
                open = new ContentDialog
                {
                    Title = L.Get("ConflictTitle"),
                    Content = BuildContent(conflict, applyToAll, onlyChangedButton),
                    PrimaryButtonText = L.Get("ConflictReplace"),
                    SecondaryButtonText = L.Get("ConflictKeepBoth"),
                    CloseButtonText = L.Get("ConflictSkip"),
                    // Skip, not Replace: the question comes to the front by itself, and an Enter typed for another
                    // program must never replace a file (review 2026-10-28).
                    DefaultButton = ContentDialogButton.Close,
                };
                var result = await App.Window.ShowDialogAsync(open);
                if (onlyChanged)
                {
                    answer.TrySetResult(new ConflictResolution(ConflictAction.OverwriteIfChanged, ApplyToAll: true));
                    return;
                }
                var action = result switch
                {
                    ContentDialogResult.Primary => ConflictAction.Overwrite,
                    ContentDialogResult.Secondary => ConflictAction.KeepBoth,
                    _ => ConflictAction.Skip,
                };
                answer.TrySetResult(new ConflictResolution(action, applyToAll.IsChecked == true));
            }
            catch (Exception ex)
            {
                App.WriteCrashLog(ex);
                answer.TrySetResult(new ConflictResolution(ConflictAction.Skip, false));
            }
            finally
            {
                open = null;
                App.DialogGate.Release();
            }
        });

        return answer.Task.ContinueWith(task =>
        {
            registration.Dispose();
            return task.Result;
        }, TaskScheduler.Default);
    }

    private static StackPanel BuildContent(ConflictInfo conflict, CheckBox applyToAll, Button onlyChanged)
    {
        var sourceNewer = conflict.SourceModifiedUtc > conflict.TargetModifiedUtc;
        var grid = new Grid { ColumnSpacing = 16, RowSpacing = 4 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        AddRow(grid, 0, L.Get("ConflictSource"), conflict.SourceSize, conflict.SourceModifiedUtc, sourceNewer);
        AddRow(grid, 1, L.Get("ConflictTarget"), conflict.TargetSize, conflict.TargetModifiedUtc, !sourceNewer && conflict.TargetModifiedUtc != conflict.SourceModifiedUtc);

        var panel = new StackPanel { Spacing = 10, MaxWidth = 520 };
        panel.Children.Add(new TextBlock { Text = L.Format("ConflictBody", Path.GetFileName(conflict.Target)), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(grid);
        panel.Children.Add(new TextBlock
        {
            Text = Path.GetDirectoryName(conflict.Target),
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["MutedTextStyle"],
        });
        panel.Children.Add(applyToAll);
        panel.Children.Add(onlyChanged);
        panel.Children.Add(new TextBlock
        {
            Text = L.Get("ConflictOnlyChangedHint"),
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["MutedTextStyle"],
        });
        return panel;
    }

    private static void AddRow(Grid grid, int row, string label, long size, DateTime modifiedUtc, bool newer)
    {
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var cells = new[]
        {
            new TextBlock { Text = label },
            new TextBlock { Text = ByteFormat.Format(size), HorizontalTextAlignment = TextAlignment.Right },
            new TextBlock
            {
                Text = modifiedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) + (newer ? "  " + L.Get("ConflictNewer") : ""),
                FontWeight = newer ? FontWeights.SemiBold : FontWeights.Normal,
            },
        };
        for (var column = 0; column < cells.Length; column++)
        {
            Grid.SetRow(cells[column], row);
            Grid.SetColumn(cells[column], column);
            grid.Children.Add(cells[column]);
        }
    }
}
