using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace GameHub;

public partial class EmulationSettingsWindow : Window
{
    private readonly LibraryDatabase database;
    private string[] platforms = [];
    private EmulatorProfile[] profiles = [];
    private CancellationTokenSource? emulatorDownload;
    private EmulatorDownloads.Package? checkedPackage;
    internal bool GameExecutablesChanged { get; private set; }

    internal EmulationSettingsWindow(LibraryDatabase database, bool showPlatforms, string? platform = null)
    {
        this.database = database;
        InitializeComponent();
        Closing += (_, args) =>
        {
            if (emulatorDownload is null)
                return;
            args.Cancel = true;
            emulatorDownload.Cancel();
        };
        Title = Heading.Text = showPlatforms ? "Cadastro de plataformas" : "Emuladores e atualizações";
        PlatformSettings.Visibility = showPlatforms ? Visibility.Visible : Visibility.Collapsed;
        EmulatorSettings.Visibility = showPlatforms ? Visibility.Collapsed : Visibility.Visible;
        try
        {
            ShowPlatforms(database.ReadConsolePlatforms());
            profiles = database.ReadEmulatorProfiles();
            if (!showPlatforms)
            {
                Profiles.ItemsSource = profiles;
                if (platform is null && profiles.Length > 0)
                    Profiles.SelectedIndex = 0;
                if (platform is not null)
                {
                    ResetEmulatorForm();
                    EmulatorPlatform.SelectedItem = platform;
                }
            }
        }
        catch (SqliteException)
        {
            Feedback.Text = "Não foi possível carregar os cadastros.";
        }
    }

    internal void FocusAction(string? action)
    {
        Loaded += (_, _) =>
        {
            if (PlatformSettings.Visibility == Visibility.Visible)
            {
                if (action == "Novo")
                    PlatformName.Focus();
                else
                    RegisteredPlatforms.Focus();
            }
            else if (action == "Novo")
                ResetEmulatorForm();
            else if (action == "Atualizar")
                Profiles.Focus();
            else if (Profiles.SelectedItem is not null)
                EmulatorName.Focus();
        };
    }

    private void ShowPlatforms(string[] values)
    {
        var selected = EmulatorPlatform.SelectedItem;
        platforms = values;
        RegisteredPlatforms.ItemsSource = platforms;
        FilterPlatforms();
        EmulatorPlatform.ItemsSource = platforms;
        EmulatorPlatform.SelectedItem = selected;
    }

    private void FilterPlatforms(object? sender = null, TextChangedEventArgs? e = null)
    {
        if (RegisteredPlatforms is null)
            return;
        var query = PlatformSearch.Text.Trim();
        RegisteredPlatforms.Items.Filter = item => ((string)item).Contains(query, StringComparison.CurrentCultureIgnoreCase);
    }

    private void AddPlatform(object sender, RoutedEventArgs e)
    {
        var name = ConsolePlatforms.Normalize(PlatformName.Text);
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
            PlatformSearch.Clear();
            RegisteredPlatforms.SelectedItem = name;
            RegisteredPlatforms.ScrollIntoView(name);
            Feedback.Text = "Plataforma cadastrada.";
        }
        catch (SqliteException)
        {
            Feedback.Text = "Não foi possível cadastrar a plataforma.";
        }
    }

    private void SelectPlatform(object sender, SelectionChangedEventArgs e)
    {
        if (RegisteredPlatforms.SelectedItem is not string platform)
        {
            PlatformDetails.IsEnabled = false;
            SelectedPlatformHeading.Text = "Selecione uma plataforma";
            return;
        }

        Feedback.Text = "";
        SelectedPlatformHeading.Text = platform;
        try
        {
            var details = database.ReadConsolePlatformDetails(platform);
            PlatformIcon.Text = details?.Icon ?? "";
            PlatformImage.Text = details?.Image ?? "";
            var linked = profiles.FirstOrDefault(profile => (profile.Id ?? $"name:{profile.Name}") == details?.EmulatorKey);
            PlatformEmulatorVersion.Text = linked?.Version ?? details?.Version ?? "";
            PlatformEmulatorWebsite.Text = details?.Website ?? "";
            PlatformEmulatorNotes.Text = details?.Notes ?? "";
            ShowPlatformEmulators(platform, details?.EmulatorKey);
            var downloads = EmulatorDownloads.ForPlatform(platform);
            EmulatorDownloadChoice.ItemsSource = downloads;
            EmulatorDownloadChoice.SelectedIndex = 0;
            EmulatorDownloadPanel.Visibility = downloads.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            PlatformDetails.IsEnabled = true;
        }
        catch (Exception error) when (error is SqliteException or JsonException)
        {
            PlatformDetails.IsEnabled = false;
            Feedback.Text = "Não foi possível carregar os detalhes da plataforma.";
        }
    }

    private sealed record EmulatorChoice(string Name, string? Key, string Executable);

    private void ShowPlatformEmulators(string platform, string? selectedKey)
    {
        var choices = profiles.Where(profile => profile.Platform.Equals(platform, StringComparison.OrdinalIgnoreCase))
            .Select(profile => new EmulatorChoice(profile.Name, profile.Id ?? $"name:{profile.Name}", profile.Executable))
            .Prepend(new EmulatorChoice("Sem emulador vinculado", null, "")).ToArray();
        PlatformEmulator.ItemsSource = choices;
        PlatformEmulator.SelectedItem = choices.FirstOrDefault(choice => choice.Key == selectedKey) ?? choices[0];
    }

    private void ShowEmulatorExecutable(object sender, SelectionChangedEventArgs e) =>
        PlatformEmulatorExecutable.Text = (PlatformEmulator.SelectedItem as EmulatorChoice)?.Executable ?? "";

    private void ManagePlatformEmulators(object sender, RoutedEventArgs e)
    {
        if (RegisteredPlatforms.SelectedItem is not string platform)
            return;

        var selectedKey = (PlatformEmulator.SelectedItem as EmulatorChoice)?.Key;
        var window = new EmulationSettingsWindow(database, showPlatforms: false, platform) { Owner = this };
        window.ShowDialog();
        GameExecutablesChanged |= window.GameExecutablesChanged;
        try
        {
            profiles = database.ReadEmulatorProfiles();
            ShowPlatformEmulators(platform, selectedKey);
            if (profiles.FirstOrDefault(profile => profile.Id == selectedKey)?.Version is { } version)
                PlatformEmulatorVersion.Text = version;
        }
        catch (SqliteException)
        {
            Feedback.Text = "Não foi possível atualizar os emuladores.";
        }
    }

    private async void DownloadEmulator(object sender, RoutedEventArgs e)
    {
        if (EmulatorDownloadChoice.SelectedItem is EmulatorDownloadOption option)
            await InstallEmulatorAsync(option, null, linkPlatform: true);
    }

    private void SelectDownloadPlatform(object sender, SelectionChangedEventArgs e)
    {
        if (CatalogDownloadChoice is null)
            return;
        var platform = EmulatorPlatform.SelectedItem as string;
        var choices = platform is null ? [] : EmulatorDownloads.ForPlatform(platform);
        CatalogDownloadChoice.ItemsSource = choices;
        CatalogDownloadChoice.SelectedIndex = 0;
        DownloadAvailability.Text = platform is null ? "Selecione uma plataforma para ver os downloads."
            : choices.Length == 0 ? "Sem download automático para esta plataforma e arquitetura." : "";
    }

    private void SelectCatalogDownload(object sender, SelectionChangedEventArgs e)
    {
        if (CatalogDownloadButton is not null)
            CatalogDownloadButton.IsEnabled = CatalogDownloadChoice.SelectedItem is EmulatorDownloadOption;
    }

    private async void DownloadFromCatalog(object sender, RoutedEventArgs e)
    {
        if (CatalogDownloadChoice.SelectedItem is EmulatorDownloadOption option)
            await InstallEmulatorAsync(option, null, linkPlatform: false);
    }

    private EmulatorDownloadOption? SelectedManagedEmulator() =>
        Profiles.SelectedItem is EmulatorProfile profile
            ? EmulatorDownloads.ForPlatform(profile.Platform).FirstOrDefault(option => option.ProfileId == profile.Id)
            : null;

    private async void CheckEmulatorVersion(object sender, RoutedEventArgs e)
    {
        if (Profiles.SelectedItem is not EmulatorProfile profile || SelectedManagedEmulator() is not { } option)
            return;

        checkedPackage = null;
        UpdateEmulatorButton.IsEnabled = false;
        LatestEmulatorVersion.Text = "";
        await RunEmulatorOperationAsync(async (_, cancellation) =>
        {
            Feedback.Text = "Consultando a versão oficial…";
            var package = await EmulatorDownloads.CheckAsync(option, cancellation);
            var current = EmulatorDownloads.IsCurrent(profile, package);
            LatestEmulatorVersion.Text = current ? $"Versão oficial instalada · {package.Version}" : $"Versão disponível · {package.Version}";
            Feedback.Text = "";
            if (current && (profile.Version != package.Version || profile.PackageDigest != package.Digest))
            {
                var updated = profile with { Version = package.Version, PackageDigest = package.Digest };
                var saved = database.ReadEmulatorProfiles().Select(item => item.Id == profile.Id ? updated : item).ToArray();
                database.SaveEmulatorProfiles(saved);
                ShowSavedProfile(saved, updated);
                LatestEmulatorVersion.Text = $"Versão oficial instalada · {package.Version}";
            }
            checkedPackage = current ? null : package;
            UpdateEmulatorButton.IsEnabled = checkedPackage is not null;
        });
    }

    private async void UpdateEmulator(object sender, RoutedEventArgs e)
    {
        if (SelectedManagedEmulator() is { } option && checkedPackage is { } package)
            await InstallEmulatorAsync(option, package, linkPlatform: false);
    }

    private Task InstallEmulatorAsync(EmulatorDownloadOption option, EmulatorDownloads.Package? package, bool linkPlatform) =>
        RunEmulatorOperationAsync(async (progress, cancellation) =>
        {
            if (package is null)
            {
                Feedback.Text = "Consultando a versão oficial…";
                package = await EmulatorDownloads.CheckAsync(option, cancellation);
            }
            var installation = await EmulatorDownloads.InstallAsync(option, package, progress, cancellation);
            var savedProfiles = database.ReadEmulatorProfiles();
            var existing = savedProfiles.FirstOrDefault(profile => profile.Id == option.ProfileId);
            var name = existing?.Name ?? option.Name;
            for (var suffix = 2; savedProfiles.Any(profile => profile.Id != option.ProfileId &&
                profile.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); suffix++)
                name = $"{option.Name} ({suffix})";
            var profile = new EmulatorProfile(name, option.Platform, installation.Executable,
                existing?.Arguments ?? option.Arguments, existing?.Extensions ?? option.Extensions, option.ProfileId,
                installation.Version, installation.Digest);
            var updated = savedProfiles.Where(item => item.Id != option.ProfileId).Append(profile)
                .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            GameExecutablesChanged |= database.SaveDownloadedEmulator(updated, existing, profile) > 0;
            if (linkPlatform)
            {
                profiles = updated;
                ShowPlatformEmulators(option.Platform, profile.Id);
                PlatformEmulatorVersion.Text = installation.Version;
                PlatformEmulatorWebsite.Text = option.Website;
                Feedback.Text = "Emulador instalado. Use Salvar plataforma para gravar o vínculo.";
            }
            else
            {
                ShowSavedProfile(updated, profile);
                Feedback.Text = $"{profile.Name} {installation.Version} disponível no cadastro.";
            }
        });

    private void ShowSavedProfile(EmulatorProfile[] updated, EmulatorProfile profile)
    {
        Profiles.ItemsSource = profiles = updated;
        Profiles.SelectedItem = profile;
        Profiles.ScrollIntoView(profile);
    }

    private async Task RunEmulatorOperationAsync(Func<IProgress<string>, CancellationToken, Task> operation)
    {
        if (emulatorDownload is not null)
            return;

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        emulatorDownload = cancellation;
        PlatformSettings.IsEnabled = EmulatorSettings.IsEnabled = false;
        CancelEmulatorDownload.Visibility = Visibility.Visible;
        var progress = new Progress<string>(message =>
        {
            if (emulatorDownload == cancellation)
                Feedback.Text = message;
        });
        try
        {
            await operation(progress, cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            Feedback.Text = cancellation.IsCancellationRequested
                ? "Operação interrompida." : "A conexão com a fonte oficial excedeu o tempo limite.";
        }
        catch (InvalidDataException error)
        {
            Feedback.Text = error.Message;
        }
        catch (HttpRequestException error) when (error.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests)
        {
            Feedback.Text = "A fonte oficial limitou a consulta. Tente novamente mais tarde.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException or JsonException or SqliteException)
        {
            Feedback.Text = "Não foi possível acessar a fonte oficial ou salvar o emulador.";
        }
        finally
        {
            emulatorDownload = null;
            PlatformSettings.IsEnabled = EmulatorSettings.IsEnabled = true;
            CancelEmulatorDownload.Visibility = Visibility.Collapsed;
        }
    }

    private void CancelDownload(object sender, RoutedEventArgs e) => emulatorDownload?.Cancel();

    private void ChoosePlatformImage(object sender, RoutedEventArgs e)
    {
        var field = (string)((Button)sender).Tag == "Icon" ? PlatformIcon : PlatformImage;
        var dialog = new OpenFileDialog
        {
            Title = "Escolher imagem",
            Filter = "Imagens (*.ico;*.png;*.jpg;*.jpeg;*.bmp;*.gif)|*.ico;*.png;*.jpg;*.jpeg;*.bmp;*.gif"
        };
        if (dialog.ShowDialog(this) == true)
            field.Text = dialog.FileName;
    }

    private void UpdatePlatformImage(object sender, TextChangedEventArgs e)
    {
        if (sender == PlatformIcon)
            IconPreview.Source = ReadPlatformImage(PlatformIcon.Text.Trim(), 56);
        else if (sender == PlatformImage && ImagePreview is not null)
            ImagePreview.Source = ReadPlatformImage(PlatformImage.Text.Trim(), 480);
    }

    private static ImageSource? ReadPlatformImage(string path, int width)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            return null;
        try
        {
            using var stream = File.OpenRead(path);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = width;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or FormatException)
        {
            return null;
        }
    }

    private void SavePlatform(object sender, RoutedEventArgs e)
    {
        if (RegisteredPlatforms.SelectedItem is not string platform)
            return;

        var website = PlatformEmulatorWebsite.Text.Trim();
        if (website.Length > 0 && (!Uri.TryCreate(website, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")))
        {
            Feedback.Text = "Informe o endereço completo do site oficial, começando com https:// ou http://.";
            return;
        }
        var icon = PlatformIcon.Text.Trim();
        var image = PlatformImage.Text.Trim();
        if ((icon.Length > 0 && IconPreview.Source is null) || (image.Length > 0 && ImagePreview.Source is null))
        {
            Feedback.Text = "Escolha arquivos de imagem válidos ou deixe os campos vazios.";
            return;
        }

        var details = new ConsolePlatformDetails(icon, image, (PlatformEmulator.SelectedItem as EmulatorChoice)?.Key,
            PlatformEmulatorVersion.Text.Trim(), website, PlatformEmulatorNotes.Text.Trim());
        try
        {
            database.SaveConsolePlatformDetails(platform, details);
            Feedback.Text = "Detalhes da plataforma salvos.";
        }
        catch (SqliteException)
        {
            Feedback.Text = "Não foi possível salvar os detalhes da plataforma.";
        }
    }

    private void SelectEmulator(object sender, SelectionChangedEventArgs e)
    {
        checkedPackage = null;
        UpdateEmulatorButton.IsEnabled = false;
        var canCheckVersion = SelectedManagedEmulator() is not null;
        CheckEmulatorVersionButton.IsEnabled = canCheckVersion;
        LatestEmulatorVersion.Text = "";
        if (Profiles.SelectedItem is not EmulatorProfile profile)
            return;
        if (!canCheckVersion)
            LatestEmulatorVersion.Text = "Atualização automática indisponível para este cadastro.";
        EmulatorName.Text = profile.Name;
        EmulatorPlatform.SelectedItem = platforms.FirstOrDefault(name =>
            name.Equals(profile.Platform, StringComparison.CurrentCultureIgnoreCase));
        Executable.Text = profile.Executable;
        Arguments.Text = profile.Arguments;
        Extensions.Text = profile.Extensions;
    }

    private void NewEmulator(object sender, RoutedEventArgs e) => ResetEmulatorForm();

    private void ResetEmulatorForm()
    {
        Feedback.Text = "";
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
        if (previous?.Executable == profile.Executable)
            profile = profile with { Version = previous.Version, PackageDigest = previous.PackageDigest };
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
            ConfirmationDialog.Acknowledge(this, "Emulador salvo",
                $"A configuração de {profile.Name} foi salva para {profile.Platform}.");
            ResetEmulatorForm();
        }
        catch (SqliteException)
        {
            Feedback.Text = "Não foi possível salvar o emulador.";
        }
    }
}
