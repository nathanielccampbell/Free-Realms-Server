using Avalonia.Controls;

namespace Launcher.Views;

public partial class Settings : Window
{
    public readonly ViewModels.Settings ViewModel = ViewModels.Settings.Instance;

    public Settings()
    {
        DataContext = ViewModel;

        InitializeComponent();

        WindowStartupLocation = WindowStartupLocation.CenterOwner;
    }

    /// <param name="main">For the launcher section: version, Check for updates and Open logs.</param>
    public Settings(ViewModels.Main main) : this()
    {
        About.DataContext = main;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        ViewModels.Settings.Instance.Save();
    }
}