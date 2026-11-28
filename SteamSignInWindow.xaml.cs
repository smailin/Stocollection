using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace GameHub;

public partial class SteamSignInWindow : Window
{
    private readonly SteamOpenId login = new();
    private readonly CancellationTokenSource lifetime = new();
    private bool closed;
    private bool verifying;
    internal string? SteamId { get; private set; }

    public SteamSignInWindow()
    {
        InitializeComponent();
        SteamPage.CreationProperties = new CoreWebView2CreationProperties
        {
            UserDataFolder = Path.Combine(LibraryDatabase.DataDirectory, "steam-sign-in"),
            IsInPrivateModeEnabled = true
        };
        Loaded += OpenLogin;
        Closed += (_, _) =>
        {
            closed = true;
            lifetime.Cancel();
            SteamPage.Dispose();
            lifetime.Dispose();
        };
    }

    private async void OpenLogin(object sender, RoutedEventArgs e)
    {
        Loaded -= OpenLogin;
        try
        {
            await SteamPage.EnsureCoreWebView2Async();
            if (closed)
                return;
            var browser = SteamPage.CoreWebView2;
            browser.Settings.AreDevToolsEnabled = false;
            browser.Settings.IsPasswordAutosaveEnabled = false;
            browser.Settings.IsGeneralAutofillEnabled = false;
            browser.Settings.IsWebMessageEnabled = false;
            browser.NewWindowRequested += (_, args) => args.Handled = true;
            browser.DownloadStarting += (_, args) => args.Cancel = true;
            browser.NavigationStarting += OnNavigationStarting;
            browser.NavigationCompleted += (_, args) =>
            {
                if (!closed && !verifying)
                    Status.Text = args.IsSuccess ? "Entre na Steam e autorize a identificação da sua conta."
                        : "A página da Steam não pôde ser carregada. Feche e tente novamente.";
            };
            browser.Navigate(login.LoginAddress);
        }
        catch (Exception error) when (error is WebView2RuntimeNotFoundException or COMException or
            InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            if (!closed)
                Status.Text = "Não foi possível abrir o login. Confira o Microsoft Edge WebView2 Runtime ou informe seu SteamID64.";
        }
    }

    private async void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri))
        {
            e.Cancel = true;
            return;
        }
        if (!login.IsCallback(uri))
        {
            e.Cancel = uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                uri.Host is not ("steamcommunity.com" or "store.steampowered.com" or "login.steampowered.com");
            return;
        }

        e.Cancel = true;
        if (verifying)
            return;
        verifying = true;
        Status.Text = "Confirmando a identificação com a Steam…";
        try
        {
            var id = await login.VerifyAsync(uri, lifetime.Token);
            if (closed)
                return;
            if (id is not null)
            {
                SteamId = id;
                DialogResult = true;
                return;
            }
            Status.Text = "A Steam não confirmou a conta. Feche e tente novamente.";
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            if (!closed)
                Status.Text = "Não foi possível confirmar a conta com a Steam. Feche e tente novamente.";
        }
    }
}
