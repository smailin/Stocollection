using System.IO;
using System.Windows;
using Microsoft.Data.Sqlite;

namespace GameHub;

public partial class MainWindow
{
    private int homeRefresh;
    private string? homeDetailsGameId;

    private sealed record HomeStatistic(string Label, int Value);
    private sealed record HomeRecentGame(Game Game, DateTimeOffset PlayedAt)
    {
        public DateTimeOffset LocalPlayedAt => PlayedAt.ToLocalTime();
    }

    private void OpenHomeClicked(object sender, RoutedEventArgs e)
    {
        LibraryMenu.IsOpen = false;
        if (loadingLibrary || EditorHost.Content is not null)
            return;

        homeDetailsGameId = null;
        Library.Visibility = Visibility.Collapsed;
        HomePage.Visibility = Visibility.Visible;
        UpdateSelectionDetails();
        RefreshHome();
    }

    private void OpenLibraryPageClicked(object sender, RoutedEventArgs e) => ShowLibraryPage();

    private void ShowLibraryPage()
    {
        LibraryMenu.IsOpen = false;
        if (loadingLibrary || EditorHost.Content is not null)
            return;

        HomePage.Visibility = Visibility.Collapsed;
        Library.Visibility = Visibility.Visible;
        QueueSelectionDetails();
    }

    private void OpenHomeGameClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: HomeRecentGame recent } ||
            catalog.FirstOrDefault(game => game.Id == recent.Game.Id && !game.IsHidden) is not { } game)
            return;

        ShowLibraryPage();
        OpenGame(game);
    }

    private async void RefreshHome()
    {
        if (HomePage.Visibility != Visibility.Visible || loadingLibrary)
            return;

        var refresh = ++homeRefresh;
        var visible = catalog.Where(game => !game.IsHidden).ToArray();
        HomeStatistics.ItemsSource = new HomeStatistic[]
        {
            new("Jogos na biblioteca", visible.Length),
            new("Favoritos", visible.Count(game => game.IsFavorite)),
            new("Jogando", visible.Count(game => game.Progress == "Jogando")),
            new("Zerados", visible.Count(game => game.Progress == "Zerado"))
        };

        try
        {
            var recent = await Task.Run(database.ReadRecentlyPlayed);
            if (refresh != homeRefresh || HomePage.Visibility != Visibility.Visible)
                return;

            var games = visible.ToDictionary(game => game.Id);
            var cards = recent.Where(item => games.ContainsKey(item.Id))
                .Select(item => new HomeRecentGame(games[item.Id], item.PlayedAt)).ToArray();
            HomeRecentGames.ItemsSource = cards;
            HomeRecentStatus.Text = "Os jogos jogados pela Steam ou iniciados no Stocollection aparecem aqui.";
            HomeRecentStatus.Visibility = cards.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            if (refresh == homeRefresh && HomePage.Visibility == Visibility.Visible)
            {
                HomeRecentStatus.Text = "Não foi possível carregar os jogos recentes.";
                HomeRecentStatus.Visibility = Visibility.Visible;
            }
        }
    }

    private async Task RecordGameLaunchAsync(Game game)
    {
        var time = DateTimeOffset.UtcNow;
        try
        {
            await Task.Run(() => database.RecordGamePlayed(game.Id, time));
            RefreshHome();
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            AddNotification("Jogos recentes", "Não foi possível registrar a abertura do jogo.");
        }
    }
}
