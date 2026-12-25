using System.ComponentModel;
using KeyShield.Agent.Services;

namespace KeyShield.Agent.UI;

/// <summary>What the main window and the icon next to the clock say about updates.</summary>
public sealed class UpdateViewModel : INotifyPropertyChanged
{
    private readonly UpdateService _updates;

    public UpdateViewModel(UpdateService updates)
    {
        ArgumentNullException.ThrowIfNull(updates);
        _updates = updates;
        // Bindings accept the change of a single value from any thread.
        updates.Changed += () => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool HasUpdate => _updates.Status.Update is not null;

    public string Title => $"새 버전 {_updates.Status.Update?.Version}";

    public string Note => _updates.Status.Stage switch
    {
        UpdateStage.Blocked => "보호를 끄고 로그인·결제 페이지를 닫은 뒤 다시 눌러 주세요.",
        UpdateStage.Downloading => $"내려받는 중입니다. {_updates.Status.Percent}%",
        UpdateStage.Installing => "설치하는 중입니다. KeyShield가 곧 다시 열립니다.",
        UpdateStage.Failed => "업데이트하지 못했습니다. 인터넷 연결을 확인하고 다시 눌러 주세요.",
        _ => "누르면 내려받아 설치하고 KeyShield를 다시 엽니다. 설정은 그대로입니다.",
    };

    public bool CanInstall => _updates.Status.Stage
        is UpdateStage.Available or UpdateStage.Blocked or UpdateStage.Failed;

    public string VersionText => $"버전 {_updates.Current}" + _updates.Status.Stage switch
    {
        UpdateStage.Checking => " · 새 버전을 확인하는 중",
        UpdateStage.CheckFailed => " · 새 버전을 확인하지 못했습니다",
        UpdateStage.UpToDate => " · 최신 버전입니다",
        _ => "",
    };

    public bool CanCheck => _updates.Status.Stage
        is not (UpdateStage.Checking or UpdateStage.Downloading or UpdateStage.Installing);

    public Task CheckAsync() => _updates.CheckAsync();

    public Task InstallAsync() => _updates.InstallAsync();
}
