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
    public static readonly DependencyProperty SquareLibraryCoversProperty = DependencyProperty.Register(
        nameof(SquareLibraryCovers), typeof(bool), typeof(MainWindow));

    public Size CoverCardSize => (Size)GetValue(CoverCardSizeProperty);
    public Size CoverImageSize => (Size)GetValue(CoverImageSizeProperty);
    public CoverInformation CoverInformation => (CoverInformation)GetValue(CoverInformationProperty);
    public bool SquareLibraryCovers => (bool)GetValue(SquareLibraryCoversProperty);

    private Game[] catalog = [];
    private string? catalogError;
    private CancellationTokenSource? detailsDownload;
    private CancellationTokenSource? manualLookup;
    private Task<SteamLocalScan>? installedScan;
    private SteamLocalScan? installedSteam;
    private DateTimeOffset lastInstalledScan;
    private bool launchingSteam;
    private readonly Dictionary<uint, Uri?> manuals = new();
    private readonly HashSet<uint> manualsDownloading = new();

    private readonly LibraryDatabase database = new();
    private bool loadingProgress;
    private bool updatingFilters;
    private bool syncingSidebarSelection;
    private bool loadingLibrary = true;
    private int profileRequest;
    private bool steamProfileArrived;
    private bool communityProfileArrived;
    private bool igdbProfileArrived;
    private DetailsUpdateOptions detailsOptions = DetailsUpdateOptions.Normalize(null, true);
    private LibraryViewOptions viewOptions = new(LibrarySort.Title, LibraryViewOptions.DefaultCoverSize);
    private readonly DispatcherTimer coverSizeSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly IgdbDetailsDownload igdb = new();

    public MainWindow()
    {
        InitializeComponent();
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
        ProgressStatus.ItemsSource = LibraryDatabase.ProgressOptions;
        ClearFilters.IsEnabled = false;
        EnableDetailsActions(false);
        ResultCount.Text = "Carregando biblioteca…";
        Loaded += LoadLibrary;
        Activated += async (_, _) =>
        {
            if (!loadingLibrary && (InstalledOnly.IsChecked == true ||
                SteamLibrary.TryGetAppId(SelectionDetailsPanel.DataContext as Game, out _) ||
                (DetailsView.Visibility == Visibility.Visible && SteamLibrary.TryGetAppId(Details.DataContext as Game, out _))))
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
        };
    }

    private async void LoadLibrary(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadLibrary;
        try
        {
            (catalog, detailsOptions, viewOptions) = await Task.Run(() =>
                (database.Load(), database.ReadDetailsOptions(), database.ReadViewOptions()));
            ApplyCoverOptions();
            UpdateLibrarySortButton();
            SortLibraryButton.IsEnabled = true;
            OptionsButton.IsEnabled = true;
            EnableDetailsActions(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or SqliteException or InvalidDataException)
        {
            catalogError = "Não foi possível abrir ou inicializar o banco da biblioteca.";
        }

        RefreshPlatforms();
        loadingLibrary = false;
        RefreshLibrary();
        _ = RefreshInstalledSteamAsync();
    }
    private void ImportSteamClicked(object sender, RoutedEventArgs e)
    {
        LibraryMenu.IsOpen = false;
        var importer = new SteamImportWindow(database) { Owner = this };
        importer.ShowDialog();
        if (importer.ImportedCatalog is not Game[] updated)
            return;

        catalog = updated;
        RefreshPlatforms();
        RefreshLibrary();
    }

    private async Task<SteamLocalScan> RefreshInstalledSteamAsync()
    {
        if (installedScan is { } running)
            return await running;

        installedScan = Task.Run(() => SteamLocalLibrary.Scan());
        UpdateSteamPlay();
        try
        {
            var previous = installedSteam;
            installedSteam = await installedScan;
            lastInstalledScan = DateTimeOffset.UtcNow;
            if (InstalledOnly.IsChecked == true &&
                (previous is null || previous.Games.Count != installedSteam.Games.Count ||
                 previous.Games.Keys.Any(id => !installedSteam.Games.ContainsKey(id))))
                RefreshLibrary();
            return installedSteam;
        }
        finally
        {
            installedScan = null;
            UpdateSteamPlay();
        }
    }

    private async void DetectSteamClicked(object sender, RoutedEventArgs e)
    {
        LibraryMenu.IsOpen = false;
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

            SteamDownloadFeedback.Text = $"Steam local · Instalados: {scan.Games.Count}. Adicionados: {result.Added}." +
                (scan.Partial ? " Algumas bibliotecas estavam indisponíveis." : "");
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            SteamDownloadFeedback.Text = "Não foi possível concluir a detecção dos jogos instalados.";
        }
        finally
        {
            EnableDetailsActions(true);
            StopSteamDownloadButton.Content = "Fechar";
            StopSteamDownloadButton.IsEnabled = true;
            StopSteamDownloadButton.Visibility = Visibility.Visible;
        }
    }

    private void UpdateSteamPlay()
    {
        UpdateSelectionSteamActions();
        SteamPlayPanel.Visibility = Visibility.Collapsed;
        PlaySteamButton.Visibility = Visibility.Collapsed;
        InstallSteamButton.Visibility = Visibility.Collapsed;
        if (!SteamLibrary.TryGetAppId(Details.DataContext as Game, out _))
            return;

        SteamPlayPanel.Visibility = Visibility.Visible;
        var installed = IsInstalled(Details.DataContext as Game);
        PlaySteamButton.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
        PlaySteamButton.IsEnabled = !launchingSteam;
        InstallSteamButton.Visibility = !installed && installedScan is null && installedSteam is not null
            ? Visibility.Visible : Visibility.Collapsed;
        InstallSteamButton.IsEnabled = !launchingSteam;
        SteamInstallStatus.Text = installed ? "Instalado na Steam" :
            installedScan is not null ? "Verificando a instalação…" :
            installedSteam?.Found == true ?
                (installedSteam.Partial ? "Instalação não localizada nas bibliotecas acessíveis" : "Não instalado neste computador") :
                "Steam não localizada neste computador";
    }

    private bool IsInstalled(Game? game) =>
        SteamLibrary.TryGetAppId(game, out var id) && installedSteam?.Games.ContainsKey(id) == true;

    private void PlayLocalClicked(object sender, RoutedEventArgs e)
    {
        var context = ReferenceEquals(sender, SelectionPlayLocalButton) ? SelectionDetailsPanel.DataContext : Details.DataContext;
        if (context is not Game { CanLaunchLocally: true } game ||
            GameMetadata.Get(game, "Executable") is not { } executable)
            return;

        try
        {
            using var process = Process.Start(new ProcessStartInfo(executable)
            {
                Arguments = GameMetadata.Get(game, "Arguments") ?? "",
                WorkingDirectory = Path.GetDirectoryName(executable) ?? "",
                UseShellExecute = false
            });
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "Não foi possível iniciar o jogo. Confira o executável na seção Execução.", "GameHub");
        }
    }

    private async void SteamActionClicked(object sender, RoutedEventArgs e)
    {
        var context = sender is MenuItem item ? item.DataContext :
            ReferenceEquals(sender, SelectionPlaySteamButton) || ReferenceEquals(sender, SelectionInstallSteamButton)
                ? SelectionDetailsPanel.DataContext : Details.DataContext;
        var game = context as Game;
        if (launchingSteam || !SteamLibrary.TryGetAppId(game, out var id))
            return;

        var install = !ReferenceEquals(sender, PlaySteamButton) && !ReferenceEquals(sender, SelectionPlaySteamButton);
        launchingSteam = true;
        UpdateSteamPlay();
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
            }
            else if (!install)
            {
                MessageBox.Show(this, "A instalação do jogo não foi localizada. Confira a biblioteca na Steam.", "GameHub");
            }
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "Não foi possível abrir a Steam. Confira se o cliente está instalado no Windows.", "GameHub");
        }
        finally
        {
            launchingSteam = false;
            UpdateSteamPlay();
        }
    }

    private void OpenLibraryMenu(object sender, RoutedEventArgs e) => LibraryMenu.IsOpen = true;

    private void LibraryMenuOpened(object sender, EventArgs e) => ImportSteamButton.Focus();

    private void LibraryMenuClosed(object sender, EventArgs e)
    {
        if (Library.Visibility == Visibility.Visible && LibraryMenuButton.IsEnabled)
            LibraryMenuButton.Focus();
    }

    private void LibraryMenuKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            LibraryMenu.IsOpen = false;
            e.Handled = true;
        }
    }

    private async void OpenOptionsClicked(object sender, RoutedEventArgs e)
    {
        LibraryMenu.IsOpen = false;
        var options = new LibraryOptionsWindow(database, detailsOptions, viewOptions, igdb,
            () => detailsDownload is not null) { Owner = this };
        if (options.ShowDialog() == true && options.SavedOptions is { } saved)
        {
            var orderChanged = !saved.Order.SequenceEqual(detailsOptions.Order);
            coverSizeSaveTimer.Stop();
            detailsOptions = saved;
            viewOptions = options.SavedView;
            ApplyCoverOptions();
            UpdateLibrarySortButton();
            RefreshLibrary();
            if (orderChanged)
                await ReloadCatalogAsync(saved);
        }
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

            if (Details.DataContext is Game displayed &&
                catalog.FirstOrDefault(game => game.Id == displayed.Id) is { } updated)
            {
                Details.DataContext = updated;
                if (DetailsView.Visibility == Visibility.Visible)
                    LoadGameProfiles(updated);
            }
            RefreshPlatforms();
            RefreshLibrary();
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or JsonException)
        {
            MessageBox.Show(this, "Reabra o GameHub para atualizar os campos exibidos.", "GameHub");
        }
    }

    private async void UpdateMissingClicked(object sender, RoutedEventArgs e)
    {
        LibraryMenu.IsOpen = false;
        var gameId = ReferenceEquals(sender, UpdateGameDetailsButton) ? (Details.DataContext as Game)?.Id : null;
        await RunDetailsDownload(gameId);
    }

    private async void UpdateReleaseDatesClicked(object sender, RoutedEventArgs e)
    {
        LibraryMenu.IsOpen = false;
        await RunDetailsDownload(null, releaseOnly: true);
    }

    private void EnableDetailsActions(bool enabled) =>
        LibraryMenuButton.IsEnabled = UpdateGameDetailsButton.IsEnabled = enabled;

    private async Task RunDetailsDownload(string? gameId, bool releaseOnly = false)
    {
        if (detailsDownload is not null)
            return;

        using var cancellation = new CancellationTokenSource();
        detailsDownload = cancellation;
        EnableDetailsActions(false);
        StopSteamDownloadButton.Content = "Parar";
        StopSteamDownloadButton.Visibility = Visibility.Visible;
        StopSteamDownloadButton.IsEnabled = true;
        SteamDownloadStatus.Visibility = SteamDownloadProgress.Visibility = Visibility.Visible;
        SteamDownloadProgress.IsIndeterminate = true;
        SteamDownloadFeedback.Text = "Preparando a atualização da biblioteca…";
        var options = detailsOptions;
        var progress = new Progress<(string Source, SteamDownloadProgress Update)>(item =>
            ReportDetailsDownload(item.Source, item.Update));

        try
        {
            SteamDownloadFeedback.Text = await Task.Run(async () =>
            {
                var token = cancellation.Token;
                if (releaseOnly)
                    return await SteamReleaseUpdate.RunAsync(database, new CoverProgress(update =>
                        ((IProgress<(string, SteamDownloadProgress)>)progress).Report(("Lançamentos Steam", update))), token);

                var attempted = new HashSet<string>();
                var coverProgress = new CoverProgress(update =>
                    ((IProgress<(string, SteamDownloadProgress)>)progress).Report(("Capas", update)));
                var covers = await CoverDownload.CompleteAsync(database, gameId, attempted, coverProgress, token);
                var result = await DetailsUpdate.RunAsync(database, options, gameId,
                    (source, onlyUncovered, report, ct) => source switch
                    {
                        "Steam" => SteamDetailsDownload.RunAsync(database, gameId, onlyUncovered, report, ct),
                        "Wikidata" => CommunityDetailsDownload.RunAsync(database, gameId, onlyUncovered, report, ct),
                        _ => igdb.RunAsync(database, gameId, onlyUncovered,
                            () => new WindowsCredentialStore(IgdbSetupWindow.CredentialTarget).Read(), report, ct)
                    },
                    (source, update) => ((IProgress<(string, SteamDownloadProgress)>)progress).Report((source, update)), token);
                if (!token.IsCancellationRequested)
                    covers += await CoverDownload.CompleteAsync(database, gameId, attempted, coverProgress, token);
                return covers == 0 ? result : $"{result} Capas preenchidas: {covers}.";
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
            detailsDownload = null;
            EnableDetailsActions(true);
            SteamDownloadProgress.Visibility = Visibility.Collapsed;
            StopSteamDownloadButton.Content = "Fechar";
            StopSteamDownloadButton.IsEnabled = true;
        }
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
            if (IsCurrentProfile(profile.GameId) && source == "IGDB")
            {
                igdbProfileArrived = true;
                ShowIgdbProfile(profile.Profile);
            }
            else if (IsCurrentProfile(profile.GameId))
            {
                communityProfileArrived = true;
                ShowCommunityProfile(profile.Profile);
            }
        }
        if (progress.Update is not { } update)
            return;

        RefreshImportedGame(update.GameId);
        if (IsCurrentProfile(update.GameId))
        {
            steamProfileArrived = true;
            SteamProfileContent.Content = GameMetadata.ForDisplay(update.Details.Profile, Details.DataContext as Game);
        }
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
        if (ReferenceEquals(Details.DataContext, current))
            Details.DataContext = updated;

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
            MessageBox.Show(this, "Não foi possível salvar a ordenação da biblioteca.", "GameHub");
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
        SetValue(SquareLibraryCoversProperty, viewOptions.SquareCovers);
        SidebarGames.Visibility = viewOptions.ShowSidebar ? Visibility.Visible : Visibility.Collapsed;
        DockPanel.SetDock(LibrarySidebar, viewOptions.ShowSidebar ? Dock.Left : Dock.Top);
        LibrarySidebar.Margin = viewOptions.ShowSidebar ? new Thickness(0, 0, 16, 0) : new Thickness(0, 0, 0, 10);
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
        SetValue(CoverCardSizeProperty, new Size(itemWidth, pictureHeight + captionAndPadding));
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
        if (SelectionDetailsPanel is not null)
            UpdateSelectionDetailsWidth();
    }

    private void UpdateLibrarySidebarWidth()
    {
        if (LibrarySidebar is not null)
            LibrarySidebar.Width = viewOptions.ShowSidebar ? Math.Clamp(Library.ActualWidth * 0.23, 224, 320) : double.NaN;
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
        var selectedIds = Games.SelectedItems.Cast<Game>().Select(game => game.Id).ToHashSet();
        var filtered = catalog.Where(game =>
            game.IsHidden == hiddenOnly &&
            (platforms.Count == 0 || platforms.Contains(game.Platform)) &&
            (progress.Count == 0 || progress.Contains(game.Progress ?? NoProgress)) &&
            (!favoritesOnly || game.IsFavorite) &&
            (!installedOnly || IsInstalled(game)) &&
            (query.Length == 0 || SearchComparison.IndexOf(game.Title, query,
                CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0));
        var matches = GameCatalog.Order(filtered, viewOptions.Sort).ToArray();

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
        ActiveFilters.ItemsSource = chips;
        ClearFilters.IsEnabled = chips.Count > 0;
        LibraryFiltersButton.Content = chips.Count == 0 ? "Filtros ▾" : $"Filtros ({chips.Count}) ▾";
        QueueSelectionDetails();
    }

    private void RemoveFilterClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: FilterChip chip })
            chip.Remove();
    }

    private void ClearFiltersClicked(object sender, RoutedEventArgs e)
    {
        updatingFilters = true;
        PlatformFilters.UnselectAll();
        ProgressFilters.UnselectAll();
        FavoritesOnly.IsChecked = false;
        HiddenOnly.IsChecked = false;
        InstalledOnly.IsChecked = false;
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
        foreach (var item in menu.Items.OfType<MenuItem>().Where(item => item.Tag is Game[]).ToArray())
            menu.Items.Remove(item);

        var multiple = Games.SelectedItems.Count > 1 && Games.SelectedItems.Contains(game);
        foreach (var item in menu.Items.OfType<MenuItem>())
            item.Visibility = multiple ? Visibility.Collapsed : Visibility.Visible;
        var install = menu.Items.OfType<MenuItem>().First(item => item.Tag is "InstallSteamMenuItem");
        install.Visibility = Visibility.Collapsed;
        if (multiple)
        {
            AddSelectionActions(menu, Games.SelectedItems.Cast<Game>().ToArray());
            return;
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

    private void GameSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var count = Games.SelectedItems.Count;
        SelectedCount.Text = count == 1 ? "1 selecionado" : $"{count} selecionados";
        SelectedCount.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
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
            if (target.IsVisible && e.AddedItems.Count > 0 && target.SelectedItems.Contains(e.AddedItems[^1]))
                target.ScrollIntoView(e.AddedItems[^1]);
        }
        finally
        {
            syncingSidebarSelection = false;
        }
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
            MessageBox.Show(this, "Não foi possível atualizar os jogos selecionados.", "GameHub");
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
        if (!Games.SelectedItems.Contains(game))
            Games.SelectedItem = game;
        Details.DataContext = game;
        UpdateFavoriteButton(game);
        UpdateSteamPlay();
        if (SteamLibrary.TryGetAppId(game, out _) && DateTimeOffset.UtcNow - lastInstalledScan > TimeSpan.FromSeconds(5))
            _ = RefreshInstalledSteamAsync();

        SelectProgress(game.Progress);
        DetailsView.ScrollToTop();
        Library.Visibility = Visibility.Collapsed;
        UpdateSelectionDetails();
        GameNavigation.Visibility = Visibility.Visible;
        DetailsView.Visibility = Visibility.Visible;
        BackButton.Focus();
        FindManual(game);
        LoadGameProfiles(game);
    }

    private bool IsCurrentProfile(string gameId) =>
        (DetailsView.Visibility == Visibility.Visible || EditorHost.Content is not null) &&
        (Details.DataContext as Game)?.Id == gameId;

    private void ShowCommunityProfile(StoreProfile? profile)
    {
        var display = GameMetadata.ForDisplay(profile, Details.DataContext as Game);
        CommunityProfileContent.Content = display;
        CommunityProfilePanel.Visibility = display is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowIgdbProfile(StoreProfile? profile)
    {
        var display = GameMetadata.ForDisplay(profile, Details.DataContext as Game);
        IgdbProfileContent.Content = display;
        IgdbProfilePanel.Visibility = display is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void LoadGameProfiles(Game game)
    {
        var request = ++profileRequest;
        steamProfileArrived = communityProfileArrived = igdbProfileArrived = false;
        SteamProfileContent.Content = null;
        ShowCommunityProfile(null);
        ShowIgdbProfile(null);

        try
        {
            var profiles = await Task.Run(() => database.ReadProfiles(game.Id));
            if (request != profileRequest)
                return;
            if (!steamProfileArrived)
                SteamProfileContent.Content = GameMetadata.ForDisplay(profiles.Steam, Details.DataContext as Game);
            if (!communityProfileArrived)
                ShowCommunityProfile(profiles.Community);
            if (!igdbProfileArrived)
                ShowIgdbProfile(profiles.Igdb);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException or JsonException)
        {
        }
    }
    private void OpenStoreLinkClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: StoreMedia media })
            return;

        if (media.Kind == "local-img" && Details.DataContext is Game game &&
            LocalGameImages.Files(game).Select(file => LocalGameImages.ToUri(game, file))
                .FirstOrDefault(uri => uri.AbsoluteUri == media.Url) is { } local)
        {
            if (CoverImageConverter.TryReadImage(local.LocalPath, 1600) is not { } bitmap)
            {
                MessageBox.Show(this, "Não foi possível abrir a imagem local.", "GameHub");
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

        if (element is not null || media.Kind == "video" ||
            address.Host is "www.youtube.com" or "youtube.com" or "m.youtube.com" or "youtu.be" or "www.youtube-nocookie.com" ||
            (address.Host == "store.steampowered.com" && address.Fragment == "#game_highlights"))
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
            MessageBox.Show(this, "Não foi possível abrir o link no navegador.", "GameHub");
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
            if (!File.Exists(SteamManual.LocalPath(appId)) && !manuals.ContainsKey(appId))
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
        GameNavigation.Visibility == Visibility.Visible &&
        Details.DataContext is Game game && !game.Overrides.ContainsKey("Manuals") &&
        SteamLibrary.TryGetAppId(game, out var current) && current == appId;

    private void ShowManualButton(uint appId)
    {
        var local = File.Exists(SteamManual.LocalPath(appId));
        GameManualSection.Visibility = local || manuals.GetValueOrDefault(appId) is not null
            ? Visibility.Visible : Visibility.Collapsed;
        GameManualButton.IsEnabled = !manualsDownloading.Contains(appId);
        GameManualButton.Content = !GameManualButton.IsEnabled ? "Baixando o manual…"
            : local ? "Abrir manual (PDF)" : "Baixar e abrir manual";
    }

    private async void OpenManualClicked(object sender, RoutedEventArgs e)
    {
        if (!SteamLibrary.TryGetAppId(Details.DataContext as Game, out var appId) || !manualsDownloading.Add(appId))
            return;

        var path = SteamManual.LocalPath(appId);
        ShowManualButton(appId);
        GameManualFeedback.Text = "";
        try
        {
            if (!File.Exists(path) && manuals.GetValueOrDefault(appId) is { } source)
            {
                GameManualFeedback.Text = "Baixando o manual…";
                await SteamManual.DownloadAsync(appId, source, CancellationToken.None);
            }

            if (IsCurrentManual(appId) && DetailsView.Visibility == Visibility.Visible && File.Exists(path))
            {
                using var viewer = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                GameManualFeedback.Text = "";
            }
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
        if (Details.DataContext is not Game game)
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
        if (Details.DataContext is not Game game)
            return;

        try
        {
            database.SetHidden(game.Id, !game.IsHidden);
            var index = Array.FindIndex(catalog, item => item.Id == game.Id);
            ReplaceGame(index, game, game with { IsHidden = !game.IsHidden });
            ReturnToLibrary();
        }
        catch (Exception error) when (error is SqliteException or InvalidDataException)
        {
            MessageBox.Show(this, "Não foi possível alterar a visibilidade do jogo.", "GameHub");
        }
    }

    private void DeleteGameClicked(object sender, RoutedEventArgs e)
    {
        GameManageMenu.IsOpen = false;
        if (Details.DataContext is not Game { CanDelete: true } game ||
            MessageBox.Show(this, $"Excluir \"{game.Title}\" da biblioteca? Os arquivos do jogo serão mantidos.",
                "Excluir jogo", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        try
        {
            if (!database.DeleteManualGame(game.Id))
            {
                MessageBox.Show(this, "Este jogo não pode ser excluído da biblioteca.", "GameHub");
                return;
            }

            catalog = catalog.Where(item => item.Id != game.Id).ToArray();
            RefreshPlatforms();
            ReturnToLibrary();
        }
        catch (SqliteException)
        {
            MessageBox.Show(this, "Não foi possível excluir o jogo da biblioteca.", "GameHub");
        }
    }

    private void BackClicked(object sender, RoutedEventArgs e)
    {
        if (EditorHost.Content is EditGameView editor)
        {
            editor.Cancel();
            return;
        }

        ReturnToLibrary();
    }

    private void ReturnToLibrary()
    {
        GameManageMenu.IsOpen = false;
        manualLookup?.Cancel();
        profileRequest++;
        SteamProfileContent.Content = null;
        ShowCommunityProfile(null);
        ShowIgdbProfile(null);
        GameNavigation.Visibility = Visibility.Collapsed;
        DetailsView.Visibility = Visibility.Collapsed;
        RefreshLibrary();
        Library.Visibility = Visibility.Visible;
        QueueSelectionDetails();
        if (Games.SelectedItem is Game selected &&
            Games.ItemContainerGenerator.ContainerFromItem(selected) is UIElement item)
            item.Focus();
        else
            Games.Focus();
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

    private void EditDetailsClicked(object sender, RoutedEventArgs e)
    {
        if (Details.DataContext is not Game game)
            return;

        bool? installed = installedSteam is not null && SteamLibrary.TryGetAppId(game, out _) ? IsInstalled(game) : null;
        EditorHost.Content = new EditGameView(game, database, installed, updated => CloseEditor(game, updated));
        DetailsView.Visibility = Visibility.Collapsed;
        SaveButton.Visibility = Visibility.Visible;
        EditorHost.Visibility = Visibility.Visible;
    }

    private void SaveDetailsClicked(object sender, RoutedEventArgs e)
    {
        if (EditorHost.Content is EditGameView editor)
            editor.Save();
    }

    private void CloseEditor(Game game, Game? updated)
    {
        if (updated is not null && updated != game)
        {
            var index = Array.FindIndex(catalog, item => item.Id == game.Id);
            var current = catalog[index];
            if (updated.CoverFile == game.CoverFile)
                updated = updated with { CoverFile = current.CoverFile, CoverOverride = current.CoverOverride };
            ReplaceGame(index, current, updated);
            RefreshImportedGame(game.Id);
            RefreshPlatforms();
            var saved = catalog[index];
            UpdateFavoriteButton(saved);
            SelectProgress(saved.Progress);
            FindManual(saved);
            LoadGameProfiles(saved);
        }

        EditorHost.Visibility = Visibility.Collapsed;
        EditorHost.Content = null;
        SaveButton.Visibility = Visibility.Collapsed;
        DetailsView.Visibility = Visibility.Visible;
        EditDetailsButton.Focus();
    }

    private void FavoriteClicked(object sender, RoutedEventArgs e)
    {
        var game = ReferenceEquals(sender, FavoriteButton) ? Details.DataContext as Game :
            (sender as FrameworkElement)?.DataContext as Game;
        if (game is null)
            return;

        try
        {
            var favorite = !game.IsFavorite;
            database.SaveFavorite(game.Id, favorite);
            game.IsFavorite = favorite;
            if (ReferenceEquals(Details.DataContext, game))
                UpdateFavoriteButton(game);
            if (Library.Visibility == Visibility.Visible &&
                (FavoritesOnly.IsChecked == true || viewOptions.Sort == LibrarySort.Favorites))
                RefreshLibrary();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException or InvalidDataException)
        {
            MessageBox.Show(this, "Não foi possível salvar a alteração nos favoritos.", "GameHub");
        }
    }

    private void UpdateFavoriteButton(Game game)
    {
        FavoriteButton.Content = game.IsFavorite ? "♥ Remover dos favoritos" : "♡ Favoritar";
    }

    private void SelectProgress(string? status)
    {
        loadingProgress = true;
        ProgressStatus.SelectedValue = status;
        loadingProgress = false;
    }

    private void ProgressChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loadingProgress || Details.DataContext is not Game game ||
            ProgressStatus.SelectedValue is not string status || status == game.Progress)
            return;

        try
        {
            database.SaveProgress(game.Id, status);
            game.Progress = status;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException or InvalidDataException)
        {
            SelectProgress(game.Progress);
            MessageBox.Show(this, "Não foi possível salvar o progresso.", "GameHub");
        }
    }
}
