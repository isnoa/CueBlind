using System.Windows;
using System.Windows.Threading;
using CueBlind.Agent.Services;

namespace CueBlind.Agent.UI;

public partial class BrowserWindow : Window
{
    private readonly BrowserViewModel _viewModel;
    private readonly UpdateService _updates;

    public BrowserWindow(BrowserConnections connections, UpdateService updates)
    {
        InitializeComponent();
        Theme.Attach(this);
        _updates = updates;
        _viewModel = new BrowserViewModel(connections, updates);
        DataContext = _viewModel;
        // The user follows the guide next to this window and sees when it worked.
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => _viewModel.Refresh();
        Loaded += (_, _) => timer.Start();
        Closed += (_, _) => timer.Stop();
    }

    private async void OnAct(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: BrowserRow row })
        {
            return;
        }

        switch (row.Action)
        {
            case BrowserAction.Connect:
                OpenGuide(row.Id, GuidePart.Connect);
                break;

            case BrowserAction.ShowExtensionUpdate:
                OpenGuide(row.Id, GuidePart.Update);
                break;

            case BrowserAction.InstallProgramUpdate:
                // The main window shows how far it is, and why it does not start while protection is on.
                Close();
                await _updates.InstallAsync();
                break;

            case BrowserAction.CheckForProgramUpdate:
                await _updates.CheckAsync();
                _viewModel.Refresh();
                break;
        }
    }

    private void OnMore(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkContentElement { DataContext: BrowserRow row })
        {
            OpenGuide(row.Id, GuidePart.More);
        }
    }

    private void OnConnectOther(object sender, RoutedEventArgs e) => OpenGuide("other", GuidePart.Connect);

    private void OpenGuide(string browser, GuidePart part)
    {
        if (!InstalledBrowsers.OpenGuide(browser, part))
        {
            MessageBox.Show(
                this,
                "브라우저 연결 안내를 열지 못했습니다. CueBlind를 다시 설치해 주세요.",
                "CueBlind",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }
}
