using System.ComponentModel;
using System.Windows;

namespace GameHub;

public partial class IgdbSetupWindow : Window
{
    internal const string CredentialTarget = "GameHub:IGDB";
    private readonly WindowsCredentialStore credentials = new(CredentialTarget);

    public IgdbSetupWindow()
    {
        InitializeComponent();
        try
        {
            if (credentials.Read() is { } saved)
            {
                ClientId.Text = saved.UserName;
                ClientSecret.Password = saved.Secret;
            }
        }
        catch (Win32Exception)
        {
            Feedback.Text = "Não foi possível ler as credenciais salvas no Windows.";
        }
    }

    private void SaveClicked(object sender, RoutedEventArgs e)
    {
        var clientId = ClientId.Text.Trim();
        var secret = ClientSecret.Password.Trim();
        if (clientId.Length == 0 || secret.Length == 0 || !clientId.All(char.IsAsciiLetterOrDigit))
        {
            Feedback.Text = "Preencha o Client ID e o Client Secret do aplicativo Twitch.";
            return;
        }

        try
        {
            credentials.Save(clientId, secret);
            DialogResult = true;
        }
        catch (Win32Exception)
        {
            Feedback.Text = "Não foi possível salvar as credenciais no Windows.";
        }
    }

    private void RemoveClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            credentials.Forget();
            ClientId.Clear();
            ClientSecret.Clear();
            Feedback.Text = "Credenciais removidas deste computador.";
        }
        catch (Win32Exception)
        {
            Feedback.Text = "Não foi possível remover as credenciais salvas.";
        }
    }
}
