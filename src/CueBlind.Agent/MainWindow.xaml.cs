using System.Windows;
using CueBlind.Agent.Services;
using CueBlind.Agent.UI;

namespace CueBlind.Agent;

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

    private void OnOpenBrowserGuide(object sender, RoutedEventArgs e)
    {
        if (!InstalledBrowsers.OpenGuide())
        {
            MessageBox.Show(
                this,
                "브라우저 연결 안내를 열지 못했습니다. CueBlind를 다시 설치해 주세요.",
                "CueBlind",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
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
