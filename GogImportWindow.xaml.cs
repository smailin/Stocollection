using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace GameHub;

public partial class GogImportWindow : Window
{
    private const string AccountAddress = "https://www.gog.com/account/";
    private readonly CancellationTokenSource lifetime = new();
    private bool closed;

    internal GogGame[]? Games { get; private set; }

    public GogImportWindow()
    {
        InitializeComponent();
        GogPage.CreationProperties = new CoreWebView2CreationProperties
        {
            UserDataFolder = Path.Combine(LibraryDatabase.DataDirectory, "gog-sign-in"),
            IsInPrivateModeEnabled = true
        };
        Loaded += OpenLogin;
        Closed += (_, _) =>
        {
            closed = true;
            lifetime.Cancel();
            GogPage.Dispose();
            lifetime.Dispose();
        };
    }

    private async void OpenLogin(object sender, RoutedEventArgs e)
    {
        Loaded -= OpenLogin;
        try
        {
            await GogPage.EnsureCoreWebView2Async();
            if (closed)
                return;

            var browser = GogPage.CoreWebView2;
            browser.Settings.AreDevToolsEnabled = false;
            browser.Settings.IsPasswordAutosaveEnabled = false;
            browser.Settings.IsGeneralAutofillEnabled = false;
            browser.Settings.IsWebMessageEnabled = false;
            browser.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                if (IsGogAddress(args.Uri))
                    browser.Navigate(args.Uri);
            };
            browser.DownloadStarting += (_, args) => args.Cancel = true;
            browser.NavigationStarting += (_, args) =>
            {
                args.Cancel = !IsGogAddress(args.Uri);
                if (!args.Cancel)
                    ReadCollection.IsEnabled = false;
            };
            browser.NavigationCompleted += (_, args) =>
            {
                ReadCollection.IsEnabled = args.IsSuccess && IsAccountOrigin(browser.Source);
                Status.Text = args.IsSuccess ? "" : "Não foi possível abrir a página da GOG.";
            };
            browser.Navigate(AccountAddress);
        }
        catch (Exception error) when (error is WebView2RuntimeNotFoundException or COMException or
            InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            if (!closed)
                Status.Text = "Não foi possível abrir o login da GOG. Verifique o Microsoft Edge WebView2 Runtime.";
        }
    }

    private async void ReadCollectionClicked(object sender, RoutedEventArgs e)
    {
        var browser = GogPage.CoreWebView2;
        if (!IsAccountOrigin(browser.Source))
            return;

        ReadCollection.IsEnabled = false;
        GogPage.IsEnabled = false;
        Status.Text = "Lendo a coleção da GOG…";
        try
        {
            var token = lifetime.Token;
            var games = new Dictionary<string, GogGame>(StringComparer.Ordinal);
            for (var hidden = 0; hidden <= 1; hidden++)
            {
                var pages = 1;
                var hasHidden = false;
                for (var page = 1; page <= pages; page++)
                {
                    Status.Text = $"Lendo coleção da GOG · página {page}…";
                    var payload = await ReadPageAsync(browser, page, hidden, token);
                    var result = ParsePage(payload);
                    pages = Math.Max(pages, result.TotalPages);
                    hasHidden |= result.HasHidden;
                    foreach (var game in result.Games)
                        games.TryAdd(game.Id, game);
                }

                if (!hasHidden)
                    break;
            }

            Games = games.Values.ToArray();
            DialogResult = true;
        }
        catch (OperationCanceledException) when (closed)
        {
        }
        catch (Exception error) when (error is JsonException or COMException or TimeoutException or InvalidOperationException)
        {
            if (!closed)
                Status.Text = "Não foi possível ler a coleção. Confira se você já entrou na GOG e tente novamente.";
        }
        finally
        {
            if (!closed)
            {
                GogPage.IsEnabled = true;
                ReadCollection.IsEnabled = IsAccountOrigin(browser.Source);
            }
        }
    }

    private static async Task<string> ReadPageAsync(CoreWebView2 browser, int page, int hidden, CancellationToken token)
    {
        if (!IsAccountOrigin(browser.Source))
            throw new InvalidOperationException("A sessão saiu do site da GOG.");

        var expression = FormattableString.Invariant($$"""
            (async () => {
                if (location.origin !== "https://www.gog.com") return null;
                const response = await fetch("/account/getFilteredProducts?mediaType=1&sortBy=title&page={{page}}&hiddenFlag={{hidden}}", {
                    credentials: "same-origin",
                    redirect: "error",
                    cache: "no-store",
                    headers: { "Accept": "application/json", "X-Requested-With": "XMLHttpRequest" }
                });
                return response.ok ? await response.text() : null;
            })()
            """);
        var options = JsonSerializer.Serialize(new { expression, awaitPromise = true, returnByValue = true });
        var raw = await browser.CallDevToolsProtocolMethodAsync("Runtime.evaluate", options)
            .WaitAsync(TimeSpan.FromSeconds(30), token);
        using var result = JsonDocument.Parse(raw);
        if (!result.RootElement.TryGetProperty("result", out var response) ||
            !response.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException("A GOG não retornou a coleção.");

        return value.GetString()!;
    }

    internal static (int TotalPages, bool HasHidden, GogGame[] Games) ParsePage(string payload)
    {
        using var json = JsonDocument.Parse(payload);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("products", out var products) || products.ValueKind != JsonValueKind.Array ||
            !root.TryGetProperty("totalPages", out var total) ||
            !int.TryParse(total.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var pages) ||
            pages > 1000)
            throw new JsonException("Formato de coleção GOG inesperado.");

        var games = new List<GogGame>();
        foreach (var product in products.EnumerateArray())
        {
            if (product.ValueKind != JsonValueKind.Object ||
                !product.TryGetProperty("id", out var rawId) ||
                !ulong.TryParse(rawId.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0 ||
                !product.TryGetProperty("title", out var title) || title.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(title.GetString()) ||
                product.TryGetProperty("isMovie", out var movie) && movie.ValueKind == JsonValueKind.True ||
                product.TryGetProperty("isGame", out var isGame) && isGame.ValueKind == JsonValueKind.False)
                continue;

            games.Add(new(id.ToString(CultureInfo.InvariantCulture), title.GetString()!.Trim(), null, null));
        }

        return (pages, root.TryGetProperty("hasHiddenProducts", out var hidden) && hidden.ValueKind == JsonValueKind.True,
            games.ToArray());
    }

    private static bool IsGogAddress(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && (uri.Host == "gog.com" || uri.Host.EndsWith(".gog.com", StringComparison.Ordinal));

    private static bool IsAccountOrigin(string address) =>
        IsGogAddress(address) && new Uri(address).Host == "www.gog.com";
}
