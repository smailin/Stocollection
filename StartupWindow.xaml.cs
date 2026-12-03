using System.Windows;

namespace GameHub;

public partial class StartupWindow : Window
{
    public StartupWindow()
    {
        InitializeComponent();
        StartupVersion.Text = $"v{App.VersionLabel}";
    }
}
