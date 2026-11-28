using System.IO;
using System.Net;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace GameHub;

public partial class GameMediaWindow : Window
{
    private bool closed;

    internal GameMediaWindow(string title, Uri address, string? element, Uri? attribution)
    {
        InitializeComponent();
        Title = title;
        MediaView.CreationProperties = new CoreWebView2CreationProperties
        {
            UserDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GameHub", "webview")
        };
        Loaded += async (_, _) => await OpenMediaAsync(address, element);
        if (attribution is not null)
        {
            AttributionButton.Visibility = Visibility.Visible;
            AttributionButton.Click += (_, _) => MediaView.CoreWebView2?.Navigate(attribution.AbsoluteUri);
        }
        Closed += (_, _) =>
        {
            closed = true;
            MediaView.Dispose();
        };
    }

    private async Task OpenMediaAsync(Uri address, string? element)
    {
        try
        {
            await MediaView.EnsureCoreWebView2Async();
            if (closed)
                return;

            var browser = MediaView.CoreWebView2;
            browser.Settings.AreDevToolsEnabled = false;
            browser.NewWindowRequested += (_, args) => args.Handled = true;
            browser.DownloadStarting += (_, args) => args.Cancel = true;
            browser.NavigationStarting += (_, args) =>
                args.Cancel = args.Uri != "about:blank" && StoreProfile.WebUrl(args.Uri) is null &&
                    !(element is not null && args.Uri.StartsWith("data:text/html", StringComparison.Ordinal));
            browser.NavigationCompleted += (_, args) =>
            {
                MediaView.Visibility = args.IsSuccess ? Visibility.Visible : Visibility.Collapsed;
                MediaStatus.Visibility = args.IsSuccess ? Visibility.Collapsed : Visibility.Visible;
                MediaStatus.Text = "Não foi possível carregar a mídia.";
            };

            MediaView.Visibility = Visibility.Visible;
            if (element is null)
                browser.Navigate(address.AbsoluteUri);
            else
                browser.NavigateToString(CreateMediaPage(address, element));
        }
        catch (Exception error) when (error is WebView2RuntimeNotFoundException or InvalidOperationException or
            System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            if (closed)
                return;

            MediaView.Visibility = Visibility.Collapsed;
            MediaStatus.Text = error is WebView2RuntimeNotFoundException
                ? "O Microsoft Edge WebView2 Runtime é necessário para exibir a mídia."
                : "Não foi possível abrir o visualizador de mídia.";
        }
    }

    private static string CreateMediaPage(Uri address, string element)
    {
        var source = WebUtility.HtmlEncode(address.AbsoluteUri);
        var media = element == "video"
            ? $"""<video src="{source}" controls autoplay playsinline onerror="showError(this)"></video>"""
            : $"""<img src="{source}" alt="Imagem do jogo" onerror="showError(this)">""";

        return $$"""
            <!doctype html>
            <html lang="pt-BR">
            <meta charset="utf-8">
            <style>
                body { margin: 0; height: 100vh; display: grid; place-items: center; background: #0b121a; color: #f0f5fb; font: 15px "Segoe UI", sans-serif; }
                img, video { max-width: 100vw; max-height: 100vh; object-fit: contain; }
                video { width: 100%; height: 100%; }
            </style>
            <script>
                function showError(media) {
                    media.remove();
                    document.getElementById('error').hidden = false;
                }
            </script>
            <body>
                {{media}}
                <p id="error" hidden>Não foi possível carregar a mídia.</p>
            </body>
            </html>
            """;
    }
}
