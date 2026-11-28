using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace GameHub;

public partial class EmulatorImportWindow : Window
{
    private readonly LibraryDatabase database;
    private readonly ObservableCollection<string> files = [];
    private EmulatorProfile[] profiles = [];
    private bool importing;
    private CancellationTokenSource? scan;
    internal int AddedCount { get; private set; }

    internal EmulatorImportWindow(LibraryDatabase database)
    {
        this.database = database;
        InitializeComponent();
        Files.ItemsSource = files;
        try
        {
            profiles = database.ReadEmulatorProfiles();
            Profiles.ItemsSource = profiles;
        }
        catch (SqliteException)
        {
            Feedback.Text = "Não foi possível ler os perfis de emulador.";
        }
        Closing += (_, args) => args.Cancel = importing;
        Closed += (_, _) => scan?.Cancel();
    }

    private EmulatorProfile ReadProfile() =>
        new(ProfileName.Text.Trim(), Platform.Text.Trim(), Executable.Text.Trim(), Arguments.Text.Trim(), Extensions.Text.Trim());

    private void ProfileSelected(object sender, SelectionChangedEventArgs e)
    {
        if (Profiles.SelectedItem is not EmulatorProfile profile)
            return;
        ProfileName.Text = profile.Name;
        Platform.Text = profile.Platform;
        Executable.Text = profile.Executable;
        Arguments.Text = profile.Arguments;
        Extensions.Text = profile.Extensions;
    }

    private void ChooseExecutable(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Escolher emulador", Filter = "Executáveis (*.exe)|*.exe" };
        if (dialog.ShowDialog(this) == true)
            Executable.Text = dialog.FileName;
    }

    private void SaveProfile(object sender, RoutedEventArgs e)
    {
        var profile = ReadProfile();
        if ((profile.Name.Length == 0 ? "Informe um nome para o perfil." : profile.Validate()) is { } error)
        {
            Feedback.Text = error;
            return;
        }
        var previous = profiles.FirstOrDefault(item => item.Name.Equals(profile.Name, StringComparison.CurrentCultureIgnoreCase));
        profile = profile with { Id = previous?.Id ?? Guid.NewGuid().ToString("N") };
        var updated = profiles.Where(item => item != previous)
            .Append(profile).OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        try
        {
            database.SaveEmulatorProfiles(updated);
            Profiles.ItemsSource = profiles = updated;
            Profiles.SelectedItem = profile;
            Feedback.Text = "Perfil salvo.";
        }
        catch (SqliteException)
        {
            Feedback.Text = "Não foi possível salvar o perfil.";
        }
    }

    private void ChooseFiles(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Selecionar arquivos dos jogos", Multiselect = true };
        if (dialog.ShowDialog(this) == true)
            AddFiles(dialog.FileNames);
    }

    private void ChooseFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Escolher pasta dos jogos" };
        if (dialog.ShowDialog(this) == true)
            FolderPath.Text = dialog.FolderName;
    }

    private async void ScanFolder(object sender, RoutedEventArgs e)
    {
        if (scan is not null)
            return;
        var supported = ReadProfile().SupportedExtensions();
        if (supported.Count == 0)
        {
            Feedback.Text = "Informe as extensões dos jogos antes de buscar em uma pasta.";
            return;
        }
        var folder = FolderPath.Text.Trim();
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
        {
            Feedback.Text = "Selecione uma pasta de jogos válida.";
            return;
        }

        using var request = new CancellationTokenSource();
        scan = request;
        ScanFolderButton.IsEnabled = ImportGames.IsEnabled = false;
        Feedback.Text = "Buscando jogos na pasta e nas subpastas…";
        try
        {
            var token = request.Token;
            var matches = await Task.Run(() =>
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint };
                var results = new List<string>();
                foreach (var file in Directory.EnumerateFiles(folder, "*", options))
                {
                    token.ThrowIfCancellationRequested();
                    if (supported.Contains(Path.GetExtension(file)))
                        results.Add(file);
                }
                results.Sort(StringComparer.CurrentCultureIgnoreCase);
                return results;
            }, token);
            token.ThrowIfCancellationRequested();
            AddFiles(matches);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!request.IsCancellationRequested)
                Feedback.Text = "Não foi possível ler a pasta selecionada.";
        }
        finally
        {
            scan = null;
            if (!request.IsCancellationRequested)
                ScanFolderButton.IsEnabled = ImportGames.IsEnabled = true;
        }
    }

    private void AddFiles(IEnumerable<string> added)
    {
        var known = files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in added)
            if (known.Add(file))
                files.Add(file);
        Feedback.Text = files.Count == 0 ? "Nenhum arquivo de jogo encontrado." : $"Arquivos na seleção: {files.Count}.";
    }

    private void RemoveFiles(object sender, RoutedEventArgs e)
    {
        foreach (var file in Files.SelectedItems.Cast<string>().ToArray())
            files.Remove(file);
        Feedback.Text = $"Arquivos na seleção: {files.Count}.";
    }

    private async void ImportClicked(object sender, RoutedEventArgs e)
    {
        if (importing || scan is not null)
            return;
        var profile = ReadProfile();
        if (profile.Validate() is { } error)
        {
            Feedback.Text = error;
            return;
        }
        var selected = files.ToArray();
        if (selected.Length == 0)
        {
            Feedback.Text = "Adicione pelo menos um arquivo de jogo.";
            return;
        }

        importing = true;
        ImportGames.IsEnabled = CloseImport.IsEnabled = false;
        Feedback.Text = "Importando jogos…";
        try
        {
            var result = await Task.Run(() =>
            {
                var existing = selected.Where(File.Exists).ToArray();
                var added = database.ImportEmulatedGames(profile, existing);
                return (Added: added, Existing: existing.Length);
            });
            AddedCount += result.Added;
            Feedback.Text = $"Adicionados: {result.Added}. Já cadastrados: {result.Existing - result.Added}. " +
                $"Arquivos ausentes: {selected.Length - result.Existing}.";
        }
        catch (Exception failure) when (failure is SqliteException or IOException or UnauthorizedAccessException)
        {
            Feedback.Text = "Não foi possível importar os jogos.";
        }
        finally
        {
            importing = false;
            ImportGames.IsEnabled = CloseImport.IsEnabled = true;
        }
    }
}
