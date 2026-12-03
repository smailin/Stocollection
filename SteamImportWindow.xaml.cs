using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using Microsoft.Data.Sqlite;

namespace GameHub;

public partial class SteamImportWindow : Window
{
    private readonly LibraryDatabase database;
    private readonly WindowsCredentialStore credentials = new();
    private bool hasSavedCredentials;
    private bool importing;
    private readonly bool configureOnly;
    internal Game[]? ImportedCatalog { get; private set; }
    internal HashSet<uint> ImportedAppIds { get; } = [];

    internal SteamImportWindow(LibraryDatabase database, bool configureOnly = false)
    {
        this.database = database;
        this.configureOnly = configureOnly;
        InitializeComponent();
        LoadCredentials();
        if (configureOnly)
        {
            Title = SteamDialogHeading.Text = "Configurar Steam";
            StartImport.Content = "Salvar no Windows";
            RememberCredentials.Visibility = Visibility.Collapsed;
            SteamCredentialHint.Text = "O SteamID64 e a chave serão guardados no seu perfil do Windows.";
        }
        Loaded += (_, _) => SteamSignInButton.Focus();
        Closing += (_, args) => args.Cancel = importing;
    }

    private void SteamSignInClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new SteamSignInWindow { Owner = this };
        if (dialog.ShowDialog() != true || dialog.SteamId is not { } id)
            return;

        var previousId = SteamId.Text.Trim();
        if (previousId.Length > 0 && previousId != id)
            ApiKey.Clear();
        SteamId.Text = id;
        Feedback.Text = ApiKey.Password.Length == 0
            ? "Conta Steam confirmada. Informe a chave da API para sincronizar a biblioteca."
            : "Conta Steam confirmada.";
        (ApiKey.Password.Length == 0 ? (System.Windows.Controls.Control)ApiKey : StartImport).Focus();
    }

    private async void ImportClicked(object sender, RoutedEventArgs e)
    {
        var apiKey = ApiKey.Password.Trim();
        if (!ulong.TryParse(SteamId.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
            id == 0 || apiKey.Length == 0)
        {
            Feedback.Text = "Informe o SteamID64 numérico e a chave da API.";
            return;
        }

        if (configureOnly)
        {
            try
            {
                credentials.Save(id.ToString(CultureInfo.InvariantCulture), apiKey);
                DialogResult = true;
            }
            catch (Win32Exception)
            {
                Feedback.Text = "Não foi possível salvar as credenciais no Windows.";
            }
            return;
        }

        importing = true;
        StartImport.IsEnabled = CancelImport.IsEnabled = SteamId.IsEnabled = ApiKey.IsEnabled = SteamSignInButton.IsEnabled = false;
        RememberCredentials.IsEnabled = ForgetCredentials.IsEnabled = false;
        Feedback.Text = "Consultando a biblioteca da Steam…";
        try
        {
            var games = await SteamLibrary.FetchAsync(id, apiKey);
            var credentialFeedback = UpdateCredentials(id, apiKey);
            if (games.Length == 0)
            {
                Feedback.Text = "A Steam retornou uma biblioteca vazia." + credentialFeedback;
                return;
            }

            Feedback.Text = "Salvando no Stocollection…";
            var result = await Task.Run(() =>
            {
                var changes = database.ImportSteam(games);
                return (Catalog: database.Load(), changes.Added, changes.Updated);
            });

            ImportedCatalog = result.Catalog;
            ImportedAppIds.UnionWith(games.Select(game => game.AppId));
            if (!hasSavedCredentials)
                ApiKey.Clear();
            Feedback.Text = $"Jogos retornados: {games.Length}. Adicionados: {result.Added}. Atualizados: {result.Updated}." + credentialFeedback;
        }
        catch (InvalidDataException error)
        {
            Feedback.Text = error.Message;
        }
        catch (ProviderRateLimitException error)
        {
            Feedback.Text = $"A Steam limitou as consultas. Tente novamente após {error.RetryAt.ToLocalTime():dd/MM HH:mm}.";
        }
        catch (JsonException)
        {
            Feedback.Text = "A Steam retornou uma lista que o Stocollection não conseguiu ler.";
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            Feedback.Text = "Não foi possível consultar a Steam. Confira a conexão e tente novamente.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException)
        {
            Feedback.Text = "Não foi possível concluir a atualização da biblioteca no computador.";
        }
        finally
        {
            importing = false;
            StartImport.IsEnabled = CancelImport.IsEnabled = SteamId.IsEnabled = ApiKey.IsEnabled = SteamSignInButton.IsEnabled = true;
            RememberCredentials.IsEnabled = true;
            ForgetCredentials.IsEnabled = hasSavedCredentials;
        }
    }

    private void LoadCredentials()
    {
        try
        {
            if (credentials.Read() is not { } saved)
                return;

            SteamId.Text = saved.UserName;
            ApiKey.Password = saved.Secret;
            RememberCredentials.IsChecked = true;
            hasSavedCredentials = ForgetCredentials.IsEnabled = true;
        }
        catch (Win32Exception)
        {
            Feedback.Text = "Não foi possível ler as credenciais salvas no Windows.";
            hasSavedCredentials = ForgetCredentials.IsEnabled = true;
        }
    }

    private string UpdateCredentials(ulong id, string key)
    {
        try
        {
            if (RememberCredentials.IsChecked == true)
            {
                credentials.Save(id.ToString(CultureInfo.InvariantCulture), key);
                hasSavedCredentials = true;
            }
            else if (hasSavedCredentials)
            {
                credentials.Forget();
                hasSavedCredentials = false;
            }

            return "";
        }
        catch (Win32Exception)
        {
            return " Não foi possível atualizar as credenciais salvas no Windows.";
        }
    }

    private void ForgetClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            credentials.Forget();
            hasSavedCredentials = ForgetCredentials.IsEnabled = false;
            RememberCredentials.IsChecked = false;
            SteamId.Clear();
            ApiKey.Clear();
            Feedback.Text = "Credenciais removidas deste computador.";
        }
        catch (Win32Exception)
        {
            Feedback.Text = "Não foi possível remover as credenciais salvas no Windows.";
        }
    }
}
