using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace GameHub;

public partial class EmulationSettingsWindow : Window
{
    private readonly LibraryDatabase database;
    private string[] platforms = [];
    private EmulatorProfile[] profiles = [];

    internal EmulationSettingsWindow(LibraryDatabase database)
    {
        this.database = database;
        InitializeComponent();
        try
        {
            profiles = database.ReadEmulatorProfiles();
            ShowPlatforms(database.ReadConsolePlatforms());
            Profiles.ItemsSource = profiles;
        }
        catch (SqliteException)
        {
            Feedback.Text = "Não foi possível carregar os cadastros.";
        }
    }

    private void ShowPlatforms(string[] values)
    {
        var selected = EmulatorPlatform.SelectedItem;
        platforms = values;
        RegisteredPlatforms.ItemsSource = platforms;
        EmulatorPlatform.ItemsSource = platforms;
        EmulatorPlatform.SelectedItem = selected;
    }

    private void AddPlatform(object sender, RoutedEventArgs e)
    {
        var name = PlatformName.Text.Trim();
        if (name.Length == 0 || platforms.Contains(name, StringComparer.CurrentCultureIgnoreCase))
        {
            Feedback.Text = "Informe um nome de plataforma que ainda não esteja cadastrado.";
            return;
        }
        var updated = platforms.Append(name).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        try
        {
            database.SaveConsolePlatforms(updated);
            ShowPlatforms(updated);
            EmulatorPlatform.SelectedItem ??= name;
            PlatformName.Clear();
            Feedback.Text = "Plataforma cadastrada.";
        }
        catch (SqliteException)
        {
            Feedback.Text = "Não foi possível cadastrar a plataforma.";
        }
    }

    private void SelectEmulator(object sender, SelectionChangedEventArgs e)
    {
        if (Profiles.SelectedItem is not EmulatorProfile profile)
            return;
        EmulatorName.Text = profile.Name;
        EmulatorPlatform.SelectedItem = platforms.FirstOrDefault(name =>
            name.Equals(profile.Platform, StringComparison.CurrentCultureIgnoreCase));
        Executable.Text = profile.Executable;
        Arguments.Text = profile.Arguments;
        Extensions.Text = profile.Extensions;
    }

    private void NewEmulator(object sender, RoutedEventArgs e)
    {
        Profiles.SelectedIndex = -1;
        EmulatorName.Clear();
        EmulatorPlatform.SelectedIndex = -1;
        Executable.Clear();
        Arguments.Text = EmulatorProfile.ImagePathToken;
        Extensions.Clear();
        EmulatorName.Focus();
    }

    private void ChooseExecutable(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Escolher executável", Filter = "Executáveis (*.exe)|*.exe" };
        if (dialog.ShowDialog(this) == true)
            Executable.Text = dialog.FileName;
    }

    private void SaveEmulator(object sender, RoutedEventArgs e)
    {
        var previous = Profiles.SelectedItem as EmulatorProfile;
        var profile = new EmulatorProfile(EmulatorName.Text.Trim(), EmulatorPlatform.SelectedItem as string ?? "",
            Executable.Text.Trim(), Arguments.Text.Trim(), Extensions.Text.Trim(),
            previous?.Id ?? Guid.NewGuid().ToString("N"));
        if (profile.Name.Length == 0 || profiles.Any(item => item != previous &&
            item.Name.Equals(profile.Name, StringComparison.CurrentCultureIgnoreCase)))
        {
            Feedback.Text = "Informe um nome de emulador que ainda não esteja cadastrado.";
            return;
        }
        if (profile.Validate() is { } error)
        {
            Feedback.Text = error;
            return;
        }
        var updated = profiles.Where(item => item != previous).Append(profile)
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        try
        {
            database.SaveEmulatorProfiles(updated);
            Profiles.ItemsSource = profiles = updated;
            Profiles.SelectedItem = profile;
            Feedback.Text = "Emulador salvo.";
        }
        catch (SqliteException)
        {
            Feedback.Text = "Não foi possível salvar o emulador.";
        }
    }
}
