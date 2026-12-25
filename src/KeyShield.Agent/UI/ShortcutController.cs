using System.Windows.Threading;
using KeyShield.Agent.Logging;
using KeyShield.Agent.Services;
using KeyShield.Agent.Settings;

namespace KeyShield.Agent.UI;

/// <summary>
/// Connects the shortcut to protection, and shows the result of the shortcut and of automatic protection
/// at the place the user chose. Use it on the UI thread.
/// </summary>
public sealed class ShortcutController : IDisposable
{
    private readonly ProtectionControl _control;
    private readonly PreferencesStore _preferences;
    private readonly ISafeAgentLogger _logger;
    private readonly HotkeyRegistration _hotkey = new();
    private Dispatcher? _dispatcher;
    private StatusOverlay? _overlay;
    private bool _paused;
    private volatile bool _disposed;

    public ShortcutController(ProtectionControl control, PreferencesStore preferences, ISafeAgentLogger logger)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentNullException.ThrowIfNull(logger);
        _control = control;
        _preferences = preferences;
        _logger = logger;
    }

    public StatusOverlay? Overlay => _overlay;

    public void Start()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _hotkey.Pressed += Toggle;
        _control.Notified += OnNotified;
        if (!Resume())
        {
            Show("단축키를 다른 프로그램이 쓰고 있습니다. KeyShield 창에서 바꿔 주세요.", OverlayTone.Warning);
        }

        _dispatcher.BeginInvoke(Prepare, DispatcherPriority.ApplicationIdle);
    }

    private void Prepare()
    {
        if (!_disposed && _overlay is null)
        {
            _overlay = new StatusOverlay();
            _overlay.Prepare();
        }
    }

    /// <summary>Releases the shortcut, so that the settings window can read it as normal keys.</summary>
    public void Pause()
    {
        _paused = true;
        _hotkey.TrySet(null);
    }

    /// <summary>Uses the saved shortcut. Returns false when another program uses it.</summary>
    public bool Resume()
    {
        _paused = false;
        return Refresh();
    }

    /// <summary>Uses the saved shortcut after it was changed, except while the shortcut is paused.</summary>
    public bool Refresh() => _hotkey.TrySet(_paused ? null : _preferences.Current.Hotkey);

    /// <summary>Checks that no other program uses a shortcut. The saved one stays in use.</summary>
    public bool IsAvailable(Hotkey hotkey)
    {
        bool available = _hotkey.TrySet(hotkey);
        Refresh();
        return available;
    }

    public void Show(string text, OverlayTone tone) => Show([new StatusLine(null, text, tone)]);

    /// <summary>Shows a place that is not saved yet.</summary>
    public void Preview(string text, OverlayPosition position, string? monitor) =>
        Show([new StatusLine(null, text, OverlayTone.Neutral)], (position, monitor));

    private void Show(
        IReadOnlyList<StatusLine> lines,
        (OverlayPosition Position, string? Monitor)? place = null,
        bool keep = false,
        bool stay = false)
    {
        if (_disposed)
        {
            // A message that was still waiting when KeyShield was closed.
            return;
        }

        _overlay ??= new StatusOverlay();
        (OverlayPosition position, string? monitor) =
            place ?? (_preferences.Current.OverlayPosition, _preferences.Current.OverlayMonitor);
        _overlay.ShowStatus(lines, position, monitor, keep, stay);
    }

    public void Dispose()
    {
        _disposed = true;
        _control.Notified -= OnNotified;
        // The host may be disposed on another thread; Windows removes the shortcut with the process.
        if (_dispatcher is not null && _dispatcher.CheckAccess())
        {
            _hotkey.Dispose();
            _overlay?.Close();
        }
    }

    /// <summary>Turns protection on or off, for the shortcut and the menu of the tray icon.</summary>
    public void Toggle() => Change(_control.ToggleAsync);

    /// <summary>Turns off what is on, for the menu of the tray icon.</summary>
    public void TurnOff() => Change(_control.TurnOffAsync);

    private async void Change(Func<Task> change)
    {
        try
        {
            await change();
        }
        catch (Exception ex)
        {
            _logger.Error(SafeLogEvents.UnhandledException, ex);
            Show("보호 상태를 바꾸지 못했습니다. KeyShield 창을 확인해 주세요.", OverlayTone.Warning);
        }
    }

    private void OnNotified(ProtectionNotice notice)
    {
        _dispatcher?.BeginInvoke(() => Show(
            ProtectionStatusPresenter.DescribeNotice(notice, _preferences.Current.Hotkey),
            keep: notice.Status is null,
            stay: notice.IsRelease));
    }
}
