using System.Globalization;
using System.IO;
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

    internal EditGameView(Game game, LibraryDatabase database, bool? installed, Action<Game?> complete)
    {
        this.game = game;
        this.database = database;
        this.complete = complete;
        InitializeComponent();
        coverFile = game.CoverFile;
        foreach (var file in LocalGameImages.Files(game))
            images.Add(new(file, LocalGameImages.Label(file), false));
        BuildSections(installed);
        UpdateCoverLabel();
        Loaded += (_, _) => controls.First().Value.Focus();
    }

    private void BuildSections(bool? installed)
    {
        foreach (var group in GameMetadata.Fields.GroupBy(field => field.Section))
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new());
            grid.ColumnDefinitions.Add(new());
            var index = 0;
            foreach (var field in group)
            {
                if (field.Key == "RomPath" && game.Source is not ("emulator" or "emulation"))
                    continue;
                var value = GameMetadata.Get(game, field.Key);
                var choices = field.Key == "Progress" ? LibraryDatabase.ProgressOptions : field.Choices;
                var multiline = field.Kind is "text" or "urls";
                var control = field.Kind == "bool" ? (Control)new CheckBox { Content = field.Label, IsChecked = value == "1" }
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
                    AddField(grid, index++, field.Label + (field.Kind == "date" ? " (dd/mm/aaaa)" : ""), control);
            }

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
        UpdateCoverLabel();
    }

    private void UpdateCoverLabel()
    {
        coverLabel.Text = selectedImage is not null ? Path.GetFileName(selectedImage)
            : coverFile is null ? "Sem capa" : "Capa atual";
        removeCoverButton.IsEnabled = selectedImage is not null || coverFile is not null;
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

    internal void Save()
    {
        var changes = new Dictionary<string, string?>();
        foreach (var (field, control) in controls)
        {
            var value = control switch
            {
                TextBox text => Optional(text.Text),
                ComboBox combo => Optional(combo.SelectedItem as string),
                CheckBox check => check.IsChecked == true ? "1" : "0",
                _ => null
            };
            var error = Validate(field, ref value);
            if (error is not null)
            {
                ValidationMessage.Text = error;
                EditorSections.SelectedItem = field.Section;
                control.Focus();
                return;
            }
            if (value != Optional(GameMetadata.Get(game, field.Key)))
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

            var coverChanged = game.CoverFile != edited.CoverFile;
            if (changes.Count > 0 || coverChanged)
            {
                database.SaveDetails(edited, changes, coverChanged);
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
