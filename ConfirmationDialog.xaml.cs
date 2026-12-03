using System.Windows;

namespace GameHub;

public partial class ConfirmationDialog : Window
{
    private ConfirmationDialog(Window owner, string title, string message, string accept, string? decline)
    {
        InitializeComponent();
        Owner = owner;
        Title = DialogHeading.Text = title;
        Message.Text = message;
        AcceptButton.Content = accept;
        AcceptButton.IsDefault = decline is null;
        AcceptButton.IsCancel = decline is null;
        DeclineButton.Content = decline;
        DeclineButton.IsDefault = DeclineButton.IsCancel = decline is not null;
        DeclineButton.Visibility = decline is null ? Visibility.Collapsed : Visibility.Visible;
        Loaded += (_, _) => (decline is null ? AcceptButton : DeclineButton).Focus();
    }

    internal static bool Ask(Window owner, string title, string message, string accept = "Sim", string decline = "Não") =>
        new ConfirmationDialog(owner, title, message, accept, decline).ShowDialog() == true;

    internal static void Acknowledge(Window owner, string title, string message) =>
        new ConfirmationDialog(owner, title, message, "OK", null).ShowDialog();

    private void AcceptClicked(object sender, RoutedEventArgs e) => DialogResult = true;
}
