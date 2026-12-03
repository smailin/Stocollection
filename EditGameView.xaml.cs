using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace GameHub;

public partial class EditGameView : UserControl
{
    private readonly Game game;
    private readonly LibraryDatabase database;
    private readonly Dictionary<GameField, Control> controls = new();
    private readonly Dictionary<string, Grid> sections = new();
    private readonly TextBlock coverLabel = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button removeCoverButton = new() { Content = "Remover capa" };
    private string? coverFile;
    private string? selectedImage;
    private readonly ObservableCollection<EditorImage> images = [];

    private readonly Action<Game?> complete;
    private readonly bool isNew;
    private readonly bool recomp;
    private readonly Button lookupButton = new() { Content = "Preencher detalhes pelo título", HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Dictionary<Control, string> filledDetails = new();
    private CancellationTokenSource? lookupCancellation;
    private (string Provider, StoreProfile Profile)? lookupResult;
    private string? suggestedTitle;
    private bool ignoreLookupCover;
    internal bool HasLookupCover => !ignoreLookupCover && lookupResult is { Provider: "IGDB" } result &&
        result.Profile.Media.Any(group => group.Items.Any(item => item.Title == "Capa"));

    internal EditGameView(Game game, LibraryDatabase database, bool? installed, Action<Game?> complete,
        bool isNew = false, bool recomp = false)
    {
        this.game = game;
        this.database = database;
        this.complete = complete;
        this.isNew = isNew;
        this.recomp = recomp;
        InitializeComponent();
        coverFile = game.CoverFile;
        foreach (var file in LocalGameImages.Files(game))
            images.Add(new(file, LocalGameImages.Label(file), false));
        BuildSections(installed);
        if (isNew)
        {
            EditorTitle.Visibility = Visibility.Collapsed;
            lookupButton.Click += LookupDetails;
            ((TextBox)controls.First(item => item.Key.Key == "Title").Value).TextChanged += (_, _) => ResetLookup();
            Unloaded += (_, _) => lookupCancellation?.Cancel();
        }
        UpdateCoverLabel();
        Loaded += (_, _) => controls.First().Value.Focus();
    }

    private void BuildSections(bool? installed)
    {
        var platforms = ConsolePlatforms.Presets;
        try
        {
            platforms = database.ReadConsolePlatforms();
        }
        catch (SqliteException)
        {
            ValidationMessage.Text = "Não foi possível carregar as plataformas personalizadas.";
        }

        foreach (var group in GameMetadata.Fields.GroupBy(field => field.Section))
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new());
            grid.ColumnDefinitions.Add(new());
            var index = 0;
            var fields = isNew && group.Key == GameMetadata.Identification
                ? group.Prepend(GameMetadata.Fields.First(field => field.Key == "Executable")) : group;
            foreach (var field in fields)
            {
                if (isNew && group.Key == GameMetadata.Launch && field.Key == "Executable")
                    continue;
                if (field.Key == "RomPath" && game.Source is not ("emulator" or "emulation"))
                    continue;
                var value = GameMetadata.Get(game, field.Key);
                var choices = field.Key == "Progress" ? LibraryDatabase.ProgressOptions : field.Choices;
                var multiline = field.Kind is "text" or "urls";
                var control = field.Kind == "bool" ? (Control)new CheckBox { Content = field.Label, IsChecked = value == "1" }
                    : field.Key == "Platform" ? new ComboBox { ItemsSource = platforms, IsEditable = true, Text = value ?? "" }
                    : choices is not null ? new ComboBox { ItemsSource = new[] { "" }.Concat(choices), SelectedItem = value ?? "" }
                    : new TextBox
                    {
                        Text = field.Kind == "date"
                            ? GameMetadata.Date(value)?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? ""
                            : value ?? "",
                        AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                        MinHeight = multiline ? field.Kind == "urls" ? 65 : 105 : 0,
                        MaxHeight = multiline ? 230 : double.PositiveInfinity,
                        VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled
                    };
                AutomationProperties.SetAutomationId(control, field.Key);
                AutomationProperties.SetName(control, field.Label);
                controls.Add(field, control);
                if (group.Key != GameMetadata.Launch || !SteamLibrary.TryGetAppId(game, out _))
                    AddField(grid, index++, field.Label + (field.Kind == "date" ? " (dd/mm/aaaa)" : ""),
                        control is TextBox text && field.Key == "Executable" && isNew ? ExecutablePicker(text) : control);
            }

            if (isNew && group.Key == GameMetadata.Identification)
                AddField(grid, index++, "Detalhes do jogo", lookupButton);

            if (group.Key == GameMetadata.Media)
            {
                var cover = new StackPanel();
                var actions = new WrapPanel { Margin = new(0, 6, 0, 0) };
                var choose = new Button { Content = "Escolher capa", Margin = new(0, 0, 8, 0) };
                choose.Click += ChooseCoverClicked;
                removeCoverButton.Click += RemoveCoverClicked;
                actions.Children.Add(choose);
                actions.Children.Add(removeCoverButton);
                cover.Children.Add(coverLabel);
                cover.Children.Add(actions);
                AddField(grid, index++, "Capa", cover);
                AddField(grid, index, "Imagens adicionadas", BuildImagesEditor());
            }

            if (group.Key == GameMetadata.Library)
            {
                AddField(grid, index++, "ID interno", ReadOnly(game.Id));
                AddField(grid, index++, "Origem", ReadOnly(game.Source ?? "Local"));
                AddField(grid, index++, "ID externo", ReadOnly(game.ExternalId));
                AddField(grid, index++, "Data de cadastro", ReadOnly(FormatTimestamp(game.AddedAt)));
                AddField(grid, index++, "Última edição manual", ReadOnly(FormatTimestamp(game.ModifiedAt)));
                AddField(grid, index, "Instalação na Steam", ReadOnly(installed is null ? null :
                    installed.Value ? "Instalado" : "Instalação não detectada"));
            }

            if (group.Key == GameMetadata.Launch && SteamLibrary.TryGetAppId(game, out var appId))
                AddField(grid, 0, "Vínculo de execução", ReadOnly($"Steam · AppID {appId}"));

            sections.Add(group.Key, grid);
        }

        EditorSections.ItemsSource = sections.Keys;
        EditorSections.SelectedIndex = 0;
    }

    private static TextBlock ReadOnly(string? value) => new() { Text = value ?? "—", TextWrapping = TextWrapping.Wrap };

    private static string? FormatTimestamp(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date.ToLocalTime().ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture) : null;

    private static void AddField(Grid grid, int index, string label, FrameworkElement control)
    {
        var row = index / 2;
        if (row == grid.RowDefinitions.Count)
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var column = index % 2;
        var panel = new StackPanel { Margin = new(0, 0, column == 0 ? 20 : 0, 8) };
        if (control is not CheckBox)
            panel.Children.Add(new Label { Content = label, Target = control as Control });
        panel.Children.Add(control);
        Grid.SetRow(panel, row);
        Grid.SetColumn(panel, column);
        grid.Children.Add(panel);
    }

    private void SectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EditorSections.SelectedItem is string section)
        {
            EditorSectionContent.Content = sections[section];
            EditorScroll.ScrollToTop();
        }
    }

    private void ChooseCoverClicked(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "Escolher capa do jogo",
            Filter = "Imagens (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg"
        };
        if (picker.ShowDialog(Window.GetWindow(this)) != true)
            return;

        try
        {
            CoverImageConverter.ReadImage(picker.FileName);
            selectedImage = picker.FileName;
            UpdateCoverLabel();
            ValidationMessage.Text = "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or NotSupportedException)
        {
            ValidationMessage.Text = "Não foi possível abrir a imagem. Escolha um PNG ou JPEG válido.";
        }
    }

    private void RemoveCoverClicked(object sender, RoutedEventArgs e)
    {
        coverFile = null;
        selectedImage = null;
        ignoreLookupCover = true;
        UpdateCoverLabel();
    }

    private void UpdateCoverLabel()
    {
        coverLabel.Text = selectedImage is not null ? Path.GetFileName(selectedImage)
            : coverFile is not null ? "Capa atual" : HasLookupCover ? "Capa do IGDB disponível ao salvar" : "Sem capa";
        removeCoverButton.IsEnabled = selectedImage is not null || coverFile is not null || HasLookupCover;
    }

    private StackPanel BuildImagesEditor()
    {
        var panel = new StackPanel();
        var list = new ListBox { ItemsSource = images, DisplayMemberPath = nameof(EditorImage.Label),
            MinHeight = 60, MaxHeight = 160 };
        AutomationProperties.SetName(list, "Imagens adicionadas");
        var actions = new WrapPanel { Margin = new(0, 6, 0, 0) };
        var add = new Button { Content = "Adicionar imagens", Margin = new(0, 0, 8, 0) };
        var remove = new Button { Content = "Remover selecionada", IsEnabled = false };
        add.Click += (_, _) => ChooseImages();
        list.SelectionChanged += (_, _) => remove.IsEnabled = list.SelectedItem is EditorImage;
        remove.Click += (_, _) =>
        {
            if (list.SelectedItem is EditorImage image)
                images.Remove(image);
        };
        actions.Children.Add(add);
        actions.Children.Add(remove);
        panel.Children.Add(list);
        panel.Children.Add(actions);
        return panel;
    }

    private void ChooseImages()
    {
        var picker = new OpenFileDialog
        {
            Title = "Adicionar imagens do jogo", Multiselect = true,
            Filter = "Imagens (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg"
        };
        if (picker.ShowDialog(Window.GetWindow(this)) != true)
            return;

        var invalidImage = false;
        foreach (var path in picker.FileNames)
        {
            if (CoverImageConverter.TryReadImage(path) is null)
                invalidImage = true;
            else if (!images.Any(image => image.IsPending && path.Equals(image.Path, StringComparison.OrdinalIgnoreCase)))
                images.Add(new(path, Path.GetFileName(path), true));
        }
        ValidationMessage.Text = invalidImage ? "Algumas imagens não puderam ser abertas. Use PNG ou JPEG válido." : "";
    }

    private DockPanel ExecutablePicker(TextBox input)
    {
        var panel = new DockPanel();
        input.TextChanged += (_, _) => SuggestTitleFromExecutable(input);
        var browse = new Button { Content = "Procurar…", Margin = new(8, 0, 0, 0) };
        browse.Click += (_, _) =>
        {
            var dialog = new OpenFileDialog { Filter = "Executáveis (*.exe)|*.exe" };
            if (dialog.ShowDialog(Window.GetWindow(this)) == true)
                input.Text = dialog.FileName;
        };
        DockPanel.SetDock(browse, Dock.Right);
        panel.Children.Add(browse);
        panel.Children.Add(input);
        return panel;
    }

    private void SuggestTitleFromExecutable(TextBox executable)
    {
        var title = (TextBox)controls.First(item => item.Key.Key == "Title").Value;
        if (title.Text.Trim().Length > 0 && title.Text != suggestedTitle)
            return;
        var name = Path.GetFileName(executable.Text.Trim().Trim('"'));
        if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return;
        suggestedTitle = Path.GetFileNameWithoutExtension(name).Replace('_', ' ').Trim();
        title.Text = suggestedTitle;
    }

    private void ResetLookup()
    {
        lookupCancellation?.Cancel();
        lookupResult = null;
        foreach (var (control, value) in filledDetails)
            if (ReadValue(control) == value)
                SetValue(control, "");
        filledDetails.Clear();
        ValidationMessage.Text = "";
        UpdateCoverLabel();
    }

    private async void LookupDetails(object sender, RoutedEventArgs e)
    {
        if (lookupCancellation is not null)
            return;
        var title = ReadValue(controls.First(item => item.Key.Key == "Title").Value);
        if (title is null)
        {
            ValidationMessage.Text = "Informe o título do jogo antes de buscar os detalhes.";
            return;
        }

        var platform = ReadValue(controls.First(item => item.Key.Key == "Platform").Value) ?? "";
        using var cancellation = new CancellationTokenSource();
        lookupCancellation = cancellation;
        lookupButton.IsEnabled = false;
        ValidationMessage.Text = "Buscando detalhes pelo título…";
        try
        {
            var result = await DetailsUpdate.FindDraftAsync(database, new(game.Id, null, title, platform), cancellation.Token);
            if (cancellation.IsCancellationRequested)
                return;
            if (result is not { } found)
            {
                ValidationMessage.Text = "Nenhuma correspondência exata e única foi encontrada nas fontes disponíveis.";
                return;
            }

            ApplyLookup(title, platform, found);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is HttpRequestException or SqliteException or JsonException
            or KeyNotFoundException or InvalidOperationException)
        {
            if (!cancellation.IsCancellationRequested)
                ValidationMessage.Text = "Não foi possível consultar os detalhes. Confira as fontes nas configurações.";
        }
        finally
        {
            lookupCancellation = null;
            lookupButton.IsEnabled = true;
        }
    }

    private void ApplyLookup(string title, string platform, (string Provider, StoreProfile Profile) found)
    {
        lookupResult = found;
        var resolved = GameMetadata.Merge(game with { Title = title, Platform = platform }, [found.Profile], game.Overrides);
        foreach (var (field, control) in controls)
        {
            if (field.Section is GameMetadata.Library or GameMetadata.Launch ||
                field.Key is "Title" or "Platform" or "PersonalNotes" or "Executable" ||
                ReadValue(control) is not null || GameMetadata.Get(resolved, field.Key) is not { Length: > 0 } value)
                continue;

            string? normalized = value;
            if (Validate(field, ref normalized) is not null || normalized is null)
                continue;
            var display = field.Kind == "date" ? GameMetadata.Date(normalized)?.ToString("dd/MM/yyyy",
                CultureInfo.InvariantCulture) ?? normalized : normalized;
            if (SetValue(control, display) && ReadValue(control) is { } filled)
                filledDetails[control] = filled;
        }
        UpdateCoverLabel();
        ValidationMessage.Text = $"Detalhes encontrados em {found.Provider}. Revise antes de salvar.";
    }

    private static string? ReadValue(Control control) => control switch
    {
        TextBox text => Optional(text.Text),
        ComboBox { IsEditable: true } combo => Optional(ConsolePlatforms.Normalize(combo.Text)),
        ComboBox combo => Optional(combo.SelectedItem as string),
        CheckBox check => check.IsChecked == true ? "1" : "0",
        _ => null
    };

    private static bool SetValue(Control control, string value)
    {
        if (control is TextBox text)
        {
            text.Text = value;
            return true;
        }
        if (control is ComboBox combo && combo.Items.Contains(value))
        {
            combo.SelectedItem = value;
            return true;
        }
        return false;
    }

    internal void Save()
    {
        var changes = new Dictionary<string, string?>();
        foreach (var (field, control) in controls)
        {
            var value = ReadValue(control);
            var error = Validate(field, ref value);
            if (recomp && field.Key == "Executable" && (value is null || !Path.IsPathFullyQualified(value) ||
                !File.Exists(value) || !Path.GetExtension(value).Equals(".exe", StringComparison.OrdinalIgnoreCase)))
                error = "Selecione o executável (.exe) da recompilação.";
            if (error is not null)
            {
                ValidationMessage.Text = error;
                EditorSections.SelectedItem = field.Section;
                control.Focus();
                return;
            }
            if ((isNew && (field.Key is "Title" or "Platform" || (recomp && field.Key == "Edition"))) || value != Optional(GameMetadata.Get(game, field.Key)))
                changes[field.Key] = value;
        }

        var values = new Dictionary<string, string?>(game.Metadata);
        var overrides = new Dictionary<string, string?>(game.Overrides);
        foreach (var (key, value) in changes)
        {
            values[key] = value;
            if (key is not ("Favorite" or "Progress" or "Hidden"))
                overrides[key] = value;
        }
        var edited = GameMetadata.Apply(game, values) with { CoverFile = coverFile, Overrides = overrides };
        if (isNew)
            edited = edited with
            {
                Initials = string.Concat(edited.Title.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2)
                    .Select(word => StringInfo.GetNextTextElement(word))).ToUpperInvariant()
            };

        string? copiedCover = null;
        var copiedImages = new List<string>();
        var previousImages = LocalGameImages.Files(game);
        var savedImages = new List<string>();
        try
        {
            foreach (var image in images)
            {
                if (!image.IsPending)
                {
                    savedImages.Add(image.Path);
                    continue;
                }

                var folder = LocalGameImages.Folder(game.Id);
                Directory.CreateDirectory(folder);
                var basename = Path.GetFileNameWithoutExtension(image.Label);
                var filename = $"{Guid.NewGuid():N}_{basename[..Math.Min(basename.Length, 80)]}{Path.GetExtension(image.Label)}";
                var path = Path.Combine(folder, filename);
                copiedImages.Add(path);
                File.Copy(image.Path, path);
                CoverImageConverter.ReadImage(path);
                savedImages.Add(filename);
            }
            if (!savedImages.SequenceEqual(previousImages))
            {
                var storedImages = savedImages.Count == 0 ? null : string.Join('\n', savedImages);
                changes[LocalGameImages.MetadataKey] = storedImages;
                overrides[LocalGameImages.MetadataKey] = storedImages;
            }
            if (selectedImage is not null)
            {
                var folder = Path.Combine(LibraryDatabase.DataDirectory, "covers");
                Directory.CreateDirectory(folder);
                var filename = Guid.NewGuid().ToString("N") + Path.GetExtension(selectedImage).ToLowerInvariant();
                copiedCover = Path.Combine(folder, filename);
                File.Copy(selectedImage, copiedCover);
                CoverImageConverter.ReadImage(copiedCover);
                edited = edited with { CoverFile = filename };
            }

            var coverChanged = game.CoverFile != edited.CoverFile || (isNew && ignoreLookupCover);
            if (changes.Count > 0 || coverChanged)
            {
                database.SaveDetails(edited, changes, coverChanged, isNew, lookupResult);
                edited = edited with { IsMetadataEdited = overrides.Count > 0 || coverChanged || game.IsMetadataEdited,
                    CoverOverride = game.CoverOverride || coverChanged };
            }
            else
                edited = game;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException
            or InvalidDataException or FormatException or NotSupportedException)
        {
            if (copiedCover is not null)
                LocalGameImages.Delete(copiedCover);
            foreach (var path in copiedImages)
                LocalGameImages.Delete(path);
            ValidationMessage.Text = "Não foi possível salvar os detalhes. Verifique a imagem e tente novamente.";
            return;
        }

        foreach (var file in previousImages.Except(savedImages))
            LocalGameImages.Delete(Path.Combine(LocalGameImages.Folder(game.Id), file));
        complete(edited);
    }

    internal void Cancel() => complete(null);

    private void EditorKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;

        e.Handled = true;
        Cancel();
    }

    private static string? Validate(GameField field, ref string? value)
    {
        if (value is null)
            return field.Key is "Title" or "Platform" ? $"Preencha o campo {field.Label}." : null;
        if (field.Kind == "date")
        {
            var date = GameMetadata.Date(value);
            if (date is null)
                return $"Informe uma data válida para {field.Label} no formato dd/mm/aaaa.";
            value = date.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        if (field.Kind == "integer" && (!int.TryParse(value, out var players) || players < 1))
            return "Informe um limite de jogadores inteiro e maior que zero.";
        if (field.Kind == "rating" && (!decimal.TryParse(value, CultureInfo.GetCultureInfo("pt-BR"), out var rating) || rating is < 0 or > 5))
            return "Informe uma avaliação pessoal de 0 a 5.";
        if (field.Key == "Executable" && (!Path.IsPathFullyQualified(value) ||
            !Path.GetExtension(value).Equals(".exe", StringComparison.OrdinalIgnoreCase)))
            return "Informe o caminho completo de um executável .exe.";
        if (field.Key == "RomPath" && !Path.IsPathFullyQualified(value))
            return "Informe o caminho completo do arquivo do jogo.";
        if (field.Key == "HowLongToBeat")
        {
            if (HowLongToBeat.GamePage(value) is not { } page)
                return "Informe o endereço da ficha do jogo no How Long to Beat.";
            value = page.AbsoluteUri;
        }
        if (field.Kind is "url" or "urls")
        {
            var urls = value.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (urls.Any(url => StoreProfile.WebUrl(url) is null) || (field.Kind == "url" && urls.Length != 1))
                return $"Informe endereços HTTPS válidos em {field.Label}, um por linha.";
            value = string.Join('\n', urls.Distinct());
        }
        return null;
    }

    private static string? Optional(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text?.Trim();

    private sealed record EditorImage(string Path, string Label, bool IsPending);
}
