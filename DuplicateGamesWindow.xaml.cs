using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;

namespace GameHub;

public partial class DuplicateGamesWindow : Window
{
    private readonly LibraryDatabase database;
    private Entry[] entries = [];
    private HashSet<string> repeated = new(StringComparer.CurrentCultureIgnoreCase);
    internal bool Changed { get; private set; }

    internal DuplicateGamesWindow(LibraryDatabase database, Game[] games)
    {
        this.database = database;
        InitializeComponent();
        ShowGames(games);
        LoadSaved();
        Loaded += (_, _) => Search.Focus();
    }

    private void ShowGames(Game[] games)
    {
        entries = games.OrderBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase).Select(game => new Entry(game)).ToArray();
        repeated = entries.GroupBy(entry => entry.MatchTitle, StringComparer.CurrentCultureIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        FilterChanged(this, new RoutedEventArgs());
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (Games is null)
            return;
        var query = Search.Text.Trim();
        Games.ItemsSource = entries.Where(entry => (OnlyMatches.IsChecked != true || repeated.Contains(entry.MatchTitle)) &&
            (entry.Label.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
             entry.Origin.Contains(query, StringComparison.CurrentCultureIgnoreCase))).ToArray();
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Primary is null || Merge is null)
            return;
        if (sender == Games)
        {
            var previous = Primary.SelectedItem;
            var chosen = Games.SelectedItems.Cast<Entry>().ToArray();
            Primary.ItemsSource = chosen;
            Primary.SelectedItem = chosen.Contains(previous) ? previous : null;
        }
        Merge.IsEnabled = Games.SelectedItems.Count > 1 && Primary.SelectedItem is Entry;
    }

    private void LoadSaved()
    {
        try
        {
            Saved.ItemsSource = database.ReadDuplicateGroups();
            Saved.SelectedIndex = -1;
        }
        catch (SqliteException)
        {
            Feedback.Text = "Não foi possível carregar as mesclagens salvas.";
        }
    }

    private void MergeClicked(object sender, RoutedEventArgs e)
    {
        if (Primary.SelectedItem is not Entry primary)
            return;
        var duplicates = Games.SelectedItems.Cast<Entry>().Where(entry => entry != primary).ToArray();
        if (duplicates.Length == 0)
            return;

        if (ContainsDifferentDiscs(new[] { primary.Game }.Concat(duplicates.Select(entry => entry.Game))))
        {
            Feedback.Text = "A seleção contém discos diferentes do mesmo jogo. Esses discos precisam de uma mesclagem multidisco.";
            return;
        }

        if (!ConfirmationDialog.Ask(this, "Mesclar jogos duplicados",
            $"Manter \"{primary.Label}\" na biblioteca e agrupar {duplicates.Length} ficha(s) com ela?", "Mesclar", "Cancelar"))
            return;

        Apply(() => database.MergeDuplicates(primary.Game.Id, duplicates.Select(entry => entry.Game.Id)),
            $"Mesclagem salva. {primary.Game.Title} é a ficha principal.");
    }

    private void UndoClicked(object sender, RoutedEventArgs e)
    {
        if (Saved.SelectedItem is not DuplicateGroup group)
            return;
        Apply(() => database.UndoDuplicateMerge(group.PrimaryId), "Mesclagem desfeita. As fichas voltaram à biblioteca.");
    }

    private void Apply(Action change, string message)
    {
        try
        {
            change();
            Changed = true;
            ShowGames(database.Load());
            LoadSaved();
            Feedback.Text = message;
        }
        catch (InvalidOperationException)
        {
            Feedback.Text = "Uma das fichas já pertence a outra mesclagem. Desfaça essa mesclagem antes de continuar.";
        }
        catch (SqliteException)
        {
            Feedback.Text = "Não foi possível concluir a operação no catálogo.";
        }
    }

    internal static bool ContainsDifferentDiscs(IEnumerable<Game> games) =>
        games.Select(game => new Entry(game)).Where(entry => entry.Disc is not null)
            .GroupBy(entry => entry.MatchTitle, StringComparer.CurrentCultureIgnoreCase)
            .Any(group => group.Select(entry => entry.Disc).Distinct().Count() > 1);

    private sealed record Entry(Game Game)
    {
        public string Label => $"{Game.Title} · {Game.Platform}";
        public string Origin => GameMetadata.Get(Game, "RomPath") ?? Game.Source ?? "Local";
        public string MatchTitle => GameListEditorWindow.SuggestTitle(Game.Title);
        public string? Disc => Game.Source is "emulator" or "emulation" ?
            EmulatorProfile.DiscNumber(Path.GetFileNameWithoutExtension(GameMetadata.Get(Game, "RomPath")) ?? Game.Title) : null;
    }
}
