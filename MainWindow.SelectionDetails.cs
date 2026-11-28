using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;

namespace GameHub;

public partial class MainWindow
{
    private DispatcherOperation? selectionDetailsUpdate;
    private CancellationTokenSource? selectionScreenshotsRequest;
    private string[] selectionScreenshotUrls = [];
    private int selectionScreenshotIndex;
    private bool selectionScreenshotsEnabled;

    private void QueueSelectionDetails()
    {
        if (SelectionDetailsPanel is null || selectionDetailsUpdate?.Status == DispatcherOperationStatus.Pending)
            return;
        selectionDetailsUpdate = Dispatcher.InvokeAsync(UpdateSelectionDetails, DispatcherPriority.Background);
    }

    private void UpdateSelectionDetails()
    {
        var game = viewOptions.ShowSelectionDetails && Library.IsVisible && Games.SelectedItems.Count == 1
            ? Games.SelectedItem as Game : null;
        var showScreenshots = game is not null && viewOptions.ShowSelectionScreenshots;
        if (ReferenceEquals(SelectionDetailsPanel.DataContext, game) && selectionScreenshotsEnabled == showScreenshots)
            return;

        ResetSelectionScreenshots();
        SelectionDetailsPanel.DataContext = game;
        SelectionDetailsPanel.Visibility = game is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateSelectionSteamActions();
        if (SteamLibrary.TryGetAppId(game, out _) && installedScan is null &&
            DateTimeOffset.UtcNow - lastInstalledScan > TimeSpan.FromSeconds(5))
            _ = RefreshInstalledSteamAsync();
        selectionScreenshotsEnabled = showScreenshots;
        if (showScreenshots && game is not null)
            _ = LoadSelectionScreenshotsAsync(game);
    }

    private void UpdateSelectionDetailsWidth() =>
        SelectionDetailsPanel.Width = Math.Clamp(Library.ActualWidth * 0.30, 280, 520);

    private void UpdateSelectionSteamActions()
    {
        var game = SelectionDetailsPanel.DataContext as Game;
        var steam = SteamLibrary.TryGetAppId(game, out _);
        var installed = steam && IsInstalled(game);
        SelectionPlaySteamButton.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
        SelectionInstallSteamButton.Visibility = steam && !installed && installedScan is null && installedSteam is not null
            ? Visibility.Visible : Visibility.Collapsed;
        SelectionPlaySteamButton.IsEnabled = !launchingSteam;
        SelectionInstallSteamButton.IsEnabled = !launchingSteam;
    }

    private void ResetSelectionScreenshots()
    {
        selectionScreenshotsRequest?.Cancel();
        selectionScreenshotUrls = [];
        SelectionScreenshot.Source = null;
        SelectionScreenshotsPanel.Visibility = Visibility.Collapsed;
    }

    private async Task LoadSelectionScreenshotsAsync(Game game)
    {
        using var request = new CancellationTokenSource();
        selectionScreenshotsRequest = request;
        var token = request.Token;
        try
        {
            await Task.Delay(160, token);
            var order = detailsOptions.Order;
            var urls = await Task.Run(() => ReadPreviewUrls(game, order), token);
            token.ThrowIfCancellationRequested();
            selectionScreenshotUrls = urls;
            selectionScreenshotIndex = -1;
            await ShowSelectionScreenshotAsync(1, token);
        }
        catch (Exception error) when (error is OperationCanceledException or SqliteException
            or JsonException or IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            if (selectionScreenshotsRequest == request)
                selectionScreenshotsRequest = null;
        }
    }

    private async Task ShowSelectionScreenshotAsync(int direction, CancellationToken token)
    {
        var urls = selectionScreenshotUrls;
        var index = selectionScreenshotIndex;
        for (var attempt = 0; attempt < urls.Length; attempt++)
        {
            index = (index + direction + urls.Length) % urls.Length;
            var image = await LoadPreviewFrameAsync(urls[index], token);
            token.ThrowIfCancellationRequested();
            if (image is null)
                continue;

            selectionScreenshotIndex = index;
            SelectionScreenshot.Source = image;
            SelectionScreenshotActions.Visibility = urls.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            SelectionScreenshotsPanel.Visibility = Visibility.Visible;
            break;
        }
    }

    private async void PreviousSelectionScreenshot(object sender, RoutedEventArgs e) => await ChangeSelectionScreenshotAsync(-1);

    private async void NextSelectionScreenshot(object sender, RoutedEventArgs e) => await ChangeSelectionScreenshotAsync(1);

    private async Task ChangeSelectionScreenshotAsync(int direction)
    {
        if (selectionScreenshotsRequest is not null)
            return;

        using var request = new CancellationTokenSource();
        selectionScreenshotsRequest = request;
        try
        {
            await ShowSelectionScreenshotAsync(direction, request.Token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (selectionScreenshotsRequest == request)
                selectionScreenshotsRequest = null;
        }
    }

    private void ClearGameSelection(object sender, RoutedEventArgs e)
    {
        Games.UnselectAll();
        UpdateSelectionDetails();
        Games.Focus();
    }
}
