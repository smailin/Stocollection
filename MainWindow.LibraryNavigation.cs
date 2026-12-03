using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;

namespace GameHub;

internal sealed record GameList(string Name, string[] GameIds);
internal sealed record LibraryNavigationState(string[] Recent, GameList[] Lists)
{
    public static LibraryNavigationState Empty => new([], [new("Quero terminar", []), new("Favoritos da infância", [])]);
}

public partial class MainWindow
{
    private LibraryNavigationState libraryNavigation = LibraryNavigationState.Empty;
    private string? navigationFilter;
    private bool showAllPlatforms;

    private sealed record NavigationRow(string Label, string Icon, int Count, string Key, bool Active)
    {
        public string? Brand => Key switch
        {
            "platform:Steam" => "Steam",
            "platform:GOG" => "Gog",
            "platform:Nintendo Switch" => "Switch",
            "platform:Nintendo Switch 2" or "platform:Switch 2" => "Switch2",
            _ when Key.StartsWith("platform:PlayStation", StringComparison.OrdinalIgnoreCase) => "PlayStation",
            _ => null
        };

        public string IconColor => Key switch
        {
            "all" => "#75BDFF",
            "favorites" => "#FF8EAE",
            "recent" => "#FFD078",
            "platform:GOG" => "#C6A0FF",
            "platform:Steam" => "#76D3F7",
            "platform:Nintendo Switch" or "platform:Nintendo Switch 2" or "platform:Switch 2" => "#FF9299",
            _ when Key.StartsWith("platform:PlayStation", StringComparison.OrdinalIgnoreCase) => "#8DAEFF",
            _ when Key.StartsWith("platform:Xbox", StringComparison.OrdinalIgnoreCase) => "#9DD98F",
            _ when Key.StartsWith("platform:", StringComparison.Ordinal) => "#8ADDD5",
            "status:Quero jogar" => "#FFD078",
            "status:Testado" => "#8ADDD5",
            "status:Zerado" => "#8AE0A1",
            "status:Jogando" => "#75BDFF",
            _ => "#C6A0FF"
        };
    }

    private void UpdateSidebarNavigation()
    {
        var visible = catalog.Where(game => !game.IsHidden).ToArray();
        var ids = visible.Select(game => game.Id).ToHashSet(StringComparer.Ordinal);
        var platform = PlatformFilters.SelectedItems.Count == 1 ? PlatformFilters.SelectedItem as string : null;
        var progress = ProgressFilters.SelectedItems.Count == 1 ? ProgressFilters.SelectedItems[0] as string : null;
        var recent = libraryNavigation.Recent.Count(ids.Contains);
        LibraryNavigationRows.ItemsSource = new NavigationRow[]
        {
            new("Todos os jogos", "▦", visible.Length, "all", navigationFilter is null && !HasLibraryFilters()),
            new("Favoritos", "♡", visible.Count(game => game.IsFavorite), "favorites", FavoritesOnly.IsChecked == true),
            new("Recentes", "◷", recent, "recent", navigationFilter == "recent")
        };
        var groups = visible.GroupBy(game => game.Platform, StringComparer.Ordinal).OrderBy(group => group.Key).ToArray();
        PlatformNavigationRows.ItemsSource = groups.Take(showAllPlatforms ? groups.Length : 7)
            .Select(group => new NavigationRow(group.Key, "▦", group.Count(), $"platform:{group.Key}",
                platform == group.Key)).ToArray();
        TogglePlatformsButton.Visibility = groups.Length > 7 ? Visibility.Visible : Visibility.Collapsed;
        TogglePlatformsButton.Content = showAllPlatforms ? "⌃  Ver menos" : "⌄  Ver todas...";
        ListNavigationRows.ItemsSource = new NavigationRow[]
        {
            new("Backlog", "▤", visible.Count(game => game.Progress == "Quero jogar"), "status:Quero jogar", progress == "Quero jogar"),
            new("Testados", "◈", visible.Count(game => game.Progress == LibraryDatabase.TestedProgress),
                $"status:{LibraryDatabase.TestedProgress}", progress == LibraryDatabase.TestedProgress),
            new("Zerados", "✓", visible.Count(game => game.Progress == "Zerado"), "status:Zerado", progress == "Zerado"),
            new("Jogando agora", "▷", visible.Count(game => game.Progress == "Jogando"), "status:Jogando", progress == "Jogando")
        }.Concat(libraryNavigation.Lists.Select(list => new NavigationRow(list.Name, "☆", list.GameIds.Count(ids.Contains),
            $"list:{list.Name}", navigationFilter == $"list:{list.Name}"))).ToArray();
    }

    private IEnumerable<Game> OrderByPlaylists(IEnumerable<Game> games)
    {
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < libraryNavigation.Lists.Length; index++)
            foreach (var id in libraryNavigation.Lists[index].GameIds)
                ranks.TryAdd(id, index);

        return GameCatalog.Order(games, LibrarySort.Title)
            .OrderBy(game => ranks.GetValueOrDefault(game.Id, int.MaxValue));
    }

    private bool HasLibraryFilters() => PlatformFilters.SelectedItems.Count > 0 || ProgressFilters.SelectedItems.Count > 0 ||
        FavoritesOnly.IsChecked == true || HiddenOnly.IsChecked == true || InstalledOnly.IsChecked == true;

    private bool SaveLibraryNavigation(LibraryNavigationState updated)
    {
        try
        {
            database.SaveLibraryNavigation(updated);
            libraryNavigation = updated;
            return true;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    private void RememberGame(Game game)
    {
        if (libraryNavigation.Recent.FirstOrDefault() == game.Id)
            return;
        if (SaveLibraryNavigation(libraryNavigation with
            { Recent = libraryNavigation.Recent.Prepend(game.Id).Distinct().Take(50).ToArray() }))
            UpdateSidebarNavigation();
    }

    private void AddGameListMenu(ContextMenu menu, IReadOnlyCollection<Game> games)
    {
        if (libraryNavigation.Lists.Length == 0)
            return;
        var style = (Style)FindResource("GameContextMenuItem");
        var selectedIds = games.Select(game => game.Id).ToHashSet(StringComparer.Ordinal);
        var lists = new MenuItem { Header = "Listas de reprodução", Tag = "GameLists", Style = style };
        foreach (var list in libraryNavigation.Lists)
        {
            var members = list.GameIds.ToHashSet(StringComparer.Ordinal);
            var allInList = selectedIds.IsSubsetOf(members);
            var item = new MenuItem
            {
                Header = games.Count == 1 ? list.Name : $"{(allInList ? "Remover de" : "Adicionar a")} {list.Name}",
                IsCheckable = games.Count == 1,
                IsChecked = games.Count == 1 && allInList,
                Style = style
            };
            item.Click += (_, _) =>
            {
                var ids = allInList ? list.GameIds.Where(id => !selectedIds.Contains(id)).ToArray() :
                    list.GameIds.Union(selectedIds, StringComparer.Ordinal).ToArray();
                var updated = libraryNavigation.Lists.Select(entry => entry.Name == list.Name ? entry with { GameIds = ids } : entry)
                    .ToArray();
                if (SaveLibraryNavigation(libraryNavigation with { Lists = updated }))
                    RefreshLibrary();
                else
                    MessageBox.Show(this, "Não foi possível salvar a lista de jogos.", Title);
            };
            lists.Items.Add(item);
        }
        menu.Items.Add(lists);
    }

    private void NewGameList(object sender, RoutedEventArgs e)
    {
        var dialog = new Window { Owner = this, Title = "Nova lista", Width = 370, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false, Background = Background, Foreground = Foreground };
        var form = new StackPanel { Margin = new Thickness(18) };
        var input = new TextBox { MaxLength = 60 };
        var feedback = new TextBlock { Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
        var save = new Button { Content = "Criar lista", IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0) };
        save.Click += (_, _) =>
        {
            var name = input.Text.Trim();
            if (name.Length == 0 || libraryNavigation.Lists.Any(list => list.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase)))
            {
                feedback.Text = "Informe um nome único para a lista.";
                return;
            }
            if (SaveLibraryNavigation(libraryNavigation with { Lists = libraryNavigation.Lists.Append(new(name, [])).ToArray() }))
                dialog.DialogResult = true;
            else
                feedback.Text = "Não foi possível salvar a lista.";
        };
        form.Children.Add(new Label { Content = "Nome da lista", Target = input });
        form.Children.Add(input);
        form.Children.Add(feedback);
        form.Children.Add(save);
        dialog.Content = form;
        dialog.Loaded += (_, _) => input.Focus();
        if (dialog.ShowDialog() == true)
            ApplyLibraryShortcut($"list:{input.Text.Trim()}");
    }

    private void ToggleAllPlatforms(object sender, RoutedEventArgs e)
    {
        showAllPlatforms = !showAllPlatforms;
        UpdateSidebarNavigation();
    }

    private async void OpenIntegrationsNavigation(object sender, RoutedEventArgs e)
    {
        if (!loadingLibrary && OptionsButton.IsEnabled)
            await OpenOptionsAsync(showIntegrations: true);
    }

    private void MinimizeApp(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void CloseApp(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void ToggleAppMaximized(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(this);
        else
            SystemCommands.MaximizeWindow(this);
    }

}
