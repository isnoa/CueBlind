using System.Windows;
using KeyShield.Agent.UI;

namespace KeyShield.Agent;

public partial class MainWindow : Window
{
    private readonly AgentStatusViewModel _viewModel;
    private readonly Func<ObsSettingsWindow>? _createObsSettings;
    private readonly Func<ControlSettingsWindow>? _createControlSettings;

    public MainWindow(
        AgentStatusViewModel viewModel,
        Func<ObsSettingsWindow>? createObsSettings = null,
        Func<ControlSettingsWindow>? createControlSettings = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        Theme.Attach(this);
        _viewModel = viewModel;
        DataContext = viewModel;
        _createObsSettings = createObsSettings;
        _createControlSettings = createControlSettings;
        ObsSettingsButton.IsEnabled = createObsSettings is not null;
        ControlSettingsButton.IsEnabled = createControlSettings is not null;
    }

    private void OnOpenObsSettings(object sender, RoutedEventArgs e)
    {
        Open(_createObsSettings?.Invoke());
    }

    private void OnOpenControlSettings(object sender, RoutedEventArgs e)
    {
        Open(_createControlSettings?.Invoke());
    }

    private async void OnInstallUpdate(object sender, RoutedEventArgs e)
    {
        if (_viewModel.Update is { } update)
        {
            await update.InstallAsync();
        }
    }

    private async void OnCheckForUpdate(object sender, RoutedEventArgs e)
    {
        if (_viewModel.Update is { } update)
        {
            await update.CheckAsync();
        }
    }

    private void Open(Window? window)
    {
        if (window is not null)
        {
            window.Owner = this;
            window.ShowDialog();
            // The shortcut and the choice for automatic protection are shown here.
            _viewModel.Refresh();
        }
    }
}
