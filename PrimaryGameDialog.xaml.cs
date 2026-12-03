using System.Windows;
using System.Windows.Controls;

namespace GameHub;

public partial class PrimaryGameDialog : Window
{
    private readonly string? currentId;
    internal string? SelectedId => (Options.SelectedItem as PrimaryGameOption)?.Id;

    internal PrimaryGameDialog(Window owner, PrimaryGameOption[] options, string? currentId = null,
        string? heading = null, string? instructions = null, string? action = null)
    {
        this.currentId = currentId;
        InitializeComponent();
        Owner = owner;
        Title = Heading.Text = heading ?? (currentId is null ? "Mesclar jogos" : "Trocar jogo primário");
        Accept.Content = action ?? (currentId is null ? "Mesclar" : "Trocar");
        if (instructions is not null)
            Instructions.Text = instructions;
        Options.ItemsSource = options;
        if (currentId is not null)
            Options.SelectedItem = options.FirstOrDefault(option => option.Id == currentId);
        Loaded += (_, _) => Options.Focus();
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Accept is not null)
            Accept.IsEnabled = SelectedId is { } selected && selected != currentId;
    }

    private void AcceptClicked(object sender, RoutedEventArgs e)
    {
        if (SelectedId is { } selected && selected != currentId)
            DialogResult = true;
    }
}
