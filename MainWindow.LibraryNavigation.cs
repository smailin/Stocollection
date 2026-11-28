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

    private sealed record NavigationRow(string Label, string Icon, int Count, string Key, bool Active);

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
            .Select(group => new NavigationRow(group.Key, PlatformMark(group.Key), group.Count(), $"platform:{group.Key}",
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

    private static string PlatformMark(string platform) => platform switch
    {
        "Steam" => "◉",
        "Nintendo Switch" => "▥",
        "GOG" => "▣",
        _ when platform.StartsWith("PlayStation", StringComparison.OrdinalIgnoreCase) => "△",
        _ => "▦"
    };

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

    private void OpenListsNavigation(object sender, RoutedEventArgs e)
    {
        if (!ShowLibraryFromHeader())
            return;
        if (LibrarySidebar.IsVisible)
        {
            ListsHeading.BringIntoView();
            NewListButton.Focus();
        }
        else
            NewGameList(sender, e);
    }

    private void OpenProgressNavigation(object sender, RoutedEventArgs e)
    {
        if (!ShowLibraryFromHeader())
            return;
        ProgressMenu.IsExpanded = true;
        if (!SidebarFiltersPopup.IsOpen)
            OpenSidebarFilters(sender, e);
    }

    private void OpenIntegrationsNavigation(object sender, RoutedEventArgs e)
    {
        if (ShowLibraryFromHeader())
            OpenLibraryMenu(sender, e);
    }

    private bool ShowLibraryFromHeader()
    {
        if (loadingLibrary || EditorHost.Content is not null)
            return false;
        return Library.IsVisible;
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
