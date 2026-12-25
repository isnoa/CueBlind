using System.ComponentModel;
using System.Windows.Media;
using CueBlind.Agent.Services;
using CueBlind.Agent.Settings;
using CueBlind.Contracts.Protection;

namespace CueBlind.Agent.UI;

public sealed class AgentStatusViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly IPolicyExecutionService _policyService;
    private readonly PreferencesStore _preferences;
    private readonly BrowserConnections? _browsers;
    private bool _disposed;

    public AgentStatusViewModel(
        IPolicyExecutionService policyService,
        PreferencesStore preferences,
        UpdateViewModel? update = null,
        BrowserConnections? browsers = null)
    {
        ArgumentNullException.ThrowIfNull(policyService);
        ArgumentNullException.ThrowIfNull(preferences);
        _policyService = policyService;
        _preferences = preferences;
        Update = update;
        _policyService.StateChanged += OnStateChanged;
        _browsers = browsers;
        if (browsers is not null)
        {
            browsers.Changed += Refresh;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public UpdateViewModel? Update { get; }

    /// <summary>What the window says first. Protection that is only turned off is no problem to solve.</summary>
    public ChannelStatus Overall => ProtectionStatusPresenter.DescribeOverall(
        _policyService.Policy, _policyService.Status, _preferences.Current.Hotkey);

    public ChannelStatus Camera => Describe(MediaChannel.Camera);

    public ChannelStatus Screen => Describe(MediaChannel.Screen);

    public ChannelStatus Audio => Describe(MediaChannel.Audio);

    public ImageSource Shield
    {
        get
        {
            var image = new DrawingImage(TrayIcon.CreateShield(Overall.Tone));
            image.Freeze();
            return image;
        }
    }

    public string ControlText =>
        $"단축키: {_preferences.Current.Hotkey?.ToString() ?? "없음"}, 자동 보호: {ProtectionStatusPresenter.DescribeAutomatic(_preferences.Current)}";

    /// <summary>Which browsers are connected, or what is wrong with one.</summary>
    public string BrowserText => _browsers is null ? "" : BrowserViewModel.Summarize(_browsers.GetLinks([]));

    public string RuntimeScopeText => "보호는 OBS로 나가는 화면과 마이크 소리에만 적용됩니다. 카메라나 마이크를 직접 쓰는 다른 앱은 보호되지 않습니다.";

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _policyService.StateChanged -= OnStateChanged;
        if (_browsers is not null)
        {
            _browsers.Changed -= Refresh;
        }
    }

    /// <summary>Shows changed settings.</summary>
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

    private ChannelStatus Describe(MediaChannel channel) =>
        ProtectionStatusPresenter.DescribeChannel(_policyService.Policy, _policyService.Status, channel);

    private void OnStateChanged(object? sender, EventArgs e) => Refresh();
}
