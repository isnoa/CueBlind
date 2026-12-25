using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using KeyShield.Agent.Services;
using KeyShield.Contracts.Protection;

namespace KeyShield.Agent.UI;

/// <summary>
/// Keeps KeyShield running when its window is closed: the window only hides, and the icon next to the clock
/// shows the status, opens the window and ends KeyShield. Use it on the UI thread.
/// </summary>
public sealed class TrayController : IDisposable
{
    private readonly ProtectionControl _control;
    private readonly IPolicyExecutionService _policy;
    private readonly ShortcutController _shortcut;
    private readonly UpdateService _updates;
    private Version? _announced;
    private Dispatcher? _dispatcher;
    private TrayIcon? _icon;
    private Window? _window;
    private Action? _exit;
    private bool _explained;

    public TrayController(
        ProtectionControl control,
        IPolicyExecutionService policy,
        ShortcutController shortcut,
        UpdateService updates)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(shortcut);
        ArgumentNullException.ThrowIfNull(updates);
        _control = control;
        _policy = policy;
        _shortcut = shortcut;
        _updates = updates;
    }

    /// <summary>Returns false when there is no icon. Closing the window then ends KeyShield as usual.</summary>
    public bool Start(Window window, Action exit)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(exit);
        _dispatcher = Dispatcher.CurrentDispatcher;
        _window = window;
        _exit = exit;
        _icon = new TrayIcon();
        _icon.Selected += Open;
        _icon.MenuRequested += ShowMenu;
        window.Closing += OnClosing;
        _policy.StateChanged += OnStateChanged;
        _updates.Changed += OnUpdateChanged;
        Refresh();
        return _icon.TryShow();
    }

    public void Open()
    {
        if (_window is null)
        {
            return;
        }

        _window.Show();
        if (_window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
        }

        _window.Activate();
    }

    public void Dispose()
    {
        _policy.StateChanged -= OnStateChanged;
        _updates.Changed -= OnUpdateChanged;
        // The host may be disposed on another thread; Windows removes the icon of a closed process.
        if (_dispatcher is not null && _dispatcher.CheckAccess())
        {
            _icon?.Dispose();
            _icon = null;
        }
    }

    public ContextMenu CreateMenu()
    {
        var menu = new ContextMenu { Placement = PlacementMode.MousePoint };
        Add("KeyShield 열기(_O)", Open).FontWeight = FontWeights.Bold;
        Add(_control.TogglesOn ? "보호 켜기(_P)" : "보호 끄기(_P)", _shortcut.Toggle);
        if (_control.TogglesOn && _control.IsAnyEnabled)
        {
            // Partly lost: turning it on again must not be the only way to turn it off.
            Add("보호 끄기(_F)", _shortcut.TurnOff);
        }

        if (_updates.Status.Update is { } update)
        {
            // The window shows the progress, and why it is not possible now.
            Add($"{update.Version} 버전으로 업데이트(_U)", InstallUpdate);
        }

        menu.Items.Add(new Separator());
        Add("KeyShield 종료(_X)", Exit);
        return menu;

        MenuItem Add(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
            return item;
        }
    }

    private void ShowMenu()
    {
        ContextMenu menu = CreateMenu();
        // Without the foreground the menu would stay open after a click somewhere else.
        menu.Opened += (_, _) =>
        {
            if (PresentationSource.FromVisual(menu) is HwndSource source)
            {
                SetForegroundWindow(source.Handle);
            }
        };
        menu.IsOpen = true;
    }

    private void Exit()
    {
        if ((_policy.Policy.AudioProtectionEnabled || _policy.Policy.VideoProtectionEnabled)
            && MessageBox.Show(
                "보호가 켜져 있습니다. KeyShield를 종료하면 상태를 더 확인하지 않고 단축키와 자동 보호도 멈춥니다. "
                    + "OBS의 화면과 음소거는 지금 그대로 두며, 다음에 KeyShield를 켜고 보호를 끄면 되돌립니다. 종료할까요?",
                "KeyShield",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return;
        }

        _exit?.Invoke();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        // Ending KeyShield or Windows closes the window regardless of this.
        if (_icon is not { IsVisible: true })
        {
            return;
        }

        e.Cancel = true;
        _window!.Hide();
        if (!_explained)
        {
            _explained = true;
            _shortcut.Show(
                "KeyShield는 계속 실행됩니다. 시계 옆의 방패 아이콘으로 열거나 종료할 수 있습니다.",
                OverlayTone.Neutral);
        }
    }

    private async void InstallUpdate()
    {
        Open();
        await _updates.InstallAsync();
    }

    private void OnUpdateChanged() => _dispatcher?.BeginInvoke(AnnounceUpdate);

    /// <summary>Once for each version, because KeyShield usually runs without its window.</summary>
    private void AnnounceUpdate()
    {
        if (_updates.Status is { Stage: UpdateStage.Available, Update: { } update } && update.Version != _announced)
        {
            _announced = update.Version;
            _icon?.Notify($"KeyShield {update.Version} 버전이 나왔습니다", "여기를 눌러 KeyShield 창에서 업데이트하세요.");
        }
    }

    private void OnStateChanged(object? sender, EventArgs e) => _dispatcher?.BeginInvoke(Refresh);

    private void Refresh()
    {
        _icon?.Set(GetTone(), ProtectionStatusPresenter.DescribeTray(_policy.Policy, _policy.Status));
    }

    private OverlayTone GetTone()
    {
        if (_policy.Status.Overall == ProtectionState.Protected)
        {
            return OverlayTone.Protected;
        }

        return _policy.Policy.AudioProtectionEnabled || _policy.Policy.VideoProtectionEnabled
            ? OverlayTone.Warning
            : OverlayTone.Neutral;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);
}
