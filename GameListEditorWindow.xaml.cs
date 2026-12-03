using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Data.Sqlite;

namespace GameHub;

public partial class GameListEditorWindow : Window
{
    private readonly LibraryDatabase database;
    private readonly ICollectionView view;
    private readonly HashSet<TitleRow> edits = [];
    private readonly HashSet<string> savedIds = new(StringComparer.Ordinal);
    internal IReadOnlySet<string> SavedIds => savedIds;

    internal GameListEditorWindow(LibraryDatabase database, IEnumerable<Game> games)
    {
        this.database = database;
        InitializeComponent();
        var items = games.OrderBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase).Select(game => new TitleRow(game)).ToArray();
        foreach (var row in items)
            row.PropertyChanged += RowChanged;

        view = CollectionViewSource.GetDefaultView(items);
        view.Filter = MatchesFilter;
        Rows.ItemsSource = view;
        ApplySuggestions.IsEnabled = items.Any(row => row.CanApplySuggestion);
        Loaded += (_, _) => Search.Focus();
        Closing += (_, args) =>
        {
            if (edits.Count > 0)
                args.Cancel = !ConfirmationDialog.Ask(this, "Sair da edição de títulos",
                    "Descartar as alterações que ainda não foram salvas?", "Descartar", "Continuar editando");
        };
    }

    private bool MatchesFilter(object item)
    {
        var row = (TitleRow)item;
        var term = Search.Text.Trim();
        return (SuggestionsOnly.IsChecked != true || row.HasSuggestion) &&
            (row.OriginalTitle.Contains(term, StringComparison.CurrentCultureIgnoreCase) ||
             row.Title.Contains(term, StringComparison.CurrentCultureIgnoreCase) ||
             row.Platform.Contains(term, StringComparison.CurrentCultureIgnoreCase));
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (view is null)
            return;
        view.Refresh();
        UpdateSuggestionsButton();
    }

    private void UpdateSuggestionsButton() =>
        ApplySuggestions.IsEnabled = view.Cast<TitleRow>().Any(row => row.CanApplySuggestion);

    private void RowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not TitleRow row || e.PropertyName != nameof(TitleRow.Title))
            return;
        if (row.Changed)
            edits.Add(row);
        else
            edits.Remove(row);
        SaveTitles.IsEnabled = edits.Count > 0;
    }

    private void ApplySuggestion(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TitleRow row } && row.CanApplySuggestion)
        {
            row.Title = row.SuggestedTitle;
            UpdateSuggestionsButton();
        }
    }

    private void ApplyAllSuggestions(object sender, RoutedEventArgs e)
    {
        var suggestions = view.Cast<TitleRow>().Where(row => row.CanApplySuggestion && !row.Changed).ToArray();
        foreach (var row in suggestions)
            row.Title = row.SuggestedTitle;
        Feedback.Text = $"Sugestões aplicadas: {suggestions.Length}. Revise os títulos e salve.";
        UpdateSuggestionsButton();
    }

    private void SaveClicked(object sender, RoutedEventArgs e)
    {
        if (edits.FirstOrDefault(row => row.Title.Trim().Length == 0) is { } invalid)
        {
            Feedback.Text = $"Informe um título para {invalid.OriginalTitle}.";
            return;
        }

        var pending = edits.ToArray();
        try
        {
            database.SaveGameTitles(pending.Select(row => new GameTitleEdit(row.Id, row.OriginalTitle, row.Title.Trim())));
            foreach (var row in pending)
            {
                savedIds.Add(row.Id);
                row.Commit();
            }
            view.Refresh();
            UpdateSuggestionsButton();
            Feedback.Text = $"Títulos salvos: {pending.Length}.";
        }
        catch (InvalidOperationException)
        {
            Feedback.Text = "A biblioteca mudou durante a edição. Reabra a lista para carregar os títulos atuais.";
        }
        catch (SqliteException)
        {
            Feedback.Text = "Não foi possível salvar os títulos.";
        }
    }

    private void BackClicked(object sender, RoutedEventArgs e) => Close();

    internal static string SuggestTitle(string title)
    {
        var clean = title;
        while (true)
        {
            var next = Regex.Replace(clean, @"\([^()]*\)", "");
            if (next == clean)
                break;
            clean = next;
        }

        if (clean != title)
            clean = Regex.Replace(clean, @"\s{2,}", " ").Trim();
        return string.IsNullOrWhiteSpace(clean) ? title : EmulatorProfile.MetadataTitle(clean);
    }

    private sealed class TitleRow(Game game) : INotifyPropertyChanged
    {
        private string title = game.Title;
        public string Id { get; } = game.Id;
        public string Platform { get; } = game.Platform;
        public string OriginalInfo => GameMetadata.Get(game, "RomPath") is { } path ? path : OriginalTitle;
        public string OriginalTitle { get; private set; } = game.Title;
        public string SuggestedTitle => SuggestTitle(OriginalTitle);
        public string SuggestionPreview => HasSuggestion ? SuggestedTitle : "—";
        public bool HasSuggestion => !string.Equals(OriginalTitle, SuggestedTitle, StringComparison.Ordinal);
        public bool CanApplySuggestion => HasSuggestion && Title != SuggestedTitle;
        public bool Changed => !string.Equals(Title.Trim(), OriginalTitle, StringComparison.Ordinal);

        public string Title
        {
            get => title;
            set
            {
                if (title == value)
                    return;
                title = value;
                Notify(nameof(Title));
                Notify(nameof(CanApplySuggestion));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Notify(string name) => PropertyChanged?.Invoke(this, new(name));

        public void Commit()
        {
            OriginalTitle = Title.Trim();
            title = OriginalTitle;
            Notify(nameof(OriginalTitle));
            Notify(nameof(OriginalInfo));
            Notify(nameof(SuggestedTitle));
            Notify(nameof(SuggestionPreview));
            Notify(nameof(HasSuggestion));
            Notify(nameof(Title));
            Notify(nameof(CanApplySuggestion));
        }
    }
}
