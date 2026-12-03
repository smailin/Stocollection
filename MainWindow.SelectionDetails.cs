using System.IO;
using System.ComponentModel;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;

namespace GameHub;

public partial class MainWindow
{
    private DispatcherOperation? selectionDetailsUpdate;
    private CancellationTokenSource? selectionScreenshotsRequest;
    private CancellationTokenSource? selectionAchievementsRequest;
    private CancellationTokenSource? selectionTimesRequest;
    private readonly Dictionary<(string Id, string Title, string? Link), (Uri? Page, HowLongToBeatTimes? Times)> selectionTimes = new();
    private string[] selectionScreenshotUrls = [];
    private int selectionScreenshotIndex;
    private bool selectionScreenshotsEnabled;
    private bool pendingStartupSteamAccount;
    private string? explicitSelectionDetailsId;

    private void QueueSelectionDetails()
    {
        if (SelectionDetailsPanel is null || selectionDetailsUpdate?.Status == DispatcherOperationStatus.Pending)
            return;
        selectionDetailsUpdate = Dispatcher.InvokeAsync(UpdateSelectionDetails, DispatcherPriority.Background);
    }

    private void UpdateSelectionDetails()
    {
        var selected = Games.SelectedItems.Count == 1 ? Games.SelectedItem as Game : null;
        if (Games.SelectedItems.Count > 0)
            homeDetailsGameId = null;
        else if (homeDetailsGameId is not null)
            selected = catalog.FirstOrDefault(game => game.Id == homeDetailsGameId && !game.IsHidden);
        if (explicitSelectionDetailsId != selected?.Id)
            explicitSelectionDetailsId = null;
        var game = Library.IsVisible && (viewOptions.ShowSelectionDetails || explicitSelectionDetailsId is not null)
            ? selected : null;
        RestoreMultiSelectionViewport();
        var showScreenshots = game is not null && viewOptions.ShowSelectionScreenshots;
        if (ReferenceEquals(SelectionDetailsPanel.DataContext, game) && selectionScreenshotsEnabled == showScreenshots)
            return;

        var gameChanged = (SelectionDetailsPanel.DataContext as Game)?.Id != game?.Id;
        ResetSelectionScreenshots();
        selectionTimesRequest?.Cancel();
        SelectionSourceDetails.ItemsSource = null;
        SelectionSourceMedia.Content = null;
        manualLookup?.Cancel();
        GameManualSection.Visibility = Visibility.Collapsed;
        SelectionDetailsPanel.DataContext = game;
        SelectionDetailsPanel.Visibility = game is null ? Visibility.Collapsed : Visibility.Visible;
        if (gameChanged)
        {
            OverviewTab.IsChecked = true;
            SetSelectionSection(null);
        }
        loadingSelectionProgress = true;
        SelectionProgressStatus.SelectedItem = game?.Progress ?? "Alterar status";
        loadingSelectionProgress = false;
        SelectionPlaytime.Text = "Indisponível";
        SelectionAchievements.Text = "Indisponíveis";
        SelectionAchievementProgress.Visibility = Visibility.Collapsed;
        UpdateSelectionSteamActions();
        if (SteamLibrary.TryGetAppId(game, out _) && installedScan is null &&
            DateTimeOffset.UtcNow - lastInstalledScan > TimeSpan.FromSeconds(5))
            _ = RefreshInstalledSteamAsync();
        selectionScreenshotsEnabled = showScreenshots;
        if (game is not null)
        {
            _ = LoadSelectionTimesAsync(game);
            FindManual(game);
            _ = LoadSelectionMediaAsync(game, showScreenshots);
            _ = UpdateSelectionAchievementsAsync(game);
        }
    }

    private static (string Id, string Title, string? Link) TimesKey(Game game) =>
        (game.Id, game.Title, GameMetadata.Get(game, "HowLongToBeat"));

    private async void RefreshSelectionTimesClicked(object sender, RoutedEventArgs e)
    {
        if (SelectionDetailsPanel.DataContext is Game game)
            await LoadSelectionTimesAsync(game, refresh: true);
    }

    private async Task LoadSelectionTimesAsync(Game game, bool refresh = false)
    {
        var key = TimesKey(game);
        SelectionHowLongToBeatStatus.Text = "";
        if (!refresh && selectionTimes.TryGetValue(key, out var cached))
        {
            ShowSelectionTimes(cached.Times);
            RefreshSelectionTimesButton.IsEnabled = true;
            return;
        }

        selectionTimesRequest?.Cancel();
        using var request = new CancellationTokenSource();
        var token = request.Token;
        selectionTimesRequest = request;
        RefreshSelectionTimesButton.IsEnabled = false;
        if (!refresh)
            SelectionHowLongToBeatTimes.Text = "";
        try
        {
            var page = HowLongToBeat.GamePage(key.Link);
            var saved = await Task.Run(() => database.ReadHowLongToBeat(game.Id), token);
            token.ThrowIfCancellationRequested();
            if (saved is not null && (page is null || page.AbsoluteUri == saved.Page))
            {
                page = HowLongToBeat.GamePage(saved.Page);
                selectionTimes[key] = (page, saved.Times);
                ShowSelectionTimes(saved.Times);
                if (!refresh)
                    return;
            }

            SelectionHowLongToBeatStatus.Text = "Consultando estimativas…";
            if (!refresh)
                await Task.Delay(350, token);
            if (page is null)
            {
                var retry = await Task.Run(() => database.ReadProviderRetry("Wikidata"), token);
                if (retry is not null && retry > DateTimeOffset.UtcNow)
                {
                    if (!request.IsCancellationRequested)
                        SelectionHowLongToBeatStatus.Text = "Consulta temporariamente indisponível.";
                    return;
                }
                try
                {
                    page = await CommunityDetailsDownload.FindHowLongToBeatAsync(game, token);
                }
                catch (ProviderRateLimitException error)
                {
                    await Task.Run(() => database.SaveProviderRetry("Wikidata", error.RetryAt));
                    throw;
                }
            }

            var times = page is null ? null : await HowLongToBeat.ReadTimesAsync(page, token);
            token.ThrowIfCancellationRequested();
            if (page is not null && times is not null)
            {
                await Task.Run(() => database.SaveHowLongToBeat(game.Id, page, times), token);
                token.ThrowIfCancellationRequested();
                selectionTimes[key] = (page, times);
                ShowSelectionTimes(times);
                SelectionHowLongToBeatStatus.Text = refresh ? "Estimativas atualizadas." : "";
            }
            else if (selectionTimes.GetValueOrDefault(key).Times is not null)
                SelectionHowLongToBeatStatus.Text = "Consulta sem novas estimativas. Os tempos salvos foram mantidos.";
            else
            {
                selectionTimes[key] = (page, null);
                ShowSelectionTimes(null);
                SelectionHowLongToBeatStatus.Text = "";
            }
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException or
            ProviderRateLimitException or SqliteException or KeyNotFoundException or InvalidOperationException or
            System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            if (!request.IsCancellationRequested)
                SelectionHowLongToBeatStatus.Text = "Não foi possível consultar as estimativas agora.";
        }
        finally
        {
            if (selectionTimesRequest == request)
            {
                selectionTimesRequest = null;
                RefreshSelectionTimesButton.IsEnabled = true;
            }
        }
    }

    private void ShowSelectionTimes(HowLongToBeatTimes? times) =>
        SelectionHowLongToBeatTimes.Text = times is null ? "Sem estimativas confirmadas." : string.Join('\n', times.Lines);

    private void UpdateSelectionDetailsWidth() =>
        SelectionDetailsPanel.Width = Math.Clamp(Library.ActualWidth * 0.46, 350, 850);

    private void ShowSelectionSection(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FrameworkElement section })
            SetSelectionSection(section == SelectionOverview ? null : section);
    }

    private void SetSelectionSection(FrameworkElement? selected)
    {
        foreach (var section in new FrameworkElement[]
                 { SelectionOverview, SelectionMediaSection, SelectionMetadata, SelectionProgress, SelectionNotes })
            section.Visibility = selected is null || section == selected ? Visibility.Visible : Visibility.Collapsed;
        SelectionAdditionalDetails.Visibility = selected == SelectionMetadata ? Visibility.Visible : Visibility.Collapsed;
        SelectionAdditionalMedia.Visibility = selected == SelectionMediaSection ? Visibility.Visible : Visibility.Collapsed;
        SelectionDetailsScroll.ScrollToTop();
    }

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
        selectionAchievementsRequest?.Cancel();
        selectionScreenshotUrls = [];
        SelectionScreenshot.Source = null;
        SelectionScreenshotsPanel.Visibility = Visibility.Collapsed;
    }

    private bool loadingSelectionProgress;

    private void SelectionProgressChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (loadingSelectionProgress || SelectionDetailsPanel.DataContext is not Game game ||
            SelectionProgressStatus.SelectedItem is not string status || !LibraryDatabase.ProgressOptions.Contains(status) ||
            game.Progress == status)
            return;
        if (SaveGameProgress(game, status))
            RefreshLibrary();
        else
        {
            loadingSelectionProgress = true;
            SelectionProgressStatus.SelectedItem = game.Progress ?? "Alterar status";
            loadingSelectionProgress = false;
        }
    }

    private async Task LoadSelectionMediaAsync(Game game, bool showScreenshots)
    {
        using var request = new CancellationTokenSource();
        selectionScreenshotsRequest = request;
        var token = request.Token;
        try
        {
            await Task.Delay(160, token);
            var order = detailsOptions.Order;
            var data = await Task.Run(() =>
            {
                var profiles = database.ReadProfiles(game.Id);
                var urls = showScreenshots ? ReadPreviewUrls(game, order, profiles) : [];
                int? minutes = SteamLibrary.TryGetAppId(game, out var appId) ? database.ReadSteamPlaytime(appId) : null;
                var achievements = profiles.Steam?.Sections.FirstOrDefault(section => section.Title == "Conquistas")?.Text.Split('\n')[0];
                return (urls, minutes, achievements, profiles);
            }, token);
            token.ThrowIfCancellationRequested();
            ShowSelectionProfiles(game, data.profiles);
            if (data.minutes is int minutes)
                ShowSelectionPlaytime(minutes);
            if (data.achievements is { } total && SelectionAchievementProgress.Visibility != Visibility.Visible)
                SelectionAchievements.Text = total;
            selectionScreenshotUrls = data.urls;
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

    private void ShowSelectionProfiles(Game game, (StoreProfile? Steam, StoreProfile? Community, StoreProfile? Igdb) profiles)
    {
        var available = new[] { profiles.Steam, profiles.Community, profiles.Igdb }
            .Select(profile => GameMetadata.ForDisplay(profile, game)).OfType<StoreProfile>().ToArray();
        SelectionSourceDetails.ItemsSource = available.Where(profile => profile.Sections.Length > 0)
            .Select(profile => profile with { Media = [] }).ToArray();
        var media = available.SelectMany(profile => profile.Media).ToArray();
        SelectionSourceMedia.Content = media.Length > 0 ? new StoreProfile([], media) : null;
    }

    private async Task UpdateSelectionAchievementsAsync(Game game)
    {
        if (!SteamLibrary.TryGetAppId(game, out var appId))
            return;

        selectionAchievementsRequest?.Cancel();
        using var request = new CancellationTokenSource();
        selectionAchievementsRequest = request;
        var token = request.Token;
        try
        {
            await Task.Delay(250, token);
            var syncRunning = pendingStartupSteamAccount;
            var result = await Task.Run(async () =>
            {
                if (new WindowsCredentialStore().Read() is not { } saved || !ulong.TryParse(saved.UserName, out var account))
                    return null;
                var cached = database.ReadSteamAchievements(account, appId);
                if (syncRunning || database.ReadProviderRetry(SteamAccountSync.Provider) > DateTimeOffset.UtcNow ||
                    cached?.CheckedAt.AddMinutes(10) > DateTimeOffset.UtcNow)
                    return cached;
                try
                {
                    return await SteamAccountSync.RefreshAchievementsAsync(database, account, saved.Secret, appId, token);
                }
                catch (ProviderRateLimitException error)
                {
                    database.SaveProviderRetry(SteamAccountSync.Provider, error.RetryAt);
                    return cached;
                }
                catch (Exception error) when (error is HttpRequestException || error is OperationCanceledException && !token.IsCancellationRequested)
                {
                    return cached;
                }
            }, token);
            token.ThrowIfCancellationRequested();
            if (result is { Unlocked: int unlocked, Total: int total } && total > 0)
            {
                var percent = unlocked * 100.0 / total;
                SelectionAchievements.Text = $"{percent:0.#}% ({unlocked}/{total})";
                SelectionAchievementProgress.Value = percent;
                SelectionAchievementProgress.Visibility = Visibility.Visible;
            }
        }
        catch (Exception error) when (error is Win32Exception or HttpRequestException or JsonException or IOException
            or InvalidOperationException or OperationCanceledException or SqliteException or UnauthorizedAccessException)
        {
        }
        finally
        {
            if (selectionAchievementsRequest == request)
                selectionAchievementsRequest = null;
        }
    }

    private async Task RefreshSelectedAccountStatsAsync(Game game)
    {
        if (!SteamLibrary.TryGetAppId(game, out var appId))
            return;
        try
        {
            var minutes = await Task.Run(() => database.ReadSteamPlaytime(appId));
            if (!ReferenceEquals(SelectionDetailsPanel.DataContext, game))
                return;
            if (minutes.HasValue)
                ShowSelectionPlaytime(minutes.Value);
            await UpdateSelectionAchievementsAsync(game);
        }
        catch (SqliteException)
        {
        }
    }

    private void ShowSelectionPlaytime(int minutes) =>
        SelectionPlaytime.Text = minutes < 60 ? $"{minutes} min" : $"{minutes / 60}h {minutes % 60:00}min";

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
        homeDetailsGameId = null;
        Games.UnselectAll();
        UpdateSelectionDetails();
        Games.Focus();
    }
}
