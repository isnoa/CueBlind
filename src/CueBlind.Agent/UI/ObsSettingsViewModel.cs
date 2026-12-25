using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CueBlind.Agent.Modules.Obs;
using CueBlind.Contracts.Protection;

namespace CueBlind.Agent.UI;

/// <summary>One source or input of OBS in the list of what protection keeps out of the stream.</summary>
/// <param name="kind">What it is, in the user's words, or null while only the saved choice is known.</param>
public sealed class SourceChoice(string name, string? kind, bool isProtected) : INotifyPropertyChanged
{
    private bool _isProtected = isProtected;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name { get; } = name;

    public string Kind => kind ?? (_isProtected ? "" : "막지 않음");

    /// <summary>A source that can show both the camera and the screen is in two lists.</summary>
    public bool IsProtected
    {
        get => _isProtected;
        set
        {
            _isProtected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsProtected)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Kind)));
        }
    }
}

/// <summary>State of the OBS settings window. The typed password is passed in and never kept here.</summary>
public sealed class ObsSettingsViewModel : INotifyPropertyChanged
{
    private readonly ObsSetupService _setup;
    private string _portText;
    private string? _selectedScene;
    private string _message = "";
    private bool _isBusy;
    private bool _hasStoredPassword;
    private bool _isConfigured;
    private bool _protectCamera;
    private bool _protectScreen;
    private bool _muteMicrophones;
    private bool _hideSources;
    private bool _isListLoaded;

    public ObsSettingsViewModel(ObsSetupService setup)
    {
        ArgumentNullException.ThrowIfNull(setup);
        _setup = setup;
        ObsSettings? settings = setup.LoadSettings();
        _portText = (settings?.Port ?? ObsWebSocketClient.DefaultPort).ToString(CultureInfo.InvariantCulture);
        _isConfigured = settings is not null;
        _protectCamera = settings?.ProtectCamera ?? true;
        _protectScreen = settings?.ProtectScreen ?? true;
        _muteMicrophones = settings?.MuteMicrophones ?? false;
        _hideSources = settings?.VideoMethod == ObsVideoMethod.HideSources;
        if (!string.IsNullOrEmpty(settings?.PrivacyScene))
        {
            Scenes.Add(settings.PrivacyScene);
            _selectedScene = settings.PrivacyScene;
        }

        // Until OBS is asked, only the saved exceptions are known.
        ShowPictures(null, settings?.KeepVisible ?? []);
        ShowSources(AudioSources, null, settings?.KeepAudible ?? []);
        ReadStoredPasswordState();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<string> Scenes { get; } = [];

    public ObservableCollection<SourceChoice> CameraSources { get; } = [];

    public ObservableCollection<SourceChoice> ScreenSources { get; } = [];

    public ObservableCollection<SourceChoice> AudioSources { get; } = [];

    public string PortText
    {
        get => _portText;
        set => Set(() => _portText = value);
    }

    public string? SelectedScene
    {
        get => _selectedScene;
        set => Set(() => _selectedScene = value);
    }

    /// <summary>Hides the cameras and captures of the current scene instead of switching the scene.</summary>
    public bool HideSources
    {
        get => _hideSources;
        set => Set(() => _hideSources = value);
    }

    public bool SwitchScene
    {
        get => !_hideSources;
        set => HideSources = !value;
    }

    public bool ProtectCamera
    {
        get => _protectCamera;
        set => Set(() => _protectCamera = value);
    }

    public bool ProtectScreen
    {
        get => _protectScreen;
        set => Set(() => _protectScreen = value);
    }

    /// <summary>Off until the user turns it on, because it also mutes speech.</summary>
    public bool MuteMicrophones
    {
        get => _muteMicrophones;
        set => Set(() => _muteMicrophones = value);
    }

    public string Message => _message;

    public bool HasStoredPassword => _hasStoredPassword;

    public string PasswordHint => _hasStoredPassword
        ? "저장된 비밀번호가 있습니다. 바꿀 때만 입력하세요."
        : "OBS의 도구 → WebSocket 서버 설정 → 서버 정보 표시에서 확인할 수 있습니다.";

    public bool IsIdle => !_isBusy;

    public string SourcesHint => _hideSources
        ? "계속 내보낼 것만 체크를 빼세요. 나중에 추가한 것도 막습니다."
        : "체크한 것이 보호 장면에 있으면 '보호 중'으로 표시하지 않습니다. 계속 내보낼 것만 체크를 빼세요.";

    /// <summary>Shown instead of an empty list.</summary>
    public string EmptyListHint => _isListLoaded
        ? "OBS에 해당하는 것이 없습니다. 나중에 추가하면 막습니다."
        : _isConfigured
            ? "지금은 모두 막습니다. 고르려면 OBS를 켜고 '목록 불러오기'를 누르세요."
            : "'목록 불러오기'를 누르면 고를 수 있습니다. 고르지 않으면 모두 막습니다.";

    public bool CanChooseScene => !_isBusy && !_hideSources;

    public bool CanSave => !_isBusy && (_hideSources || !string.IsNullOrEmpty(_selectedScene));

    public bool CanRemove => !_isBusy && (_isConfigured || _hasStoredPassword);

    public Task LoadScenesAsync(string password)
    {
        return RunAsync("OBS에 연결하는 중입니다.", async port =>
        {
            await ReadListsAsync(port, password);
            return !_hideSources && _selectedScene is null
                ? "목록을 불러왔습니다. 카메라가 나오지 않는 장면을 고르세요."
                : "목록을 불러왔습니다.";
        });
    }

    /// <summary>
    /// Shows the saved choices with what OBS has now, when the window opens. Only the exceptions are saved,
    /// so without this the lists are empty and look as if nothing was saved.
    /// </summary>
    public Task ShowSavedAsync()
    {
        return !_isConfigured || !_hasStoredPassword
            ? Task.CompletedTask
            : RunAsync(
                "OBS에서 목록을 불러오는 중입니다.",
                async port =>
                {
                    await ReadListsAsync(port, "");
                    return "";
                },
                describeFailure: detail => DescribeFailure(detail) + " 저장한 설정은 그대로입니다.");
    }

    public Task SaveAsync(string password)
    {
        string scene = _selectedScene ?? "";
        if (!CanSave)
        {
            return Task.CompletedTask;
        }

        return RunAsync("OBS에서 확인한 뒤 저장하는 중입니다.", async port =>
        {
            if (!_isListLoaded)
            {
                await ReadListsAsync(port, password);
            }

            ObsSaveResult result = await _setup.SaveAsync(
                new ObsSettings
                {
                    Port = port,
                    PrivacyScene = scene,
                    VideoMethod = _hideSources ? ObsVideoMethod.HideSources : ObsVideoMethod.SwitchScene,
                    ProtectCamera = _protectCamera,
                    ProtectScreen = _protectScreen,
                    MuteMicrophones = _muteMicrophones,
                    KeepVisible = GetExcluded(CameraSources.Concat(ScreenSources)),
                    KeepAudible = GetExcluded(AudioSources),
                },
                password);
            _isConfigured = true;
            ReadStoredPasswordState();

            // The time makes it visible that saving again did something. The lists already show what was saved.
            var lines = new List<string> { $"저장했습니다. ({DateTime.Now:HH:mm:ss})" };
            foreach (MediaChannel channel in result.NothingToProtect)
            {
                lines.Add(channel == MediaChannel.Audio
                    ? "주의: " + ProtectionStatusPresenter.DescribeObsDetail(ObsDetailCodes.MicrophoneNotFound)
                    : $"참고: 지금 장면에는 막을 {(channel == MediaChannel.Camera ? "카메라가" : "화면이")} 없습니다.");
            }

            if (result.IsCurrentScene)
            {
                lines.Add("주의: 지금 방송 중인 장면을 골랐습니다. 보호를 켜도 화면이 바뀌지 않습니다.");
            }

            lines.AddRange(result.ContentProblems
                .Select(problem => "주의: " + ProtectionStatusPresenter.DescribeObsDetail(problem)));

            if (result.HasTransitionOverride)
            {
                lines.Add("주의: " + ProtectionStatusPresenter.DescribeObsDetail(
                    ObsDetailCodes.TransitionOverrideUnsupported));
            }

            if (result.StudioModeEnabled)
            {
                lines.Add("주의: " + ProtectionStatusPresenter.DescribeObsDetail(ObsDetailCodes.StudioModeUnsupported));
            }

            return string.Join(Environment.NewLine, lines);
        },
        describeFailure: DescribeSaveFailure);
    }

    public Task RemoveAsync()
    {
        return RunAsync(
            "설정을 지우는 중입니다.",
            async _ =>
            {
                await _setup.RemoveAsync();
                _isConfigured = false;
                _selectedScene = null;
                _protectCamera = true;
                _protectScreen = true;
                _muteMicrophones = false;
                _hideSources = false;
                _isListLoaded = false;
                Scenes.Clear();
                CameraSources.Clear();
                ScreenSources.Clear();
                AudioSources.Clear();
                ReadStoredPasswordState();
                return "OBS 설정과 저장된 비밀번호를 지웠습니다. OBS의 현재 장면, 숨긴 소스, 음소거는 바꾸지 않았습니다.";
            },
            requiresPort: false);
    }

    private async Task ReadListsAsync(int port, string password)
    {
        ObsSceneList list = await _setup.LoadScenesAsync(port, password);
        string? previous = _selectedScene;
        Scenes.Clear();
        foreach (string scene in list.Scenes)
        {
            Scenes.Add(scene);
        }

        // Never preselect a scene the user did not choose.
        _selectedScene = previous is not null && Scenes.Contains(previous) ? previous : null;
        ShowPictures(list.PictureSources, GetExcluded(CameraSources.Concat(ScreenSources)));
        ShowSources(AudioSources, list.AudioSources, GetExcluded(AudioSources));
        _isListLoaded = true;
    }

    private static string[] GetExcluded(IEnumerable<SourceChoice> choices) =>
        [.. choices.Where(choice => !choice.IsProtected).Select(choice => choice.Name).Distinct()];

    private void ShowPictures(IReadOnlyList<ObsInput>? found, IReadOnlyList<string> excluded)
    {
        var all = new List<SourceChoice>();
        ShowSources(all, found, excluded);
        Dictionary<string, ObsPicture> pictures =
            (found ?? []).ToDictionary(input => input.Name, input => ObsSceneContent.GetPicture(input.Kind));
        CameraSources.Clear();
        ScreenSources.Clear();
        foreach (SourceChoice choice in all)
        {
            // Without an answer of OBS nobody knows what it shows, so it is in both.
            ObsPicture picture = pictures.GetValueOrDefault(choice.Name, ObsPicture.Either);
            if (ObsSceneContent.CanShow(picture, MediaChannel.Camera))
            {
                CameraSources.Add(choice);
            }

            if (ObsSceneContent.CanShow(picture, MediaChannel.Screen))
            {
                ScreenSources.Add(choice);
            }
        }
    }

    /// <summary>Everything is protected unless the user excluded it, also what was added to OBS since then.</summary>
    /// <param name="found">What OBS answered, or null before it was asked.</param>
    private static void ShowSources(
        ICollection<SourceChoice> choices,
        IReadOnlyList<ObsInput>? found,
        IReadOnlyList<string> excluded)
    {
        choices.Clear();
        foreach (ObsInput input in found ?? [])
        {
            choices.Add(new SourceChoice(input.Name, DescribeKind(input.Kind), !excluded.Contains(input.Name)));
        }

        // Kept, because it can belong to another scene collection.
        foreach (string name in excluded.Except((found ?? []).Select(input => input.Name)))
        {
            choices.Add(new SourceChoice(name, found is null ? null : "지금 OBS에 없음", isProtected: false));
        }
    }

    private static string DescribeKind(string kind) => kind switch
    {
        "dshow_input" or "decklink-input" => "카메라",
        "monitor_capture" => "화면 캡처",
        "window_capture" => "창 캡처",
        "game_capture" => "게임 캡처",
        "browser_source" => "브라우저",
        "ffmpeg_source" or "vlc_source" => "미디어",
        "wasapi_input_capture" => "마이크",
        _ => "기타",
    };

    private static string DescribeFailure(string detail) =>
        ProtectionStatusPresenter.DescribeObsDetail(detail) ?? "OBS 설정을 처리하지 못했습니다.";

    /// <summary>Without this a reason such as "check that OBS runs" does not tell that nothing was saved.</summary>
    private static string DescribeSaveFailure(string detail) =>
        detail is ObsDetailCodes.ProtectionActive or ObsDetailCodes.SettingsSaveFailed
            ? DescribeFailure(detail) // Says so itself.
            : "저장하지 못했습니다. " + DescribeFailure(detail);

    private async Task RunAsync(
        string progress,
        Func<int, Task<string>> action,
        bool requiresPort = true,
        Func<string, string>? describeFailure = null)
    {
        if (_isBusy)
        {
            return;
        }

        if ((!int.TryParse(_portText, NumberStyles.None, CultureInfo.InvariantCulture, out int port)
                || port is < 1 or > 65535)
            && requiresPort)
        {
            Set(() => _message = "포트는 1부터 65535 사이의 숫자여야 합니다. OBS 기본값은 4455입니다.");
            return;
        }

        Set(() =>
        {
            _isBusy = true;
            _message = progress;
        });
        string message = "";
        try
        {
            message = await action(port);
        }
        catch (ObsSetupException ex)
        {
            message = (describeFailure ?? DescribeFailure)(ex.Detail);
        }
        finally
        {
            Set(() =>
            {
                _isBusy = false;
                _message = message;
            });
        }
    }

    private void ReadStoredPasswordState()
    {
        try
        {
            _hasStoredPassword = _setup.HasStoredPassword();
        }
        catch (ObsSetupException ex)
        {
            _hasStoredPassword = false;
            _message = ProtectionStatusPresenter.DescribeObsDetail(ex.Detail) ?? "";
        }
    }

    private void Set(Action change)
    {
        change();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}
