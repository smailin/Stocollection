using System.ComponentModel;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;

namespace GameHub;

public partial class LibraryOptionsWindow : Window
{
    private readonly LibraryDatabase database;
    private readonly IgdbDetailsDownload igdb;
    private readonly Func<bool> isUpdating;
    private CancellationTokenSource? connectionTest;
    private readonly ObservableCollection<SourceOption> sources;

    internal DetailsUpdateOptions? SavedOptions { get; private set; }
    internal LibraryViewOptions SavedView { get; private set; }

    internal LibraryOptionsWindow(LibraryDatabase database, DetailsUpdateOptions options,
        LibraryViewOptions view, IgdbDetailsDownload igdb, Func<bool> isUpdating)
    {
        this.database = database;
        this.igdb = igdb;
        this.isUpdating = isUpdating;
        InitializeComponent();
        var assembly = typeof(LibraryOptionsWindow).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        AppVersionText.Text = $"Versão {version?.Split('+', 2)[0] ?? assembly.GetName().Version?.ToString()}";
        Closed += (_, _) => connectionTest?.Cancel();
        sources = new(options.Order.Select(provider =>
        {
            try
            {
                if (database.ReadProviderRetry(provider) is { } retry && retry > DateTimeOffset.UtcNow)
                    return new SourceOption(provider, $" · em pausa até {retry.ToLocalTime():dd/MM HH:mm}");
            }
            catch (SqliteException)
            {
                OptionsFeedback.Text = "Não foi possível ler o estado atual das fontes.";
            }

            return new SourceOption(provider, "");
        }));
        SourceOrder.ItemsSource = sources;
        SourceOrder.SelectedIndex = 0;
        UseFallback.IsChecked = options.AutomaticFallback;
        LibrarySortOrder.ItemsSource = LibraryViewOptions.SortChoices;
        LibrarySortOrder.SelectedValue = view.Sort;
        LibraryCoverSize.Minimum = LibraryViewOptions.MinimumCoverSize;
        LibraryCoverSize.Maximum = LibraryViewOptions.MaximumCoverSize;
        LibraryCoverSize.Value = view.CoverSize;
        LibraryCoverShape.SelectedIndex = view.SquareCovers ? 1 : 0;
        ShowLibrarySidebar.IsChecked = view.ShowSidebar;
        ShowSelectionDetails.IsChecked = view.ShowSelectionDetails;
        ShowSelectionScreenshots.IsChecked = view.ShowSelectionScreenshots;
        MarkTestedFromSteamAchievements.IsChecked = view.MarkTestedFromSteamAchievements;
        var information = view.Information ?? new CoverInformation();
        ShowCoverTitle.IsChecked = information.Title;
        ShowCoverPlatform.IsChecked = information.Platform;
        ShowCoverProgress.IsChecked = information.Progress;
        ShowCoverReleaseYear.IsChecked = information.ReleaseYear;
        ShowCoverDeveloper.IsChecked = information.Developer;
    }

    private void OrderSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var index = SourceOrder.SelectedIndex;
        MoveSourceUp.IsEnabled = index > 0;
        MoveSourceDown.IsEnabled = index >= 0 && index < SourceOrder.Items.Count - 1;
    }

    private void MoveUpClicked(object sender, RoutedEventArgs e) => MoveSelected(-1);

    private void MoveDownClicked(object sender, RoutedEventArgs e) => MoveSelected(1);

    private void MoveSelected(int direction)
    {
        var current = SourceOrder.SelectedIndex;
        var target = current + direction;
        if (current < 0 || target < 0 || target >= sources.Count)
            return;

        sources.Move(current, target);
        SourceOrder.SelectedIndex = target;
    }

    private void SaveClicked(object sender, RoutedEventArgs e)
    {
        var options = DetailsUpdateOptions.Normalize(sources.Select(source => source.Name), UseFallback.IsChecked == true);
        var sort = LibrarySortOrder.SelectedValue is LibrarySort selected ? selected : LibrarySort.Title;
        var information = new CoverInformation(ShowCoverTitle.IsChecked == true, ShowCoverPlatform.IsChecked == true,
            ShowCoverProgress.IsChecked == true, ShowCoverReleaseYear.IsChecked == true, ShowCoverDeveloper.IsChecked == true);
        var view = new LibraryViewOptions(sort, LibraryCoverSize.Value, information,
            LibraryCoverShape.SelectedIndex == 1, ShowLibrarySidebar.IsChecked == true,
            ShowSelectionDetails.IsChecked == true, ShowSelectionScreenshots.IsChecked == true,
            MarkTestedFromSteamAchievements.IsChecked == true);
        try
        {
            database.SaveLibraryOptions(options, view);
            SavedOptions = options;
            SavedView = view;
            DialogResult = true;
        }
        catch (SqliteException)
        {
            OptionsFeedback.Text = "Não foi possível salvar as opções da biblioteca.";
        }
    }

    private void ConfigureIgdbClicked(object sender, RoutedEventArgs e) =>
        new IgdbSetupWindow { Owner = this }.ShowDialog();

    private void ConfigureSteamClicked(object sender, RoutedEventArgs e) =>
        new SteamImportWindow(database, configureOnly: true) { Owner = this }.ShowDialog();

    private async void TestConnectionClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string provider } || connectionTest is not null)
            return;

        if (isUpdating())
        {
            ConnectionFeedback.Text = "Aguarde ou interrompa a atualização em andamento antes de testar.";
            return;
        }

        using var cancellation = new CancellationTokenSource();
        connectionTest = cancellation;
        ConnectionTests.IsEnabled = false;
        ConnectionFeedback.Text = $"Testando {provider}…";
        try
        {
            ConnectionFeedback.Text = await TestProviderAsync(provider, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            connectionTest = null;
            ConnectionTests.IsEnabled = true;
        }
    }

    private async Task<string> TestProviderAsync(string provider, CancellationToken token)
    {
        try
        {
            if (database.ReadProviderRetry(provider) is { } retry && retry > DateTimeOffset.UtcNow)
                return $"{provider} em pausa até {retry.ToLocalTime():dd/MM HH:mm:ss}. Nenhuma consulta foi enviada.";

            switch (provider)
            {
                case "IGDB":
                    if (new WindowsCredentialStore(IgdbSetupWindow.CredentialTarget).Read() is not { } saved)
                        return "IGDB · Configure o Client ID e o Client Secret antes de testar.";
                    await igdb.TestConnectionAsync(saved.UserName, saved.Secret, token);
                    break;
                case "Wikidata":
                    await CommunityDetailsDownload.TestConnectionAsync(token);
                    break;
                case "Steam":
                    if (await SteamStore.FetchAsync(620, token) is null)
                        return "A loja Steam respondeu, mas não encontrou os dados do jogo de teste.";
                    return "Loja Steam · Conexão de detalhes disponível.";
            }

            return $"{provider} · Conexão disponível.";
        }
        catch (ProviderRateLimitException error)
        {
            try
            {
                database.SaveProviderRetry(provider, error.RetryAt);
            }
            catch (SqliteException)
            {
                return $"{provider} limitou as consultas. Não foi possível salvar a pausa.";
            }

            return $"{provider} limitou as consultas. Tente novamente após {error.RetryAt.ToLocalTime():dd/MM HH:mm:ss}.";
        }
        catch (HttpRequestException error) when (provider == "IGDB" &&
            error.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return "IGDB · A conexão foi recusada. Confira as credenciais do aplicativo Twitch.";
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException
            || error is OperationCanceledException && !token.IsCancellationRequested)
        {
            return $"{provider} · Não foi possível obter uma resposta válida.";
        }
        catch (Exception error) when (error is SqliteException or Win32Exception)
        {
            return $"{provider} · Não foi possível acessar a configuração local.";
        }
    }

    private sealed record SourceOption(string Name, string Status);
}
