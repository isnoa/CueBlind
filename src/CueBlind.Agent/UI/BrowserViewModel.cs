using System.Collections.ObjectModel;
using System.Globalization;
using CueBlind.Agent.Services;
using CueBlind.Contracts.Ipc;

namespace CueBlind.Agent.UI;

public enum BrowserAction
{
    None,
    Connect,
    ShowExtensionUpdate,
    InstallProgramUpdate,
    CheckForProgramUpdate,
}

/// <param name="ButtonText">What is left to do, or null. "Connect again / other ways" is always there.</param>
public sealed record BrowserRow(
    string Id,
    string Name,
    string State,
    string? Note,
    OverlayTone Tone,
    BrowserAction Action = BrowserAction.None,
    string? ButtonText = null,
    bool CanAct = true)
{
    public string MoreName => $"{Name} 다시 연결하거나 다른 방법 보기";

    public string ButtonName => $"{Name} {ButtonText}";
}

/// <summary>Tells for each browser whether it is connected, and the one thing that is left to do.</summary>
public sealed class BrowserViewModel
{
    private readonly BrowserConnections _connections;
    private readonly UpdateService _updates;
    private readonly Func<IEnumerable<SupportedBrowser>> _getInstalled;

    public BrowserViewModel(
        BrowserConnections connections,
        UpdateService updates,
        Func<IEnumerable<SupportedBrowser>>? getInstalled = null)
    {
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(updates);
        _connections = connections;
        _updates = updates;
        _getInstalled = getInstalled ?? (() => InstalledBrowsers.Find().Select(found => found.Browser));
        Refresh();
    }

    public ObservableCollection<BrowserRow> Rows { get; } = [];

    /// <summary>Replaces only what changed, so that the keyboard focus and screen readers stay where they are.</summary>
    public void Refresh()
    {
        BrowserRow[] rows =
        [
            .. _connections.GetLinks(_getInstalled()).Select(link => Describe(link, _updates.Status, DateTime.Now)),
        ];
        for (int index = 0; index < rows.Length; index++)
        {
            if (index >= Rows.Count)
            {
                Rows.Add(rows[index]);
            }
            else if (Rows[index] != rows[index])
            {
                Rows[index] = rows[index];
            }
        }

        while (Rows.Count > rows.Length)
        {
            Rows.RemoveAt(Rows.Count - 1);
        }
    }

    public static BrowserRow Describe(BrowserLink link, UpdateStatus update, DateTime now)
    {
        BrowserRow Row(string state, string? note, OverlayTone tone, BrowserAction action = BrowserAction.None, string? button = null, bool canAct = true) =>
            new(link.Browser.Id, link.Browser.Name, state, note, tone, action, button, canAct);
        // Extensions up to this one do not tell their version.
        string version = link.Version ?? $"{ProtocolConstants.LastSilentExtensionVersion} 이하";
        string? accessNote = link.PageAccess == false
            ? "자동 보호가 꺼져 있습니다. 브라우저의 CueBlind 팝업에서 켜 주세요."
            : null;
        switch (link.State)
        {
            case BrowserLinkState.Connected:
                return Row(
                    "연결됨",
                    link.LastSeen is null ? accessNote : Join($"확장 {version}", accessNote),
                    accessNote is null ? OverlayTone.Protected : OverlayTone.Warning);

            case BrowserLinkState.NotNow:
                return Row(
                    "지금은 연결 안 됨",
                    Join($"마지막 확인: {DescribeDay(link.LastSeen!.Value.LocalDateTime, now)} {version}", accessNote),
                    OverlayTone.Neutral);

            case BrowserLinkState.ExtensionOutdated:
                return Row(
                    "확장 업데이트 대기 중",
                    $"지금 확장: {version} ({ProtocolConstants.MinExtensionVersion} 이상 필요). 바뀔 때까지는 입력하기 전에 보호가 켜졌는지 확인해 주세요.",
                    OverlayTone.Warning,
                    BrowserAction.ShowExtensionUpdate,
                    "업데이트 방법 보기");

            case BrowserLinkState.ProgramOutdated:
                string needs = $"확장 {version}에는 CueBlind {link.NeededProgram} 이상이 필요합니다.";
                // Never sends the user to an update that is not there.
                if (update.Update is { } available && available.Version >= link.NeededProgram)
                {
                    return Row(
                        "CueBlind 업데이트 필요", $"{needs} 새 버전({available.Version})이 나와 있습니다.", OverlayTone.Warning,
                        BrowserAction.InstallProgramUpdate, "CueBlind 업데이트",
                        update.Stage is UpdateStage.Available or UpdateStage.Blocked or UpdateStage.Failed);
                }

                bool isBusy = update.Stage is UpdateStage.Checking or UpdateStage.Downloading or UpdateStage.Installing;
                return Row(
                    "CueBlind 업데이트 필요",
                    needs + (isBusy ? " 새 버전을 확인하는 중입니다."
                        : update.Stage == UpdateStage.CheckFailed ? " 새 버전을 확인하지 못했습니다."
                        : update.Stage == UpdateStage.NotChecked ? ""
                        : " 아직 그 버전이 나오지 않았습니다. 그때까지는 입력하기 전에 보호가 켜졌는지 확인해 주세요."),
                    OverlayTone.Warning,
                    BrowserAction.CheckForProgramUpdate, "새 버전 확인", !isBusy);

            default:
                return Row(
                    "연결된 적 없음", "확장 프로그램을 추가하면 로그인·결제 페이지를 찾아 자동으로 막습니다.", OverlayTone.Neutral,
                    BrowserAction.Connect, "연결하기");
        }
    }

    /// <summary>
    /// What the main window says about the browsers, starting with a problem. Not whether one is connected now: the
    /// window can stay open for days, and nobody tells it that a browser was closed.
    /// </summary>
    public static string Summarize(IReadOnlyList<BrowserLink> links)
    {
        string Names(params BrowserLinkState[] states) =>
            string.Join('·', links.Where(link => states.Contains(link.State)).Select(link => link.Browser.Name));
        return Names(BrowserLinkState.ProgramOutdated) is { Length: > 0 } program ? $"{program}: CueBlind 업데이트 필요"
            : Names(BrowserLinkState.ExtensionOutdated) is { Length: > 0 } extension ? $"{extension}: 확장 업데이트 대기 중"
            : Names(BrowserLinkState.Connected, BrowserLinkState.NotNow) is { Length: > 0 } known ? $"연결한 브라우저: {known}"
            : "로그인·결제 페이지를 찾을 브라우저를 연결해 주세요";
    }

    private static string Join(string first, string? second) => second is null ? first : $"{first}. {second}";

    private static string DescribeDay(DateTime day, DateTime now) => (now.Date - day.Date).Days switch
    {
        <= 0 => "오늘",
        1 => "어제",
        _ => day.ToString(day.Year == now.Year ? "M월 d일" : "yyyy년 M월 d일", CultureInfo.InvariantCulture),
    };
}
