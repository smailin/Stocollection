using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Navigation;

namespace GameHub;

public partial class SteamGridDbSettingsWindow : Window
{
    private readonly WindowsCredentialStore credentials = new(SteamGridDb.CredentialTarget);

    internal SteamGridDbSettingsWindow()
    {
        InitializeComponent();
        try
        {
            ForgetButton.IsEnabled = credentials.Read() is not null;
            if (ForgetButton.IsEnabled)
                Feedback.Text = "Chave salva. Preencha o campo para substituí-la.";
        }
        catch (Win32Exception)
        {
            Feedback.Text = "Não foi possível ler o Gerenciador de Credenciais do Windows.";
        }
    }

    private void SaveClicked(object sender, RoutedEventArgs e)
    {
        var key = ApiKey.Password.Trim();
        if (key.Length == 0 || key.Any(char.IsWhiteSpace))
        {
            Feedback.Text = "Informe uma chave da API válida.";
            return;
        }

        try
        {
            credentials.Save(SteamGridDb.Name, key);
            DialogResult = true;
        }
        catch (Win32Exception)
        {
            Feedback.Text = "Não foi possível salvar a chave no Windows.";
        }
    }

    private void ForgetClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            credentials.Forget();
            ApiKey.Clear();
            ForgetButton.IsEnabled = false;
            Feedback.Text = "Chave removida.";
        }
        catch (Win32Exception)
        {
            Feedback.Text = "Não foi possível remover a chave no Windows.";
        }
    }

    private void OpenKeyPage(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            Feedback.Text = "Não foi possível abrir as preferências no navegador.";
        }
        e.Handled = true;
    }
}
