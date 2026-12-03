using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Controls;
using System.Windows.Threading;

namespace GameHub;

public partial class MainWindow : Window
{
    private const string NoProgress = "Sem status";
    private static readonly CompareInfo SearchComparison = CultureInfo.GetCultureInfo("pt-BR").CompareInfo;

    public static readonly DependencyProperty CoverCardSizeProperty = DependencyProperty.Register(
        nameof(CoverCardSize), typeof(Size), typeof(MainWindow), new PropertyMetadata(new Size(156, 264)));
    public static readonly DependencyProperty CoverImageSizeProperty = DependencyProperty.Register(
        nameof(CoverImageSize), typeof(Size), typeof(MainWindow), new PropertyMetadata(new Size(132, 198)));
    public static readonly DependencyProperty CoverInformationProperty = DependencyProperty.Register(
        nameof(CoverInformation), typeof(CoverInformation), typeof(MainWindow), new PropertyMetadata(new CoverInformation()));
    public Size CoverCardSize => (Size)GetValue(CoverCardSizeProperty);
    public static readonly DependencyProperty SwitchCoverHeightProperty = DependencyProperty.Register(
        nameof(SwitchCoverHeight), typeof(double), typeof(MainWindow), new PropertyMetadata(211.0));

    public double SwitchCoverHeight => (double)GetValue(SwitchCoverHeightProperty);

    public Size CoverImageSize => (Size)GetValue(CoverImageSizeProperty);
    public CoverInformation CoverInformation => (CoverInformation)GetValue(CoverInformationProperty);
    private Game[] catalog = [];
    private string? catalogError;
    private CancellationTokenSource? detailsDownload;
    private readonly HashSet<string> pendingImportedDetails = new(StringComparer.Ordinal);
    private bool checkAllImportedDetails;
    private bool detectingSteam;
    private CancellationTokenSource? manualLookup;
    private Task<SteamLocalScan>? installedScan;
    private SteamLocalScan? installedSteam;
    private DateTimeOffset lastInstalledScan;
    private bool launchingSteam;
    private readonly Dictionary<uint, Uri?> manuals = new();
    private readonly HashSet<uint> manualsDownloading = new();

    private readonly LibraryDatabase database = new();
    private bool updatingFilters;
    private bool syncingSidebarSelection;
    private bool loadingLibrary = true;
    private DetailsUpdateOptions detailsOptions = DetailsUpdateOptions.Normalize(null, true);
    private LibraryViewOptions viewOptions = new(LibrarySort.Title, LibraryViewOptions.DefaultCoverSize);
    private readonly DispatcherTimer coverSizeSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly IgdbDetailsDownload igdb = new();
    private readonly ObservableCollection<LibraryNotification> notifications = new();
    private int unreadNotifications;

    private sealed record LibraryNotification(string Title, string Message, DateTimeOffset Time);

    public MainWindow()
    {
        InitializeComponent();
        HeaderVersion.Text = $"v{App.VersionLabel}";
        NotificationsList.ItemsSource = notifications;
        var menuItemStyle = (Style)FindResource("GameContextMenuItem");
        foreach (var (sort, label) in LibraryViewOptions.SortChoices)
        {
            var item = new MenuItem { Header = label, Tag = sort, Style = menuItemStyle };
            item.Click += SortLibraryClicked;
            SortLibraryButton.ContextMenu.Items.Add(item);
        }
        UpdateLibrarySortButton();
        coverSizeSaveTimer.Tick += (_, _) => SavePendingCoverSize();
        searchTimer.Tick += (_, _) => RefreshLibrary();
        ProgressFilters.ItemsSource = LibraryDatabase.ProgressOptions.Append(NoProgress);
        SelectionProgressStatus.ItemsSource = LibraryDatabase.ProgressOptions.Prepend("Alterar status");
        ClearFilters.IsEnabled = false;
        EnableDetailsActions(false);
        ResultCount.Text = "Carregando biblioteca…";
        Activated += async (_, _) =>
        {
            if (!loadingLibrary && (InstalledOnly.IsChecked == true ||
                SteamLibrary.TryGetAppId(SelectionDetailsPanel.DataContext as Game, out _)))
                await RefreshInstalledSteamAsync();
        };
        Closed += (_, _) =>
        {
            detailsDownload?.Cancel();
            manualLookup?.Cancel();
        };
        Closing += (_, _) => SavePendingCoverSize();
        Deactivated += (_, _) => CloseGamePreview();
        Closed += (_, _) =>
        {
            searchTimer.Stop();
            CloseGamePreview();
            selectionDetailsUpdate?.Abort();
            selectionScreenshotsRequest?.Cancel();
            selectionAchievementsRequest?.Cancel();
            selectionTimesRequest?.Cancel();
        };
    }

    internal async Task LoadLibraryAsync()
    {
        try
        {
            (catalog, detailsOptions, viewOptions, libraryNavigation) = await Task.Run(() =>
                (database.Load(), database.ReadDetailsOptions(), database.ReadViewOptions(), database.ReadLibraryNavigation()));
            ApplyCoverOptions();
            UpdateLibrarySortButton();
            SortLibraryButton.IsEnabled = true;
            OptionsButton.IsEnabled = true;
            ConfigurationMenu.IsEnabled = LibraryNavigationMenu.IsEnabled = EmulatorsMenu.IsEnabled =
                PlatformsMenu.IsEnabled = StoresMenu.IsEnabled = true;
            EnableDetailsActions(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or SqliteException or InvalidDataException)
        {
            catalogError = "Não foi possível abrir ou inicializar o banco da biblioteca.";
            AddNotification("Biblioteca", catalogError);
        }

        RefreshPlatforms();
        loadingLibrary = false;
        if (viewOptions.OpenLibraryOnStartup)
            ShowLibraryPage();
        RefreshLibrary();
    }

    internal void StartStartupChecks() => Dispatcher.InvokeAsync(async () =>
    {
        if (!IsVisible)
            return;
        if (catalogError is null)
            await RunDetailsDownload(null, startup: true);
        else
            await RefreshInstalledSteamAsync();
    }, DispatcherPriority.Background);

    private void AddNotification(string title, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        notifications.Insert(0, new(title, message, DateTimeOffset.Now));
        if (notifications.Count > 30)
            notifications.RemoveAt(notifications.Count - 1);
        NotificationsEmpty.Visibility = Visibility.Collapsed;
        if (!NotificationsPopup.IsOpen)
            unreadNotifications = Math.Min(unreadNotifications + 1, notifications.Count);
        UpdateNotificationBadge();
    }

    private void OpenNotificationsClicked(object sender, RoutedEventArgs e)
    {
        unreadNotifications = 0;
        UpdateNotificationBadge();
        NotificationsPopup.IsOpen = true;
        if (NotificationsPopup.Child is UIElement panel)
            panel.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private void CloseNotificationsClicked(object sender, RoutedEventArgs e)
    {
        NotificationsPopup.IsOpen = false;
        NotificationsButton.Focus();
    }

    private void UpdateNotificationBadge()
    {
        NotificationBadgeCount.Text = unreadNotifications.ToString(CultureInfo.CurrentCulture);
        NotificationBadge.Visibility = unreadNotifications > 0 ? Visibility.Visible : Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetName(NotificationsButton,
            unreadNotifications == 0 ? "Notificações" : $"Notificações ({unreadNotifications})");
    }

    private void NotificationsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;

        e.Handled = true;
        CloseNotificationsClicked(sender, e);
    }

    private void ImportSteamClicked(object sender, RoutedEventArgs e)
    {
        LibraryMenu.IsOpen = false;
        var importer = new SteamImportWindow(database) { Owner = this };
        importer.ShowDialog();
        if (importer.ImportedCatalog is not Game[] updated)
            return;

        var added = updated.Length - catalog.Length;
        catalog = updated;
        RefreshPlatforms();
        RefreshLibrary();
        AddNotification("Importação da Steam", $"Jogos adicionados à biblioteca: {Math.Max(0, added)}.");
        QueueSteamDetails(importer.ImportedAppIds);
    }

    private async void ImportGogCollectionClicked(object sender, RoutedEventArgs e)
    {
        LibraryMenu.IsOpen = false;
        var importer = new GogImportWindow { Owner = this };
        if (importer.ShowDialog() != true || importer.Games is not { } collection)
            return;

        try
        {
            var (added, configured) = await Task.Run(() =>
            {
                GogGame[] installed;
                try
                {
                    installed = GogLocalLibrary.Scan();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    installed = [];
                }

                var byId = installed.ToDictionary(game => game.Id, StringComparer.Ordinal);
                return database.ImportGogGames(collection.Select(game => byId.TryGetValue(game.Id, out var local)
                    ? game with { Executable = local.Executable, Arguments = local.Arguments }
                    : game));
            });
            await ApplyGogImportAsync(added, configured);
            QueueImportedDetails(collection.Select(game => $"gog:{game.Id}"));
            AddNotification("Importação da GOG", $"Jogos na coleção: {collection.Length}. Adicionados à biblioteca: {added}.");
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            AddNotification("Importação da GOG", "Não foi possível salvar a coleção na biblioteca.");
        }
    }

    private async Task ApplyGogImportAsync(int added, string[] configured)
    {
        if (added > 0)
            await RefreshAfterLocalImportAsync(this);
        foreach (var id in configured)
            RefreshImportedGame(id);
    }

    private async void ImportGogClicked(object sender, RoutedEventArgs e)
    {
        LibraryMenu.IsOpen = false;
        ImportGogButton.IsEnabled = false;
        try
        {
            var (installed, added, configured) = await Task.Run(() =>
            {
                var games = GogLocalLibrary.Scan();
                var (count, paths) = database.ImportGogGames(games);
                return (games, count, paths);
            });
            await ApplyGogImportAsync(added, configured);
            QueueImportedDetails(installed.Select(game => $"gog:{game.Id}"));

            var message = installed.Length == 0 ? "Nenhuma instalação da GOG foi encontrada no Windows."
                : $"Jogos GOG encontrados: {installed.Length}. Adicionados à biblioteca: {added}.";
            AddNotification("Instalações da GOG", message);
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            AddNotification("Instalações da GOG", "Não foi possível detectar ou importar os jogos.");
        }
        finally
        {
            ImportGogButton.IsEnabled = true;
        }
    }

    private async void ImportEmulatorClicked(object sender, RoutedEventArgs e)
    {
        LibraryMenu.IsOpen = false;
        await ImportEmulatedGamesAsync(this);
    }

    private async Task ImportEmulatedGamesAsync(Window owner)
    {
        while (true)
        {
            var importer = new EmulatorImportWindow(database) { Owner = owner };
            if (importer.ShowDialog() != true)
                return;

            var (added, existing, missing, ids) = importer.Result;
            if (added > 0)
            {
                await RefreshAfterLocalImportAsync(owner);
                AddNotification("Importação de jogos emulados", $"Jogos adicionados à biblioteca: {added}.");
            }

            QueueImportedDetails(ids);
            var summary = $"Adicionados: {added}. Já cadastrados: {existing}. Arquivos ausentes: {missing}.";
            if (!ConfirmationDialog.Ask(owner, "Importação de jogos emulados",
                $"{summary}\n\nDeseja importar mais jogos emulados?"))
                return;
        }
    }

    private async Task RefreshAfterLocalImportAsync(Window owner)
    {
        try
        {
            var refreshed = await Task.Run(database.Load);
            var ids = catalog.Select(game => game.Id).ToHashSet(StringComparer.Ordinal);
            catalog = catalog.Concat(refreshed.Where(game => ids.Add(game.Id))).ToArray();
            RefreshPlatforms();
            RefreshLibrary();
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or JsonException)
        {
            MessageBox.Show(owner, "Os jogos foram salvos. Reabra o Stocollection para atualizar a biblioteca.", Title);
        }
    }

    private async void ConfigurePlatformsClicked(object sender, RoutedEventArgs e) =>
        await OpenEmulationSettingsAsync(showPlatforms: true, (sender as MenuItem)?.Tag as string);

    private async void ConfigureEmulatorsClicked(object sender, RoutedEventArgs e) =>
        await OpenEmulationSettingsAsync(showPlatforms: false, (sender as MenuItem)?.Tag as string);

    private async Task OpenEmulationSettingsAsync(bool showPlatforms, string? action)
    {
        LibraryMenu.IsOpen = false;
        var window = new EmulationSettingsWindow(database, showPlatforms) { Owner = this };
        window.FocusAction(action);
        window.ShowDialog();
        if (window.GameExecutablesChanged)
            await ReloadCatalogAsync(detailsOptions);
    }

    private async Task<SteamLocalScan> RefreshInstalledSteamAsync()
    {
        if (installedScan is { } running)
            return await running;

        installedScan = Task.Run(() => SteamLocalLibrary.Scan());
        UpdateSelectionSteamActions();
        try
        {
            var previous = installedSteam;
            installedSteam = await installedScan;
            SetValue(SteamInstallationStateProperty, installedSteam);
            lastInstalledScan = DateTimeOffset.UtcNow;
            if ((InstalledOnly.IsChecked == true || viewOptions.Sort == LibrarySort.Installed) &&
                (previous is null || previous.Games.Count != installedSteam.Games.Count ||
                 previous.Games.Keys.Any(id => !installedSteam.Games.ContainsKey(id))))
                RefreshLibrary();
            return installedSteam;
        }
        finally
        {
            installedScan = null;
            UpdateSelectionSteamActions();
        }
    }

    private async void DetectSteamClicked(object sender, RoutedEventArgs e)
    {
        LibraryMenu.IsOpen = false;
        detectingSteam = true;
        EnableDetailsActions(false);
        SteamDownloadStatus.Visibility = Visibility.Visible;
        SteamDownloadProgress.Visibility = Visibility.Collapsed;
        StopSteamDownloadButton.Visibility = Visibility.Collapsed;
        SteamDownloadFeedback.Text = "Verificando as bibliotecas Steam deste computador…";
        try
        {
            var scan = await RefreshInstalledSteamAsync();
            if (!scan.Found)
            {
                SteamDownloadFeedback.Text = "A Steam não foi encontrada neste computador.";
                return;
            }

            var result = await Task.Run(() =>
            {
                var changes = database.ImportSteam(scan.Games.Values.ToArray(), updateExisting: false);
                var related = changes.Added == 0 ? [] : database.Load().Where(game =>
                    SteamLibrary.TryGetAppId(game, out var id) && scan.Games.ContainsKey(id)).ToArray();
                return (changes.Added, Related: related);
            });
            if (result.Added > 0)
            {
                var existing = catalog.Select(game => game.Id).ToHashSet();
                catalog = catalog.Concat(result.Related.Where(game => !existing.Contains(game.Id))).ToArray();
                RefreshPlatforms();
                RefreshLibrary();
            }

            QueueSteamDetails(scan.Games.Keys);
            SteamDownloadFeedback.Text = $"Steam local · Instalados: {scan.Games.Count}. Adicionados: {result.Added}." +
                (scan.Partial ? " Algumas bibliotecas estavam indisponíveis." : "");
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            SteamDownloadFeedback.Text = "Não foi possível concluir a detecção dos jogos instalados.";
        }
        finally
        {
            AddNotification("Instalações da Steam", SteamDownloadFeedback.Text);
            EnableDetailsActions(true);
            StopSteamDownloadButton.Content = "Fechar";
            StopSteamDownloadButton.IsEnabled = true;
            StopSteamDownloadButton.Visibility = Visibility.Visible;
            detectingSteam = false;
            ScheduleImportedDetails();
        }
    }

    public static readonly DependencyProperty SteamInstallationStateProperty = DependencyProperty.Register(
        nameof(SteamInstallationState), typeof(object), typeof(MainWindow));

    public object? SteamInstallationState => GetValue(SteamInstallationStateProperty);

    private bool IsInstalled(Game? game) =>
        SteamLibrary.TryGetAppId(game, out var id) && installedSteam?.Games.ContainsKey(id) == true;

    private void PlayLocalClicked(object sender, RoutedEventArgs e)
    {
        var context = (sender as FrameworkElement)?.DataContext as Game ?? SelectionDetailsPanel.DataContext;
        if (context is not Game { CanLaunchLocally: true } game)
            return;

        try
        {
            var executable = GameMetadata.Get(game, "Executable");
            var arguments = GameMetadata.Get(game, "Arguments");
            var romPath = GameMetadata.Get(game, "RomPath");
            if (game.HasDiscs)
            {
                if (PickDisc(game) is not { } disc)
                    return;
                executable = disc.Executable;
                arguments = disc.Arguments;
                romPath = disc.Path;
                if (string.IsNullOrWhiteSpace(romPath) || string.IsNullOrWhiteSpace(executable))
                {
                    ConfirmationDialog.Acknowledge(this, "Disco indisponível",
                        "O disco selecionado precisa de um arquivo e de um executável de emulador.");
                    return;
                }
            }
            if (executable is null)
                return;
            if (game.Source == "gog")
            {
                if (GogLocalLibrary.ResolveRegisteredExecutable(game.ExternalId, executable) is not { } validated)
                {
                    MessageBox.Show(this, "O executável não foi validado na pasta de instalação registrada pela GOG.", Title);
                    return;
                }
                executable = validated;
            }

            if (romPath is not null)
            {
                if (!File.Exists(romPath))
                {
                    MessageBox.Show(this, "O arquivo do jogo não foi encontrado. Atualize seu caminho em Editar detalhes → Execução.", Title);
                    return;
                }
                arguments = EmulatorProfile.LaunchArguments(arguments, romPath);
            }
            using var process = Process.Start(new ProcessStartInfo(executable)
            {
                Arguments = arguments ?? "",
                WorkingDirectory = Path.GetDirectoryName(executable) ?? "",
                UseShellExecute = false
            });
            if (process is not null)
                _ = RecordGameLaunchAsync(game);
        }
        catch (Exception error) when (error is Win32Exception or SqliteException or IOException or InvalidOperationException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            MessageBox.Show(this, "Não foi possível iniciar o jogo. Confira o executável na seção Execução.", Title);
        }
    }

    private DiscLaunch? PickDisc(Game game)
    {
        var discs = database.ReadDiscLaunches(game.Id);
        if (discs.Length == 0)
        {
            ConfirmationDialog.Acknowledge(this, "Discos indisponíveis", "Nenhum disco foi encontrado para esta ficha.");
            return null;
        }

        var options = discs.Select(disc => new PrimaryGameOption(disc.Id,
            $"Disco {EmulatorProfile.DiscNumber(Path.GetFileNameWithoutExtension(disc.Path) ?? disc.Title) ?? disc.Order.ToString(CultureInfo.InvariantCulture)}",
            game.Platform, disc.Path ?? disc.Title)).ToArray();
        var dialog = new PrimaryGameDialog(this, options, heading: $"Jogar · {game.Title}",
            instructions: "Escolha qual disco abrir no emulador.", action: "Jogar");
        return dialog.ShowDialog() == true ? discs.FirstOrDefault(disc => disc.Id == dialog.SelectedId) : null;
    }

    private void CoverLaunchClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Game game } button)
            return;
        if (SteamLibrary.TryGetAppId(game, out _))
            SteamActionClicked(button, e);
        else
            PlayLocalClicked(button, e);
    }

    private async void SteamActionClicked(object sender, RoutedEventArgs e)
    {
        var context = (sender as FrameworkElement)?.DataContext as Game ?? SelectionDetailsPanel.DataContext;
        var game = context as Game;
        if (launchingSteam || !SteamLibrary.TryGetAppId(game, out var id))
            return;

        var install = sender is Button { Tag: string action } ? action == "Instalar" : !ReferenceEquals(sender, SelectionPlaySteamButton);
        launchingSteam = true;
        UpdateSelectionSteamActions();
        try
        {
            var scan = await RefreshInstalledSteamAsync();
            if (scan.Games.ContainsKey(id) != install)
            {
                var address = install ? SteamLocalLibrary.InstallAddress(id) : SteamLocalLibrary.LaunchAddress(id);
                using var steam = Process.Start(new ProcessStartInfo(address)
                {
                    UseShellExecute = true
                });
                if (!install && game is not null)
                    _ = RecordGameLaunchAsync(game);
            }
            else if (!install)
            {
                MessageBox.Show(this, "A instalação do jogo não foi localizada. Confira a biblioteca na Steam.", Title);
            }
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "Não foi possível abrir a Steam. Confira se o cliente está instalado no Windows.", Title);
        }
        finally
        {
            launchingSteam = false;
            UpdateSelectionSteamActions();
        }
    }

    private void OpenLibraryMenu(object sender, RoutedEventArgs e)
    {
        LibraryMenu.PlacementTarget = LibraryMenuButton;
        LibraryMenu.IsOpen = true;
    }

    private void LibraryMenuOpened(object sender, EventArgs e)
    {
        var visibility = EditorHost.Content is null ? Visibility.Visible : Visibility.Collapsed;
        LibraryNavigationMenu.Visibility = LibraryMaintenanceMenu.Visibility = visibility;
        SteamImportMenu.Visibility = GogImportMenu.Visibility = visibility;
        (LibraryNavigationMenu.IsVisible ? LibraryNavigationMenu : ConfigurationMenu).Focus();
    }

    private void LibraryMenuClosed(object sender, EventArgs e)
    {
        if (LibraryMenuButton.IsVisible && LibraryMenuButton.IsEnabled)
            LibraryMenuButton.Focus();
    }

    private async void OpenOptionsClicked(object sender, RoutedEventArgs e) => await OpenOptionsAsync();

    private async Task OpenOptionsAsync(bool showIntegrations = false)
    {
        LibraryMenu.IsOpen = false;
        var options = new LibraryOptionsWindow(database, detailsOptions, viewOptions, igdb,
            () => detailsDownload is not null, ImportEmulatedGamesAsync) { Owner = this };
        if (showIntegrations)
            options.SelectIntegrations();
        var reload = false;
        if (options.ShowDialog() == true && options.SavedOptions is { } saved)
        {
            var orderChanged = !saved.Order.SequenceEqual(detailsOptions.Order);
            coverSizeSaveTimer.Stop();
            detailsOptions = saved;
            viewOptions = options.SavedView;
            ApplyCoverOptions();
            UpdateLibrarySortButton();
            RefreshLibrary();
            reload = orderChanged;
        }
        if (reload || options.GameExecutablesChanged)
            await ReloadCatalogAsync(detailsOptions);
    }

    private async Task ReloadCatalogAsync(DetailsUpdateOptions options)
    {
        var previous = catalog.ToDictionary(game => game.Id);
        try
        {
            var refreshed = await Task.Run(database.Load);
            if (!detailsOptions.Order.SequenceEqual(options.Order))
                return;

            var byId = refreshed.ToDictionary(game => game.Id);
            catalog = catalog.Select(game => previous.TryGetValue(game.Id, out var original) &&
                ReferenceEquals(original, game) && byId.TryGetValue(game.Id, out var replacement)
                ? replacement with { IsFavorite = game.IsFavorite, Progress = game.Progress } : game).ToArray();

            RefreshPlatforms();
            RefreshLibrary();
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or JsonException)
        {
            MessageBox.Show(this, "Reabra o Stocollection para atualizar os campos exibidos.", Title);
        }
    }

    private async void UpdateMissingClicked(object sender, RoutedEventArgs e)
    {
        LibraryMenu.IsOpen = false;
        var gameId = ReferenceEquals(sender, UpdateGameDetailsButton) ? (SelectionDetailsPanel.DataContext as Game)?.Id : null;
        await RunDetailsDownload(gameId);
    }

    private async void UpdateReleaseDatesClicked(object sender, RoutedEventArgs e)
    {
        LibraryMenu.IsOpen = false;
        await RunDetailsDownload(null, releaseOnly: true);
    }

    private void EnableDetailsActions(bool enabled) =>
        SteamImportMenu.IsEnabled = GogImportMenu.IsEnabled = EmulatorImportMenu.IsEnabled =
            LibraryMaintenanceMenu.IsEnabled = SeparateUpdatesMenu.IsEnabled = UpdateGameDetailsButton.IsEnabled = enabled;

    private async void UpdateSeparatelyClicked(object sender, RoutedEventArgs e)
    {
        LibraryMenu.IsOpen = false;
        if (sender is not MenuItem { Tag: string action })
            return;
        await RunDetailsDownload(null, content: action == "Images" ? DetailsContent.Images : DetailsContent.Data,
            provider: DetailsUpdateOptions.Providers.Contains(action) ? action : null);
    }

    private void CheckImportedDetailsClicked(object sender, RoutedEventArgs e)
    {
        LibraryMenu.IsOpen = false;
        checkAllImportedDetails = true;
        ScheduleImportedDetails();
    }

    private void QueueSteamDetails(IEnumerable<uint> appIds)
    {
        var apps = appIds.ToHashSet();
        QueueImportedDetails(catalog.Where(game => game.Source == "steam" &&
            SteamLibrary.TryGetAppId(game, out var appId) && apps.Contains(appId)).Select(game => game.Id));
    }

    private void QueueImportedDetails(IEnumerable<string> ids)
    {
        pendingImportedDetails.UnionWith(ids);
        ScheduleImportedDetails();
    }

    private void ScheduleImportedDetails()
    {
        if (detailsDownload is not null || detectingSteam || (!checkAllImportedDetails && pendingImportedDetails.Count == 0))
            return;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            if (!IsVisible || detailsDownload is not null || detectingSteam ||
                (!checkAllImportedDetails && pendingImportedDetails.Count == 0))
                return;
            var imports = checkAllImportedDetails ? ImportedDetailsScope.All : ImportedDetailsScope.ForIds(pendingImportedDetails);
            checkAllImportedDetails = false;
            pendingImportedDetails.Clear();
            await RunDetailsDownload(null, imports: imports);
        }, DispatcherPriority.Background);
    }

    private async Task RunDetailsDownload(string? gameId, bool releaseOnly = false, bool startup = false,
        ImportedDetailsScope? imports = null, DetailsContent content = DetailsContent.Both, string? provider = null)
    {
        if (detailsDownload is not null || detectingSteam)
            return;

        using var cancellation = new CancellationTokenSource();
        detailsDownload = cancellation;
        UpdateMissingDetails.IsEnabled = UpdateGameDetailsButton.IsEnabled =
            DetectSteamMenuItem.IsEnabled = SeparateUpdatesMenu.IsEnabled = false;
        StopSteamDownloadButton.Content = "Parar";
        StopSteamDownloadButton.Visibility = Visibility.Visible;
        StopSteamDownloadButton.IsEnabled = true;
        SteamDownloadStatus.Visibility = SteamDownloadProgress.Visibility = Visibility.Visible;
        SteamDownloadProgress.IsIndeterminate = true;
        SteamDownloadFeedback.Text = startup ? "Verificando instalações da Steam…" : imports is not null
            ? "Verificando detalhes e imagens dos jogos importados…" : "Preparando a atualização da biblioteca…";
        var options = provider is null ? detailsOptions : detailsOptions with { Order = [provider], AutomaticFallback = false };
        var includeCovers = content != DetailsContent.Data;
        var markTested = viewOptions.MarkTestedFromSteamAchievements;
        var progress = new Progress<(string Source, SteamDownloadProgress Update)>(item =>
            ReportDetailsDownload(item.Source, item.Update));

        try
        {
            var accountSummary = "";
            if (startup)
            {
                await RefreshInstalledSteamAsync();
                var token = cancellation.Token;
                token.ThrowIfCancellationRequested();
                var ids = new HashSet<uint>();
                foreach (var game in catalog)
                    if (SteamLibrary.TryGetAppId(game, out var id))
                        ids.Add(id);
                SteamDownloadFeedback.Text = "Verificando dados da conta Steam…";
                pendingStartupSteamAccount = true;
                try
                {
                    var account = await Task.Run(async () =>
                    {
                        var summary = await SteamAccountSync.RunAsync(database, ids,
                            new CoverProgress(update => ((IProgress<(string, SteamDownloadProgress)>)progress)
                                .Report(("Conta Steam", update))), token);
                        token.ThrowIfCancellationRequested();
                        return (Summary: summary, Tested: markTested ? SteamAccountSync.MarkTestedFromSavedAccount(database) : []);
                    }, token);
                    accountSummary = account.Summary;
                    if (account.Tested.Length > 0)
                    {
                        ApplyAutomaticTested(account.Tested);
                        var total = account.Tested.Length;
                        accountSummary += total == 1 ? " 1 jogo marcado como Testado." : $" {total} jogos marcados como Testado.";
                        accountSummary = accountSummary.TrimStart();
                    }
                }
                finally
                {
                    pendingStartupSteamAccount = false;
                }
                if (!token.IsCancellationRequested && SelectionDetailsPanel.DataContext is Game selected)
                    _ = RefreshSelectedAccountStatsAsync(selected);
                RefreshHome();
            }
            SteamDownloadFeedback.Text = await Task.Run(async () =>
            {
                var token = cancellation.Token;
                if (releaseOnly)
                    return await SteamReleaseUpdate.RunAsync(database, new CoverProgress(update =>
                        ((IProgress<(string, SteamDownloadProgress)>)progress).Report(("Lançamentos Steam", update))), token);

                var attempted = new HashSet<string>();
                var coverProgress = new CoverProgress(update =>
                    ((IProgress<(string, SteamDownloadProgress)>)progress).Report(("Capas", update)));
                var covers = includeCovers ? await CoverDownload.CompleteAsync(database, gameId, attempted, coverProgress, token, imports) : 0;
                var result = content == DetailsContent.Images ? "" : await DetailsUpdate.RunAsync(database, options, gameId,
                    (source, onlyUncovered, report, ct) => source switch
                    {
                        "Steam" => SteamDetailsDownload.RunAsync(database, gameId, onlyUncovered, report, ct, imports, includeCovers),
                        "Wikidata" => CommunityDetailsDownload.RunAsync(database, gameId, onlyUncovered, report, ct, imports),
                        _ => igdb.RunAsync(database, gameId, onlyUncovered,
                            () => new WindowsCredentialStore(IgdbSetupWindow.CredentialTarget).Read(), report, ct, imports)
                    },
                    (source, update) => ((IProgress<(string, SteamDownloadProgress)>)progress).Report((source, update)), token, imports, includeCovers);
                string? coverMessage = null;
                if (includeCovers && !token.IsCancellationRequested)
                {
                    if (content != DetailsContent.Images)
                        covers += await CoverDownload.CompleteAsync(database, gameId, attempted, coverProgress, token, imports);
                    var extra = await CoverDownload.CompleteMissingAsync(database, gameId, imports,
                        officialSteam: content == DetailsContent.Images, options.UseSteamGridDb, coverProgress, token);
                    covers += extra.Count;
                    coverMessage = extra.Message;
                }

                var coverSummary = includeCovers && (covers > 0 || content == DetailsContent.Images)
                    ? $"Capas preenchidas: {covers}." : "";
                return string.Join(" ", new[] { accountSummary, result, coverSummary, coverMessage }
                    .Where(message => !string.IsNullOrEmpty(message)));
            });
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            SteamDownloadFeedback.Text = "Atualização interrompida. Os dados já salvos foram mantidos.";
        }
        catch (Exception error) when (error is SqliteException or JsonException or IOException or UnauthorizedAccessException)
        {
            SteamDownloadFeedback.Text = "Não foi possível concluir a atualização. Os dados já salvos foram mantidos.";
        }
        finally
        {
            if (releaseOnly)
                await ReloadCatalogAsync(detailsOptions);
            AddNotification(releaseOnly ? "Datas de lançamento" : imports is not null
                ? "Detalhes e imagens dos jogos importados" : "Atualização da biblioteca", SteamDownloadFeedback.Text);
            detailsDownload = null;
            UpdateMissingDetails.IsEnabled = DetectSteamMenuItem.IsEnabled = true;
            EnableDetailsActions(true);
            SteamDownloadProgress.Visibility = Visibility.Collapsed;
            StopSteamDownloadButton.Content = "Fechar";
            StopSteamDownloadButton.IsEnabled = true;
            ScheduleImportedDetails();
        }
    }

    private void ApplyAutomaticTested(string[] ids)
    {
        var markedIds = ids.ToHashSet(StringComparer.Ordinal);
        foreach (var game in catalog)
            if (markedIds.Contains(game.Id) && string.IsNullOrEmpty(game.Progress))
                game.Progress = LibraryDatabase.TestedProgress;

        if (SelectionDetailsPanel.DataContext is Game selected && markedIds.Contains(selected.Id))
        {
            loadingSelectionProgress = true;
            SelectionProgressStatus.SelectedItem = selected.Progress;
            loadingSelectionProgress = false;
        }
        RefreshLibrary();
    }

    private void ReportDetailsDownload(string source, SteamDownloadProgress progress)
    {
        if (detailsDownload is null)
            return;

        SteamDownloadProgress.Maximum = Math.Max(1, progress.Total);
        SteamDownloadProgress.Value = progress.Processed;
        SteamDownloadProgress.IsIndeterminate = progress.Total == 0;
        if (!detailsDownload.IsCancellationRequested)
            SteamDownloadFeedback.Text = progress.Total == 0 ? $"Consultando {source}…"
                : $"{source} · {progress.Processed} de {progress.Total} jogos";

        if (progress.Cover is { } cover)
            ApplyCoverUpdate(cover);

        if (progress.CommunityUpdate is { } profile)
        {
            RefreshImportedGame(profile.GameId);
        }
        if (progress.Update is not { } update)
            return;

        RefreshImportedGame(update.GameId);
    }

    private void RefreshImportedGame(string id)
    {
        var index = Array.FindIndex(catalog, game => game.Id == id);
        if (index < 0)
            return;
        try
        {
            if (database.ReadGame(id, detailsOptions.Order) is { } updated)
                ReplaceGame(index, catalog[index], updated);
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or JsonException)
        {
        }
    }

    private void ApplyCoverUpdate(CoverUpdate cover)
    {
        var index = Array.FindIndex(catalog, game => game.Id == cover.GameId);
        if (index < 0 || catalog[index].CoverOverride)
            return;
        var current = catalog[index];
        if (current.CoverFile != cover.Filename)
            ReplaceGame(index, current, current with { CoverFile = cover.Filename });
    }

    private sealed class CoverProgress(Action<SteamDownloadProgress> report) : IProgress<SteamDownloadProgress>
    {
        public void Report(SteamDownloadProgress value) => report(value);
    }

    private void ReplaceGame(int index, Game current, Game updated)
    {
        catalog[index] = updated;

        if (Games.ItemsSource is not ObservableCollection<Game> visible)
            return;

        var visibleIndex = visible.IndexOf(current);
        if (visibleIndex < 0)
            return;

        var wasSelected = Games.SelectedItems.Contains(current);
        visible[visibleIndex] = updated;
        if (wasSelected && !Games.SelectedItems.Contains(updated))
            Games.SelectedItems.Add(updated);

        if (current.Title != updated.Title || GameMetadata.Get(current, "SortTitle") != GameMetadata.Get(updated, "SortTitle") ||
            current.IsHidden != updated.IsHidden || current.Progress != updated.Progress || current.IsFavorite != updated.IsFavorite ||
            ((viewOptions.Sort is LibrarySort.ReleaseDate or LibrarySort.ReleaseDateAscending) &&
                (current.ReleaseDate != updated.ReleaseDate ||
                GameMetadata.Get(current, "ContentType") != GameMetadata.Get(updated, "ContentType") ||
                GameMetadata.Get(current, "ReleaseStatus") != GameMetadata.Get(updated, "ReleaseStatus"))) ||
            (viewOptions.Sort == LibrarySort.Platform && current.Platform != updated.Platform))
            RefreshLibrary();
    }

    private void StopSteamDownloadClicked(object sender, RoutedEventArgs e)
    {
        if (detailsDownload is null)
        {
            SteamDownloadStatus.Visibility = Visibility.Collapsed;
            return;
        }

        detailsDownload.Cancel();
        StopSteamDownloadButton.IsEnabled = false;
        SteamDownloadFeedback.Text = "Interrompendo o download…";
    }

    private void CoverGridSizeChanged(object sender, SizeChangedEventArgs e) => UpdateCoverGrid();

    private void CoverScaleChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateCoverGrid();
        if (loadingLibrary || e.NewValue == viewOptions.CoverSize)
            return;

        viewOptions = viewOptions with { CoverSize = e.NewValue };
        coverSizeSaveTimer.Stop();
        coverSizeSaveTimer.Start();
    }

    private void SavePendingCoverSize()
    {
        if (!coverSizeSaveTimer.IsEnabled)
            return;

        coverSizeSaveTimer.Stop();
        try
        {
            database.SaveCoverSize(viewOptions.CoverSize);
            CoverScale.ClearValue(ToolTipProperty);
        }
        catch (SqliteException)
        {
            CoverScale.ToolTip = "Não foi possível salvar o tamanho das capas.";
        }
    }

    private void OpenSortMenuClicked(object sender, RoutedEventArgs e)
    {
        var menu = SortLibraryButton.ContextMenu;
        menu.PlacementTarget = SortLibraryButton;
        menu.IsOpen = true;
    }

    private void SortLibraryClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: LibrarySort sort } || sort == viewOptions.Sort)
            return;

        try
        {
            database.SaveLibrarySort(sort);
            viewOptions = viewOptions with { Sort = sort };
            UpdateLibrarySortButton();
            RefreshLibrary();
        }
        catch (SqliteException)
        {
            MessageBox.Show(this, "Não foi possível salvar a ordenação da biblioteca.", Title);
        }
    }

    private void UpdateLibrarySortButton()
    {
        var label = LibraryViewOptions.SortChoices[viewOptions.Sort];
        SortLibraryLabel.Text = label;
        System.Windows.Automation.AutomationProperties.SetName(SortLibraryButton, $"Ordenar por {label}");
        foreach (var item in SortLibraryButton.ContextMenu.Items.OfType<MenuItem>())
            item.IsChecked = Equals(item.Tag, viewOptions.Sort);
    }

    private void ApplyCoverOptions()
    {
        SetValue(CoverInformationProperty, viewOptions.Information ?? new CoverInformation());
        LibrarySidebar.Visibility = viewOptions.ShowSidebar ? Visibility.Visible : Visibility.Collapsed;
        UpdateLibrarySidebarWidth();
        CoverScale.Value = viewOptions.CoverSize;
        UpdateCoverGrid();
    }

    private void UpdateCoverGrid()
    {
        if (Games is null || CoverScale is null)
            return;

        const double horizontalPadding = 24;
        var information = CoverInformation;
        var metadataRows = (information.Platform ? 1 : 0) + (information.Progress ? 1 : 0) +
            (information.ReleaseYear ? 1 : 0) + (information.Developer ? 1 : 0);
        var captionAndPadding = 21 + (information.Title ? 45 : 0) +
            metadataRows * 18 + (!information.Title && metadataRows > 0 ? 7 : 0);
        var viewport = Games.ActualWidth - SystemParameters.VerticalScrollBarWidth;
        if (viewport <= horizontalPadding)
            return;

        var columns = Math.Max(1, (int)(viewport / (CoverScale.Value + horizontalPadding)));
        var itemWidth = Math.Floor(viewport / columns);
        var pictureWidth = itemWidth - horizontalPadding;
        var pictureHeight = Math.Floor(pictureWidth * (viewOptions.SquareCovers ? 1 : 1.5));
        SetValue(CoverImageSizeProperty, new Size(pictureWidth, pictureHeight));
        var switchCoverHeight = viewOptions.SquareCovers ? pictureHeight : Math.Floor(pictureWidth * 8 / 5);
        SetValue(SwitchCoverHeightProperty, switchCoverHeight);
        SetValue(CoverCardSizeProperty, new Size(itemWidth, switchCoverHeight + captionAndPadding));
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (loadingLibrary || updatingFilters || ActiveFilters is null)
            return;

        RefreshLibrary();
    }

    private void LibrarySizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateLibrarySidebarWidth();
        if (SidebarNavigationScroll is not null)
            SidebarNavigationScroll.MaxHeight = Math.Min(520, Library.ActualHeight * 0.68);
        if (SelectionDetailsPanel is not null)
            UpdateSelectionDetailsWidth();
    }

    private void UpdateLibrarySidebarWidth()
    {
        if (LibrarySidebar is not null)
            LibrarySidebar.Width = Math.Clamp(Library.ActualWidth * 0.16, 190, 270);
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (loadingLibrary)
            return;
        searchTimer.Stop();
        searchTimer.Start();
    }

    private void SearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Search.Text.Length > 0)
        {
            Search.Clear();
            RefreshLibrary();
            e.Handled = true;
        }
        else if (e.Key is Key.Down or Key.Enter && (searchTimer.IsEnabled || Games.HasItems))
        {
            if (searchTimer.IsEnabled)
                RefreshLibrary();
            if (Games.Items.Count > 0 && Games.SelectedItem is null)
                Games.SelectedIndex = 0;
            var list = SidebarGames.IsVisible ? SidebarGames : Games;
            if (list.SelectedItem is Game game)
            {
                list.ScrollIntoView(game);
                list.UpdateLayout();
                (list.ItemContainerGenerator.ContainerFromItem(game) as ListBoxItem)?.Focus();
            }
            e.Handled = true;
        }
    }

    private void OpenSidebarFilters(object sender, RoutedEventArgs e)
    {
        SidebarFiltersPopup.IsOpen = !SidebarFiltersPopup.IsOpen;
        if (SidebarFiltersPopup.IsOpen)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (SidebarFiltersPopup.IsOpen)
                    SidebarFiltersPopup.Child.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
            });
    }

    private void SidebarFiltersKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;
        SidebarFiltersPopup.IsOpen = false;
        LibraryFiltersButton.Focus();
        e.Handled = true;
    }

    private void RefreshLibrary()
    {
        searchTimer.Stop();
        var platforms = PlatformFilters.SelectedItems.Cast<string>().ToHashSet();
        var progress = ProgressFilters.SelectedItems.Cast<string>().ToHashSet();
        var favoritesOnly = FavoritesOnly.IsChecked == true;
        var hiddenOnly = HiddenOnly.IsChecked == true;
        var installedOnly = InstalledOnly.IsChecked == true;
        var query = Search.Text.Trim();
        var recentRanks = navigationFilter == "recent"
            ? libraryNavigation.Recent.Select((id, rank) => (id, rank)).ToDictionary(item => item.id, item => item.rank)
            : null;
        var activeList = navigationFilter?.StartsWith("list:", StringComparison.Ordinal) == true
            ? libraryNavigation.Lists.FirstOrDefault(list => list.Name == navigationFilter[5..]) : null;
        var listIds = activeList?.GameIds.ToHashSet(StringComparer.Ordinal);
        var selectedIds = Games.SelectedItems.Cast<Game>().Select(game => game.Id).ToHashSet();
        var filtered = catalog.Where(game =>
            game.IsHidden == hiddenOnly &&
            (platforms.Count == 0 || platforms.Contains(game.Platform)) &&
            (progress.Count == 0 || progress.Contains(game.Progress ?? NoProgress)) &&
            (!favoritesOnly || game.IsFavorite) &&
            (!installedOnly || IsInstalled(game)) &&
            (recentRanks is null || recentRanks.ContainsKey(game.Id)) &&
            (listIds is null || listIds.Contains(game.Id)) &&
            (query.Length == 0 || SearchComparison.IndexOf(game.Title, query,
                CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0));
        var matches = (viewOptions.Sort switch
        {
            LibrarySort.Installed => GameCatalog.Order(filtered, LibrarySort.Title).OrderByDescending(IsInstalled),
            LibrarySort.Playlists => OrderByPlaylists(filtered),
            _ when recentRanks is not null => filtered.OrderBy(game => recentRanks[game.Id]),
            _ => GameCatalog.Order(filtered, viewOptions.Sort)
        }).ToArray();

        Games.ItemsSource = new ObservableCollection<Game>(matches);
        foreach (var game in matches)
            if (selectedIds.Contains(game.Id) && !Games.SelectedItems.Contains(game))
                Games.SelectedItems.Add(game);
        EmptyState.Text = catalogError ?? "Nenhum jogo encontrado.";
        EmptyState.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ResultCount.Text = matches.Length == 1 ? "1 jogo" : $"{matches.Length} jogos";
        var chips = new List<FilterChip>();
        foreach (var platform in platforms)
            chips.Add(new(platform, () => PlatformFilters.SelectedItems.Remove(platform)));
        foreach (var status in progress)
            chips.Add(new(status, () => ProgressFilters.SelectedItems.Remove(status)));
        if (favoritesOnly)
            chips.Add(new("Só favoritos", () => FavoritesOnly.IsChecked = false));
        if (hiddenOnly)
            chips.Add(new("Só ocultos", () => HiddenOnly.IsChecked = false));
        if (installedOnly)
            chips.Add(new("Só instalados", () => InstalledOnly.IsChecked = false));
        if (navigationFilter is not null)
            chips.Add(new(activeList?.Name ?? "Recentes", () =>
            {
                navigationFilter = null;
                RefreshLibrary();
            }));
        ActiveFilters.ItemsSource = chips;
        ClearFilters.IsEnabled = chips.Count > 0;
        UpdateSidebarNavigation();
        LibraryFiltersButton.Content = chips.Count == 0 ? "Filtros ▾" : $"Filtros ({chips.Count}) ▾";
        QueueSelectionDetails();
        RefreshHome();
    }

    private void RemoveFilterClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: FilterChip chip })
            chip.Remove();
    }

    private void ClearFiltersClicked(object sender, RoutedEventArgs e)
    {
        ApplyLibraryShortcut(null);
    }

    private void LibraryShortcutClicked(object sender, RoutedEventArgs e)
    {
        if (!loadingLibrary && sender is Button { Tag: string shortcut })
            ApplyLibraryShortcut(shortcut);
    }

    private void ApplyLibraryShortcut(string? shortcut)
    {
        updatingFilters = true;
        PlatformFilters.UnselectAll();
        ProgressFilters.UnselectAll();
        FavoritesOnly.IsChecked = false;
        HiddenOnly.IsChecked = false;
        InstalledOnly.IsChecked = false;
        FavoritesOnly.IsChecked = shortcut == "favorites";
        navigationFilter = shortcut == "recent" || shortcut?.StartsWith("list:", StringComparison.Ordinal) == true ? shortcut : null;
        if (shortcut?.StartsWith("status:", StringComparison.Ordinal) == true)
            ProgressFilters.SelectedItems.Add(shortcut[7..]);
        if (shortcut?.StartsWith("platform:", StringComparison.Ordinal) == true)
            PlatformFilters.SelectedItems.Add(ConsolePlatforms.Normalize(shortcut[9..]));
        updatingFilters = false;
        RefreshLibrary();
    }

    private sealed record FilterChip(string Label, Action Remove)
    {
        public string RemoveLabel => $"Remover filtro {Label}";
    }

    private void GameClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Game game })
            OpenGame(game);
    }

    private async void GameContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement { DataContext: Game game } } menu)
            return;

        menu.DataContext = game;
        foreach (var item in menu.Items.OfType<MenuItem>().Where(item => item.Tag is Game[] or "GameLists" or "ChangeDuplicatePrimary" or "UngroupDiscs").ToArray())
            menu.Items.Remove(item);

        var multiple = Games.SelectedItems.Count > 1 && Games.SelectedItems.Contains(game);
        foreach (var item in menu.Items.OfType<MenuItem>())
            item.Visibility = multiple ? Visibility.Collapsed : Visibility.Visible;
        var install = menu.Items.OfType<MenuItem>().First(item => item.Tag is "InstallSteamMenuItem");
        install.Visibility = Visibility.Collapsed;
        if (multiple)
        {
            var selection = Games.SelectedItems.Cast<Game>().ToArray();
            AddSelectionActions(menu, selection);
            AddGameListMenu(menu, selection);
            return;
        }

        AddGameListMenu(menu, [game]);
        if (game.HasDuplicates)
        {
            var change = new MenuItem
            {
                Header = "Trocar jogo primário",
                Style = (Style)FindResource("GameContextMenuItem"),
                Tag = "ChangeDuplicatePrimary"
            };
            change.Click += async (_, _) => await ChangePrimaryFromContextAsync(game);
            menu.Items.Add(change);
        }
        if (game.HasDiscs)
        {
            var ungroup = new MenuItem
            {
                Header = "Separar discos",
                Style = (Style)FindResource("GameContextMenuItem"),
                Tag = "UngroupDiscs"
            };
            ungroup.Click += async (_, _) =>
            {
                if (ConfirmationDialog.Ask(this, "Separar discos", "Voltar a exibir cada disco em sua própria ficha?",
                    "Separar", "Cancelar"))
                    await ApplyDuplicateChangeAsync(() => database.UngroupDiscs(game.Id));
            };
            menu.Items.Add(ungroup);
        }
        if (!SteamLibrary.TryGetAppId(game, out var id))
            return;

        var scan = installedSteam;
        if (scan is null || DateTimeOffset.UtcNow - lastInstalledScan > TimeSpan.FromSeconds(5))
            scan = await RefreshInstalledSteamAsync();

        if (menu.IsOpen && ReferenceEquals(menu.DataContext, game) && !scan.Games.ContainsKey(id) &&
            !menu.Items.OfType<MenuItem>().Any(item => item.Tag is Game[]))
            install.Visibility = Visibility.Visible;
    }

    private Game? multiSelectionAnchor;

    private void GameSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var count = Games.SelectedItems.Count;
        SelectedCount.Text = count == 1 ? "1 selecionado" : $"{count} selecionados";
        SelectedCount.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (count < 2)
            multiSelectionAnchor = null;
        else if (e.AddedItems.OfType<Game>().LastOrDefault() is { } added)
            multiSelectionAnchor = added;
        QueueSelectionDetails();
        if (SidebarGames is null || syncingSidebarSelection)
            return;

        SyncGameSelection(SidebarGames, e);
    }

    private void SidebarSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncingSidebarSelection || Games is null || !SidebarGames.IsVisible)
            return;
        SyncGameSelection(Games, e);
    }

    private void SyncGameSelection(ListBox target, SelectionChangedEventArgs e)
    {
        syncingSidebarSelection = true;
        try
        {
            foreach (var game in e.RemovedItems)
                target.SelectedItems.Remove(game);
            foreach (var game in e.AddedItems)
                if (target.Items.Contains(game) && !target.SelectedItems.Contains(game))
                    target.SelectedItems.Add(game);
            if (target.IsVisible && e.AddedItems.Count > 0 && e.AddedItems[^1] is Game added &&
                target.SelectedItems.Contains(added) && (target != Games || Games.SelectedItems.Count == 1))
                KeepSelectedGameVisible(target, added);
        }
        finally
        {
            syncingSidebarSelection = false;
        }
    }

    private void RestoreMultiSelectionViewport()
    {
        if (multiSelectionAnchor is not { } anchor)
            return;

        _ = Dispatcher.InvokeAsync(() =>
        {
            if (ReferenceEquals(multiSelectionAnchor, anchor) && Games.IsVisible &&
                Games.SelectedItems.Count > 1 && Games.SelectedItems.Contains(anchor))
            {
                multiSelectionAnchor = null;
                KeepSelectedGameVisible(Games, anchor);
            }
        }, DispatcherPriority.ContextIdle);
    }

    private static void KeepSelectedGameVisible(ListBox list, Game game)
    {
        if (list.ItemContainerGenerator.ContainerFromItem(game) is not ListBoxItem)
        {
            list.ScrollIntoView(game);
            list.UpdateLayout();
        }
        if (list.ItemContainerGenerator.ContainerFromItem(game) is not ListBoxItem item)
            return;

        DependencyObject? ancestor = item;
        while (ancestor is not null && ancestor is not ScrollContentPresenter)
            ancestor = VisualTreeHelper.GetParent(ancestor);
        if (ancestor is not ScrollContentPresenter { ActualHeight: > 0 } viewport)
            return;

        var top = item.TranslatePoint(new Point(), viewport).Y;
        var bottom = top + item.ActualHeight;
        if (top >= -0.5 && (bottom <= viewport.ActualHeight + 0.5 ||
            (item.ActualHeight > viewport.ActualHeight && top <= 0.5)))
            return;

        if (VirtualizingPanel.GetScrollUnit(list) == ScrollUnit.Pixel &&
            viewport.TemplatedParent is ScrollViewer scroll)
        {
            var offset = top < 0 || item.ActualHeight > viewport.ActualHeight ? top : bottom - viewport.ActualHeight;
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset + offset);
        }
        else
            item.BringIntoView();
    }

    private void LibraryGameRightClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { IsSelected: false, Content: Game game } item &&
            ItemsControl.ItemsControlFromItemContainer(item) is ListBox list)
            list.SelectedItem = game;
    }

    private void SidebarGameDoubleClicked(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject element &&
            ItemsControl.ContainerFromElement(SidebarGames, element) is ListBoxItem { Content: Game game })
            OpenGame(game);
    }

    private void SidebarKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && SidebarGames.SelectedItem is Game game)
        {
            OpenGame(game);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SidebarGames.UnselectAll();
            e.Handled = true;
        }
    }

    private void AddSelectionActions(ContextMenu menu, Game[] selection)
    {
        var style = (Style)FindResource("GameContextMenuItem");
        MenuItem CreateItem(string label, Action? action = null)
        {
            var item = new MenuItem { Header = label, Style = style, Tag = selection };
            if (action is not null)
                item.Click += (_, _) => action();
            return item;
        }

        var heading = CreateItem($"{selection.Length} jogos selecionados");
        heading.IsEnabled = false;
        menu.Items.Add(heading);
        var merge = CreateItem("Mesclar jogos");
        merge.Click += async (_, _) => await MergeSelectionAsync(selection);
        menu.Items.Add(merge);
        if (CanGroupDiscs(selection))
        {
            var discs = CreateItem("Agrupar discos");
            discs.Click += async (_, _) => await GroupDiscSelectionAsync(selection);
            menu.Items.Add(discs);
        }

        var favorites = CreateItem("Favoritos");
        if (selection.Any(game => !game.IsFavorite))
            favorites.Items.Add(CreateItem("Adicionar aos favoritos", () => UpdateSelection(selection, favorite: true)));
        if (selection.Any(game => game.IsFavorite))
            favorites.Items.Add(CreateItem("Remover dos favoritos", () => UpdateSelection(selection, favorite: false)));
        menu.Items.Add(favorites);

        var progress = CreateItem("Progresso");
        foreach (var status in LibraryDatabase.ProgressOptions)
            progress.Items.Add(CreateItem(status, () => UpdateSelection(selection, progress: status)));
        menu.Items.Add(progress);

        var restore = selection.All(game => game.IsHidden);
        menu.Items.Add(CreateItem(restore ? "Restaurar jogos" : "Ocultar jogos",
            () => UpdateSelection(selection, hidden: !restore)));
    }

    private void UpdateSelection(Game[] selection, bool? favorite = null, string? progress = null, bool? hidden = null)
    {
        var ids = selection.Select(game => game.Id).ToHashSet();
        try
        {
            database.UpdateSelectedGames(ids, favorite, progress, hidden);
            for (var index = 0; index < catalog.Length; index++)
            {
                var game = catalog[index];
                if (!ids.Contains(game.Id))
                    continue;

                game.IsFavorite = favorite ?? game.IsFavorite;
                game.Progress = progress ?? game.Progress;
                if (hidden is bool value)
                    catalog[index] = game with { IsHidden = value };
            }
            RefreshLibrary();
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            MessageBox.Show(this, "Não foi possível atualizar os jogos selecionados.", Title);
        }
    }

    private void GameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.OriginalSource is ListBoxItem { Content: Game game })
        {
            OpenGame(game);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && Games.SelectedItems.Count > 0)
        {
            Games.UnselectAll();
            e.Handled = true;
        }
    }

    private void OpenGame(Game game)
    {
        RememberGame(game);
        explicitSelectionDetailsId = game.Id;
        homeDetailsGameId = Games.Items.Contains(game) ? null : game.Id;
        if (Games.SelectedItems.Count > 1 || homeDetailsGameId is not null)
            Games.UnselectAll();
        if (homeDetailsGameId is null)
            Games.SelectedItem = game;
        UpdateSelectionDetails();
    }
    private void OpenHowLongToBeatClicked(object sender, RoutedEventArgs e)
    {
        if (SelectionDetailsPanel.DataContext is not Game game)
            return;

        var address = HowLongToBeat.GamePage(GameMetadata.Get(game, "HowLongToBeat")) ??
            selectionTimes.GetValueOrDefault(TimesKey(game)).Page ?? HowLongToBeat.Search(game.Title);
        new GameMediaWindow($"How Long to Beat · {game.Title}", address, null, null) { Owner = this }.ShowDialog();
    }

    private void OpenStoreLinkClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: StoreMedia media })
            return;

        if (media.Kind == "local-img" && SelectionDetailsPanel.DataContext is Game game &&
            LocalGameImages.Files(game).Select(file => LocalGameImages.ToUri(game, file))
                .FirstOrDefault(uri => uri.AbsoluteUri == media.Url) is { } local)
        {
            if (CoverImageConverter.TryReadImage(local.LocalPath, 1600) is not { } bitmap)
            {
                MessageBox.Show(this, "Não foi possível abrir a imagem local.", Title);
                return;
            }

            new Window
            {
                Owner = this, Title = media.Title, Width = 940, Height = 620, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = Background,
                Content = new Image { Source = bitmap, Margin = new Thickness(12) }
            }.ShowDialog();
            return;
        }

        if (StoreProfile.WebUrl(media.Url) is not { } url)
            return;

        var address = new Uri(url);
        Uri? attribution = null;
        var element = media.Kind == "img" ? "img" : Path.GetExtension(address.AbsolutePath).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".avif" or ".svg" => "img",
            ".mp4" or ".webm" => "video",
            _ => null
        };
        if (address.Host == "commons.wikimedia.org" &&
            address.AbsolutePath.StartsWith("/wiki/File:", StringComparison.Ordinal) && media.Thumbnail is not null)
        {
            attribution = address;
            address = new Uri("https://commons.wikimedia.org/wiki/Special:FilePath/" +
                address.AbsolutePath["/wiki/File:".Length..]);
            element = "img";
        }

        if (element is not null ? GameMediaWindow.IsImageHost(address) : GameMediaWindow.IsEmbeddedPage(address))
        {
            new GameMediaWindow(media.Title, address, element, attribution) { Owner = this }.ShowDialog();
            return;
        }

        try
        {
            using var browser = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            MessageBox.Show(this, "Não foi possível abrir o link no navegador.", Title);
        }
    }

    private async void FindManual(Game game)
    {
        manualLookup?.Cancel();
        GameManualSection.Visibility = Visibility.Collapsed;
        GameManualFeedback.Text = "";
        if (game.Overrides.ContainsKey("Manuals") || !SteamLibrary.TryGetAppId(game, out var appId))
            return;

        using var lookup = new CancellationTokenSource();
        manualLookup = lookup;
        try
        {
            await Task.Delay(250, lookup.Token);
            if (!SteamManual.HasValidPdf(appId) && !manuals.ContainsKey(appId))
                manuals[appId] = await SteamManual.FindAsync(appId, lookup.Token);

            if (!lookup.IsCancellationRequested && IsCurrentManual(appId))
                ShowManualButton(appId);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
        }
        finally
        {
            if (manualLookup == lookup)
                manualLookup = null;
        }
    }

    private bool IsCurrentManual(uint appId) =>
        SelectionDetailsPanel.IsVisible &&
        SelectionDetailsPanel.DataContext is Game game && !game.Overrides.ContainsKey("Manuals") &&
        SteamLibrary.TryGetAppId(game, out var current) && current == appId;

    private void ShowManualButton(uint appId)
    {
        var local = SteamManual.HasValidPdf(appId);
        GameManualSection.Visibility = local || manuals.GetValueOrDefault(appId) is not null
            ? Visibility.Visible : Visibility.Collapsed;
        GameManualButton.IsEnabled = !manualsDownloading.Contains(appId);
        GameManualButton.Content = !GameManualButton.IsEnabled ? "Baixando o manual…"
            : local ? "Abrir manual (PDF)" : "Baixar e abrir manual";
    }

    private async void OpenManualClicked(object sender, RoutedEventArgs e)
    {
        if (!SteamLibrary.TryGetAppId(SelectionDetailsPanel.DataContext as Game, out var appId) || !manualsDownloading.Add(appId))
            return;

        var path = SteamManual.LocalPath(appId);
        ShowManualButton(appId);
        GameManualFeedback.Text = "";
        try
        {
            if (!SteamManual.HasValidPdf(appId))
            {
                GameManualFeedback.Text = "Buscando o manual…";
                var source = manuals.GetValueOrDefault(appId) ??
                    await SteamManual.FindAsync(appId, CancellationToken.None);
                if (source is not null)
                {
                    GameManualFeedback.Text = "Baixando o manual…";
                    await SteamManual.DownloadAsync(appId, source, CancellationToken.None);
                }
            }

            using var pdf = SteamManual.OpenValidPdf(appId);
            if (!IsCurrentManual(appId))
                return;
            if (pdf is null)
            {
                GameManualFeedback.Text = "Manual indisponível ou inválido.";
                return;
            }

            using var viewer = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            GameManualFeedback.Text = "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException
            or OperationCanceledException or InvalidDataException or Win32Exception)
        {
            if (IsCurrentManual(appId))
                GameManualFeedback.Text = "Não foi possível baixar ou abrir o manual. Tente novamente.";
        }
        finally
        {
            manualsDownloading.Remove(appId);
            if (IsCurrentManual(appId))
                ShowManualButton(appId);
        }
    }

    private void OpenGameMenuClicked(object sender, RoutedEventArgs e)
    {
        if (SelectionDetailsPanel.DataContext is not Game game)
            return;

        ToggleHiddenButton.Content = game.IsHidden ? "Restaurar jogo" : "Ocultar jogo";
        DeleteGameButton.Visibility = game.CanDelete ? Visibility.Visible : Visibility.Collapsed;
        GameManageMenu.IsOpen = true;
    }

    private void GameMenuOpened(object sender, EventArgs e) => ToggleHiddenButton.Focus();

    private void GameMenuKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;

        GameManageMenu.IsOpen = false;
        ManageGameButton.Focus();
        e.Handled = true;
    }

    private void ToggleHiddenClicked(object sender, RoutedEventArgs e)
    {
        GameManageMenu.IsOpen = false;
        if (SelectionDetailsPanel.DataContext is not Game game)
            return;

        try
        {
            database.SetHidden(game.Id, !game.IsHidden);
            var index = Array.FindIndex(catalog, item => item.Id == game.Id);
            ReplaceGame(index, game, game with { IsHidden = !game.IsHidden });
            Games.UnselectAll();
            RefreshLibrary();
        }
        catch (Exception error) when (error is SqliteException or InvalidDataException)
        {
            MessageBox.Show(this, "Não foi possível alterar a visibilidade do jogo.", Title);
        }
    }

    private void DeleteGameClicked(object sender, RoutedEventArgs e)
    {
        GameManageMenu.IsOpen = false;
        if (SelectionDetailsPanel.DataContext is not Game { CanDelete: true } game ||
            !ConfirmationDialog.Ask(this, "Excluir jogo",
                $"Excluir \"{game.Title}\" da biblioteca? Os arquivos do jogo serão mantidos.", "Excluir", "Cancelar"))
            return;

        try
        {
            if (!database.DeleteManualGame(game.Id))
            {
                MessageBox.Show(this, "Este jogo não pode ser excluído da biblioteca.", Title);
                return;
            }

            catalog = catalog.Where(item => item.Id != game.Id).ToArray();
            RefreshPlatforms();
            Games.UnselectAll();
            RefreshLibrary();
        }
        catch (SqliteException)
        {
            MessageBox.Show(this, "Não foi possível excluir o jogo da biblioteca.", Title);
        }
    }

    private void BackClicked(object sender, RoutedEventArgs e)
    {
        if (EditorHost.Content is EditGameView editor)
            editor.Cancel();
    }

    private void RefreshPlatforms()
    {
        var selected = PlatformFilters.SelectedItems.Cast<string>().ToArray();
        var platforms = catalog.Select(game => game.Platform).Distinct().OrderBy(platform => platform).ToArray();
        updatingFilters = true;
        PlatformFilters.ItemsSource = platforms;
        foreach (var platform in selected.Where(platforms.Contains))
            PlatformFilters.SelectedItems.Add(platform);
        updatingFilters = false;
    }

    private async Task MergeSelectionAsync(Game[] selection)
    {
        if (DuplicateGamesWindow.ContainsDifferentDiscs(selection))
        {
            await GroupDiscSelectionAsync(selection);
            return;
        }

        if (selection.Any(game => game.HasDiscs))
        {
            ConfirmationDialog.Acknowledge(this, "Discos já agrupados",
                "Use Separar discos no menu de contexto antes de mesclar essas fichas com outras.");
            return;
        }

        var existingGroups = selection.Count(game => game.HasDuplicates);
        if (existingGroups > 1)
        {
            ConfirmationDialog.Acknowledge(this, "Mesclagens existentes",
                "Desfaça uma das mesclagens na tela Mesclar jogos duplicados antes de juntar os grupos.");
            return;
        }

        var options = selection.Where(game => existingGroups == 0 || game.HasDuplicates)
            .Select(PrimaryGameOption.FromGame).ToArray();
        var dialog = new PrimaryGameDialog(this, options);
        if (dialog.ShowDialog() != true || dialog.SelectedId is not { } primary)
            return;

        await ApplyDuplicateChangeAsync(() => database.MergeDuplicates(primary,
            selection.Where(game => game.Id != primary).Select(game => game.Id)));
    }

    private static bool CanGroupDiscs(Game[] selection) => selection.Length > 1 &&
        selection.All(game => game.Source is "emulator" or "emulation" && !game.HasDuplicates &&
            !string.IsNullOrWhiteSpace(GameMetadata.Get(game, "RomPath"))) &&
        selection.Select(game => game.Platform).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1 &&
        selection.Select(game => GameMetadata.Get(game, "RomPath")).Distinct(StringComparer.OrdinalIgnoreCase).Count() == selection.Length;

    private async Task GroupDiscSelectionAsync(Game[] selection)
    {
        if (!CanGroupDiscs(selection))
        {
            ConfirmationDialog.Acknowledge(this, "Agrupar discos",
                "Selecione arquivos diferentes da mesma plataforma que ainda estejam em fichas separadas.");
            return;
        }
        var ordered = selection.OrderBy(game =>
        {
            var filename = Path.GetFileNameWithoutExtension(GameMetadata.Get(game, "RomPath")) ?? game.Title;
            return int.TryParse(EmulatorProfile.DiscNumber(filename), out var number) ? number : int.MaxValue;
        }).ThenBy(game => GameMetadata.Get(game, "RomPath"), StringComparer.OrdinalIgnoreCase).ToArray();
        var options = ordered.Select(PrimaryGameOption.FromGame).ToArray();
        var dialog = new PrimaryGameDialog(this, options, heading: "Agrupar discos",
            instructions: "Escolha a ficha principal. Todos os discos ficarão disponíveis ao jogar.", action: "Agrupar");
        if (dialog.ShowDialog() == true && dialog.SelectedId is { } primary)
            await ApplyDuplicateChangeAsync(() => database.GroupDiscs(primary, ordered.Select(game => game.Id).ToArray()));
    }

    private async Task ChangePrimaryFromContextAsync(Game current)
    {
        try
        {
            var options = database.ReadDuplicateMembers(current.Id);
            if (options.Length < 2)
                return;

            var dialog = new PrimaryGameDialog(this, options, current.Id);
            if (dialog.ShowDialog() == true && dialog.SelectedId is { } primary)
                await ApplyDuplicateChangeAsync(() => database.ChangeDuplicatePrimary(current.Id, primary));
        }
        catch (SqliteException)
        {
            ConfirmationDialog.Acknowledge(this, "Trocar jogo primário", "Não foi possível carregar as fichas da mesclagem.");
        }
    }

    private async Task ApplyDuplicateChangeAsync(Action change)
    {
        try
        {
            change();
        }
        catch (Exception error) when (error is SqliteException or InvalidOperationException)
        {
            ConfirmationDialog.Acknowledge(this, "Mesclar jogos duplicados",
                "Não foi possível salvar a mesclagem. A seleção pode ter mudado.");
            return;
        }
        await ReloadMergedLibraryAsync();
    }

    private async void MergeDuplicateGamesClicked(object sender, RoutedEventArgs e)
    {
        LibraryMenu.IsOpen = false;
        var window = new DuplicateGamesWindow(database, catalog) { Owner = this };
        window.ShowDialog();
        if (window.Changed)
            await ReloadMergedLibraryAsync();
    }

    private async Task ReloadMergedLibraryAsync()
    {
        try
        {
            catalog = await Task.Run(database.Load);
            RefreshPlatforms();
            RefreshLibrary();
            RefreshHome();
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or JsonException)
        {
            AddNotification("Mesclar jogos duplicados", "A mesclagem foi salva. Reabra o aplicativo para atualizar a biblioteca.");
        }
    }

    private async void EditGameListClicked(object sender, RoutedEventArgs e)
    {
        LibraryMenu.IsOpen = false;
        var window = new GameListEditorWindow(database, catalog) { Owner = this };
        window.ShowDialog();
        if (window.SavedIds.Count == 0)
            return;

        await ReloadCatalogAsync(detailsOptions);
        QueueImportedDetails(catalog.Where(game => window.SavedIds.Contains(game.Id) &&
            game.Source is "steam" or "gog" or "emulator" or "emulation").Select(game => game.Id));
    }

    private void RegisterGameClicked(object sender, RoutedEventArgs e)
    {
        if (loadingLibrary || EditorHost.Content is not null)
            return;
        var recomp = (sender as MenuItem)?.Tag as string == "Recomp";
        var draft = new Game(Guid.NewGuid().ToString("N"), "", recomp ? "Windows" : "", "", "#254761", "", false)
            { Source = "manual", Metadata = recomp ? new Dictionary<string, string?> { ["Edition"] = "Recomp" } : new Dictionary<string, string?>() };
        ShowGameEditor(draft, null, isNew: true, recomp);
    }

    private void EditDetailsClicked(object sender, RoutedEventArgs e)
    {
        if (SelectionDetailsPanel.DataContext is not Game game)
            return;

        bool? installed = installedSteam is not null && SteamLibrary.TryGetAppId(game, out _) ? IsInstalled(game) : null;
        ShowGameEditor(game, installed);
    }

    private void ShowGameEditor(Game game, bool? installed, bool isNew = false, bool recomp = false)
    {
        var wasHome = HomePage.Visibility == Visibility.Visible;
        HomePage.Visibility = Visibility.Collapsed;
        EditorHeading.Text = isNew ? recomp ? "Cadastrar recomp" : "Cadastrar jogo" : "";
        EditorHost.Content = new EditGameView(game, database, installed, updated => CloseEditor(game, updated, isNew, wasHome),
            isNew, recomp);
        Library.Visibility = Visibility.Collapsed;
        EditorNavigation.Visibility = Visibility.Visible;
        EditorHost.Visibility = Visibility.Visible;
        UpdateSelectionDetails();
    }

    private void SaveDetailsClicked(object sender, RoutedEventArgs e)
    {
        if (EditorHost.Content is EditGameView editor)
            editor.Save();
    }

    private void CloseEditor(Game game, Game? updated, bool isNew, bool wasHome)
    {
        var downloadCover = isNew && updated is { CoverOverride: false } &&
            EditorHost.Content is EditGameView { HasLookupCover: true };
        EditorHost.Visibility = Visibility.Collapsed;
        EditorHost.Content = null;
        EditorNavigation.Visibility = Visibility.Collapsed;
        if (wasHome && updated is null)
            HomePage.Visibility = Visibility.Visible;
        else
            Library.Visibility = Visibility.Visible;

        if (updated is not null && !ReferenceEquals(updated, game))
        {
            var index = Array.FindIndex(catalog, item => item.Id == game.Id);
            if (isNew)
            {
                catalog = [.. catalog, updated];
                if (downloadCover)
                    _ = FillNewGameCoverAsync(updated.Id);
            }
            else if (index >= 0)
            {
                try
                {
                    catalog[index] = database.ReadGame(game.Id, detailsOptions.Order) ?? updated;
                }
                catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or JsonException)
                {
                    var current = catalog[index];
                    catalog[index] = updated.CoverFile == game.CoverFile && updated.CoverOverride == game.CoverOverride
                        ? updated with { CoverFile = current.CoverFile, CoverOverride = current.CoverOverride }
                        : updated;
                }
            }

            RefreshPlatforms();
            RefreshLibrary();
        }

        if (updated is not null)
        {
            explicitSelectionDetailsId = null;
            Games.UnselectAll();
            SidebarGames.UnselectAll();
        }

        UpdateSelectionDetails();
        if (updated is null && isNew)
            LibraryMenuButton.Focus();
        else if (updated is null)
            EditDetailsButton.Focus();
        else
            Games.Focus();
    }

    private async Task FillNewGameCoverAsync(string id)
    {
        try
        {
            var progress = new Progress<SteamDownloadProgress>(update =>
            {
                if (update.Cover is { } cover)
                    ApplyCoverUpdate(cover);
            });
            await Task.Run(() => CoverDownload.CompleteAsync(database, id, new HashSet<string>(), progress,
                CancellationToken.None));
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or JsonException)
        {
        }
    }

    private void FavoriteClicked(object sender, RoutedEventArgs e)
    {
        var game = (sender as FrameworkElement)?.DataContext as Game;
        if (game is null)
            return;

        try
        {
            var favorite = !game.IsFavorite;
            database.SaveFavorite(game.Id, favorite);
            game.IsFavorite = favorite;
            if (Library.Visibility == Visibility.Visible &&
                (FavoritesOnly.IsChecked == true || viewOptions.Sort == LibrarySort.Favorites))
                RefreshLibrary();
            else
                UpdateSidebarNavigation();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException or InvalidDataException)
        {
            MessageBox.Show(this, "Não foi possível salvar a alteração nos favoritos.", Title);
        }
    }

    private bool SaveGameProgress(Game game, string status)
    {
        try
        {
            database.SaveProgress(game.Id, status);
            game.Progress = status;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException or InvalidDataException)
        {
            MessageBox.Show(this, "Não foi possível salvar o progresso.", Title);
            return false;
        }
    }
}
