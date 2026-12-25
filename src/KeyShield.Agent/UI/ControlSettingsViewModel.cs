using System.ComponentModel;
using System.Windows.Input;
using KeyShield.Agent.Services;
using KeyShield.Agent.Settings;
using KeyShield.Contracts.Policy;

namespace KeyShield.Agent.UI;

public sealed record PositionChoice(OverlayPosition Position, string Name);

/// <param name="Device">The name Windows gives the monitor, or null for the one the user works on.</param>
public sealed record MonitorChoice(string? Device, string Name);

/// <summary>State of the window for the shortcut and automatic protection.</summary>
public sealed class ControlSettingsViewModel : INotifyPropertyChanged
{
    private readonly PreferencesStore _preferences;
    private readonly IPolicyExecutionService _policy;
    private readonly AutoStart _autoStart;
    private readonly Func<Hotkey, bool> _isAvailable;
    private Hotkey? _hotkey;
    private string _message = "";

    public ControlSettingsViewModel(
        PreferencesStore preferences,
        IPolicyExecutionService policy,
        AutoStart autoStart,
        Func<Hotkey, bool> isAvailable,
        IReadOnlyList<DisplayMonitor>? monitors = null)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(autoStart);
        ArgumentNullException.ThrowIfNull(isAvailable);
        _preferences = preferences;
        _policy = policy;
        _autoStart = autoStart;
        _isAvailable = isAvailable;
        AgentPreferences current = preferences.Current;
        _hotkey = current.Hotkey;
        SelectedPosition = Positions.First(choice => choice.Position == current.OverlayPosition);
        Monitors = GetMonitorChoices(monitors ?? DisplayMonitor.GetAll(), current.OverlayMonitor);
        SelectedMonitor = Monitors.First(choice => choice.Device == current.OverlayMonitor);
        AutoProtectVideo = current.AutoProtectVideo;
        AutoProtectAudio = current.AutoProtectAudio;
        AutoRelease = current.AutoRelease;
        StartWithWindows = autoStart.IsEnabled;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>In reading order, three in a row.</summary>
    public IReadOnlyList<PositionChoice> Positions { get; } =
    [
        new(OverlayPosition.TopLeft, "왼쪽 위"),
        new(OverlayPosition.Top, "위"),
        new(OverlayPosition.TopRight, "오른쪽 위"),
        new(OverlayPosition.Left, "왼쪽"),
        new(OverlayPosition.Center, "가운데"),
        new(OverlayPosition.Right, "오른쪽"),
        new(OverlayPosition.BottomLeft, "왼쪽 아래"),
        new(OverlayPosition.Bottom, "아래"),
        new(OverlayPosition.BottomRight, "오른쪽 아래"),
    ];

    public string HotkeyText => _hotkey?.ToString() ?? "없음";

    public PositionChoice SelectedPosition { get; set; }

    public IReadOnlyList<MonitorChoice> Monitors { get; }

    public MonitorChoice SelectedMonitor { get; set; }

    public bool AutoProtectVideo { get; set; }

    public bool AutoProtectAudio { get; set; }

    public bool AutoRelease { get; set; }

    public bool StartWithWindows { get; set; }

    public string Message => _message;

    /// <summary>Takes a pressed key combination. Pressing only a modifier is not a choice yet.</summary>
    public void ChooseHotkey(ModifierKeys modifiers, Key key)
    {
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.None)
        {
            return;
        }

        var hotkey = new Hotkey(modifiers, key);
        if (hotkey.IsAllowed)
        {
            _hotkey = hotkey;
            Notify("");
        }
        else
        {
            Notify("이 조합은 쓸 수 없습니다. F1~F11 같은 기능 키 하나, 또는 Ctrl이나 Alt와 글자·숫자·기능 키 하나를 눌러 주세요. "
                + "복사·붙여넣기처럼 자주 쓰는 조합은 고를 수 없습니다.");
        }
    }

    public void ClearHotkey()
    {
        _hotkey = null;
        Notify("");
    }

    /// <summary>Returns whether everything was saved.</summary>
    public bool Save()
    {
        if (_hotkey is not null && !_isAvailable(_hotkey))
        {
            Notify($"{_hotkey}은(는) 다른 프로그램이 쓰고 있습니다. 다른 단축키를 골라 주세요.");
            return false;
        }

        if (!_preferences.TrySave(new AgentPreferences
            {
                Hotkey = _hotkey,
                OverlayPosition = SelectedPosition.Position,
                OverlayMonitor = SelectedMonitor.Device,
                AutoProtectVideo = AutoProtectVideo,
                AutoProtectAudio = AutoProtectAudio,
                AutoRelease = AutoRelease,
            }))
        {
            Notify("설정을 저장하지 못했습니다.");
            return false;
        }

        bool automatic = AutoProtectVideo || AutoProtectAudio;
        _policy.SetMode(automatic ? ProtectionMode.Automatic : ProtectionMode.Manual);
        var missing = new List<string>();
        foreach ((bool wanted, MediaChannelName channel) in new[]
        {
            (AutoProtectVideo, new MediaChannelName(Contracts.Protection.MediaChannel.Video, "영상")),
            (AutoProtectAudio, new MediaChannelName(Contracts.Protection.MediaChannel.Audio, "오디오")),
        })
        {
            if (wanted && _policy.Policy.Allowlist.Targets.All(target => target.Channel != channel.Channel))
            {
                missing.Add(channel.Name);
            }
        }

        string text = "저장했습니다.";
        if (missing.Count > 0)
        {
            text += $" 주의: {string.Join("·", missing)} 보호를 먼저 'OBS 설정'에서 저장해야 합니다.";
        }
        else if (automatic)
        {
            text += " Chrome의 KeyShield 팝업에서 '로그인·결제 페이지 자동 보호'도 켜 주세요.";
        }

        if (StartWithWindows != _autoStart.IsEnabled)
        {
            if (!_autoStart.TrySet(StartWithWindows))
            {
                Notify(text + " 하지만 Windows 자동 실행 설정은 바꾸지 못했습니다.");
                return false;
            }

            if (StartWithWindows && _autoStart.IsBlockedByWindows)
            {
                text += " 주의: Windows가 KeyShield의 자동 실행을 막고 있습니다. 작업 관리자의 '시작 앱'에서 KeyShield를 켜 주세요.";
            }
        }

        Notify(text);
        return true;
    }

    private static List<MonitorChoice> GetMonitorChoices(IReadOnlyList<DisplayMonitor> monitors, string? saved)
    {
        // Windows names the monitors \\.\DISPLAY1, \\.\DISPLAY2 and so on.
        static string Name(string device) => "모니터 " + string.Concat(device.Where(char.IsAsciiDigit));
        var choices = new List<MonitorChoice> { new(null, "지금 쓰는 모니터 (자동)") };
        choices.AddRange(monitors.Select(monitor =>
            new MonitorChoice(monitor.Device, Name(monitor.Device) + (monitor.IsPrimary ? " (주 모니터)" : ""))));
        if (saved is not null && choices.All(choice => choice.Device != saved))
        {
            choices.Add(new MonitorChoice(saved, Name(saved) + " (연결 안 됨)"));
        }

        return choices;
    }

    private void Notify(string message)
    {
        _message = message;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    private sealed record MediaChannelName(Contracts.Protection.MediaChannel Channel, string Name);
}
