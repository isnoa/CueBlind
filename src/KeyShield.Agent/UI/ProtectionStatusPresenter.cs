using KeyShield.Agent.Modules.Obs;
using KeyShield.Agent.Providers;
using KeyShield.Agent.Services;
using KeyShield.Agent.Settings;
using KeyShield.Contracts.Policy;
using KeyShield.Contracts.Protection;

namespace KeyShield.Agent.UI;

/// <summary>A state with the reason or what to do, or null when there is nothing to add.</summary>
public sealed record ChannelStatus(string Name, string State, string? Note, OverlayTone Tone);

public static class ProtectionStatusPresenter
{
    public static string DescribeState(ProtectionState state)
    {
        return state switch
        {
            ProtectionState.Protected => "보호 중 (확인됨)",
            ProtectionState.PartiallyProtected => "부분 보호",
            ProtectionState.AttentionRequired => "사용자 확인 필요",
            ProtectionState.Unavailable => "사용 불가",
            ProtectionState.Unknown => "상태 확인 불가",
            _ => "상태 확인 불가",
        };
    }

    /// <summary>One channel in the window. What was never turned on is off, not a problem.</summary>
    public static ChannelStatus DescribeChannel(ProtectionPolicy policy, ProtectionStatus status, MediaChannel channel)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(status);
        ProtectionState state = GetState(status, channel);
        bool enabled = channel == MediaChannel.Audio ? policy.AudioProtectionEnabled : policy.VideoProtectionEnabled;
        if (state != ProtectionState.AttentionRequired || (enabled && !IsTurnedOff(status, channel)))
        {
            return DescribeChannel(state, status.Details, channel);
        }

        // Only what the user has to do; that cameras and microphones are live is what "off" means.
        string? note = status.Details
            .Where(detail => GetObsDetailChannel(detail) == channel
                && detail is not (ObsDetailCodes.MicrophoneLive
                    or ObsDetailCodes.SourceVisible
                    or ObsDetailCodes.PrivacySceneInactive))
            .Select(DescribeObsDetail)
            .FirstOrDefault(text => text is not null);
        return new ChannelStatus(GetName(channel), "꺼짐", note, OverlayTone.Neutral);
    }

    public static ChannelStatus DescribeChannel(
        ProtectionState state,
        IReadOnlyList<string> details,
        MediaChannel channel)
    {
        ArgumentNullException.ThrowIfNull(details);

        string expectedDetail = channel == MediaChannel.Audio
            ? UnavailableProtectionStatusProvider.AudioNotConfiguredDetail
            : UnavailableProtectionStatusProvider.VideoNotConfiguredDetail;

        if (state == ProtectionState.Unavailable
            && details.Contains(expectedDetail, StringComparer.Ordinal))
        {
            return new ChannelStatus(
                GetName(channel),
                "비활성",
                channel == MediaChannel.Audio
                    ? "'OBS 설정'에서 오디오 보호를 켜고 저장하면 쓸 수 있습니다."
                    : "'OBS 설정'에서 보호 방식을 고르고 저장하면 쓸 수 있습니다.",
                OverlayTone.Neutral);
        }

        if (IsTurnedOff(state, details, channel))
        {
            return new ChannelStatus(GetName(channel), "꺼짐", null, OverlayTone.Neutral);
        }

        // Details of both channels arrive in one list. Prefer the one that belongs to this channel; a
        // connection problem names no channel, but can never explain a protected one.
        string? note = details
            .Where(detail => GetObsDetailChannel(detail) == channel)
            .Concat(details.Where(detail =>
                state != ProtectionState.Protected && GetObsDetailChannel(detail) is null))
            .Select(DescribeObsDetail)
            .FirstOrDefault(text => text is not null);
        return new ChannelStatus(GetName(channel), DescribeState(state), note, GetTone(state));
    }

    /// <summary>The first thing the window says about both channels.</summary>
    public static ChannelStatus DescribeOverall(ProtectionPolicy policy, ProtectionStatus status, Hotkey? hotkey)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(status);
        const string Name = "KeyShield";
        MediaChannel[] channels = [.. policy.Allowlist.Targets.Select(target => target.Channel).Distinct()];
        if (channels.Length == 0)
        {
            return new ChannelStatus(Name, "설정이 필요합니다", "아래 'OBS 설정'을 먼저 저장해 주세요.", OverlayTone.Warning);
        }

        if (channels.All(channel => DescribeChannel(policy, status, channel).State == "꺼짐"))
        {
            return new ChannelStatus(
                Name,
                "보호 꺼짐",
                "지금은 막고 있지 않습니다." + (hotkey is null ? "" : $" {hotkey} 키로 켤 수 있습니다."),
                OverlayTone.Neutral);
        }

        return new ChannelStatus(
            Name, DescribeState(status.Overall), DescribeOverallNotice(status), GetTone(status.Overall));
    }

    public static bool IsTurnedOff(ProtectionStatus status, MediaChannel channel)
    {
        ArgumentNullException.ThrowIfNull(status);
        return IsTurnedOff(GetState(status, channel), status.Details, channel);
    }

    private static bool IsTurnedOff(ProtectionState state, IReadOnlyList<string> details, MediaChannel channel)
    {
        return state == ProtectionState.AttentionRequired
            && details.Contains(
                channel == MediaChannel.Audio
                    ? ProtectionProviderDetailCodes.AudioDisabledByUser
                    : ProtectionProviderDetailCodes.VideoDisabledByUser,
                StringComparer.Ordinal);
    }

    private static string GetName(MediaChannel channel) => channel == MediaChannel.Audio ? "오디오" : "영상";

    private static OverlayTone GetTone(ProtectionState state) =>
        state == ProtectionState.Protected ? OverlayTone.Protected : OverlayTone.Warning;

    private static ProtectionState GetState(ProtectionStatus status, MediaChannel channel)
    {
        return channel == MediaChannel.Audio ? status.Audio.State : status.Video.State;
    }

    /// <summary>The status shown on the screen: one line for each channel that was changed.</summary>
    /// <param name="hotkey">The shortcut that the user can press after a reminder, if there is one.</param>
    public static IReadOnlyList<StatusLine> DescribeNotice(ProtectionNotice notice, Hotkey? hotkey = null)
    {
        ArgumentNullException.ThrowIfNull(notice);
        if (notice.IsReminder)
        {
            return
            [
                new StatusLine(null, "로그인·결제 페이지인데 보호가 꺼져 있습니다.", OverlayTone.Warning),
                new StatusLine(
                    null,
                    hotkey is null
                        ? "입력하기 전에 시계 옆의 KeyShield 아이콘으로 켜세요."
                        : $"입력하기 전에 {hotkey} 키로 켜세요.",
                    OverlayTone.Warning),
            ];
        }

        if (notice.Channels.Count == 0)
        {
            return [new StatusLine(null, "먼저 KeyShield 창의 'OBS 설정'을 저장해 주세요.", OverlayTone.Warning)];
        }

        return [.. notice.Channels.OrderDescending().Select(channel =>
        {
            string name = GetName(channel);
            if (notice.Status is null)
            {
                return new StatusLine(name, "적용 중…", OverlayTone.Neutral);
            }

            if (IsTurnedOff(notice.Status, channel))
            {
                return new StatusLine(name, "꺼짐", OverlayTone.Neutral);
            }

            ProtectionState state = GetState(notice.Status, channel);
            return new StatusLine(
                name,
                DescribeState(state),
                GetTone(state));
        })];
    }

    /// <summary>Short text for the icon next to the clock.</summary>
    public static string DescribeTray(ProtectionPolicy policy, ProtectionStatus status)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(status);
        MediaChannel[] channels = [.. policy.Allowlist.Targets.Select(target => target.Channel).Distinct().OrderDescending()];
        if (channels.Length == 0)
        {
            return "KeyShield: OBS 설정이 필요합니다.";
        }

        return string.Join(Environment.NewLine, channels
            .Select(channel =>
            {
                ProtectionState state = GetState(status, channel);
                bool enabled = channel == MediaChannel.Audio
                    ? policy.AudioProtectionEnabled
                    : policy.VideoProtectionEnabled;
                string name = GetName(channel);
                return $"{name}: {(enabled || state == ProtectionState.Protected ? DescribeState(state) : "꺼짐")}";
            })
            .Prepend("KeyShield"));
    }

    /// <summary>The channel an OBS detail belongs to, or null when it can come from both.</summary>
    private static MediaChannel? GetObsDetailChannel(string detail)
    {
        return detail switch
        {
            ObsDetailCodes.MicrophonesMuted
                or ObsDetailCodes.MicrophoneLive
                or ObsDetailCodes.MicrophoneNotFound
                or ObsDetailCodes.MicrophonesExcluded
                or ObsDetailCodes.MicrophonesLeftMuted => MediaChannel.Audio,
            ObsDetailCodes.ProgramSceneVerified
                or ObsDetailCodes.PrivacySceneInactive
                or ObsDetailCodes.PrivacySceneHasCamera
                or ObsDetailCodes.PrivacySceneUnverified
                or ObsDetailCodes.TransitionInProgress
                or ObsDetailCodes.TransitionOverrideUnsupported
                or ObsDetailCodes.StudioModeUnsupported
                or ObsDetailCodes.PreviousSceneUnknown
                or ObsDetailCodes.SourcesHidden
                or ObsDetailCodes.SourcesExcluded
                or ObsDetailCodes.SourceVisible
                or ObsDetailCodes.SourcesLeftHidden => MediaChannel.Video,
            _ => null,
        };
    }

    public static string? DescribeObsDetail(string detail)
    {
        return detail switch
        {
            ObsDetailCodes.ProgramSceneVerified =>
                "OBS 방송 화면이 보호 장면입니다. 카메라를 직접 쓰는 다른 앱은 보호되지 않습니다.",
            ObsDetailCodes.PrivacySceneInactive => "OBS가 보호 장면이 아닙니다.",
            ObsDetailCodes.PrivacySceneHasCamera =>
                "보호 장면에 카메라가 있습니다. OBS에서 카메라를 빼거나 숨겨 주세요.",
            ObsDetailCodes.PrivacySceneUnverified =>
                "보호 장면에 카메라가 비칠 수 있는 소스가 있어 확인할 수 없습니다. 이미지·텍스트·색상 소스만 사용해 주세요.",
            ObsDetailCodes.TransitionInProgress =>
                "장면 전환이 끝나기를 기다리고 있습니다. 그동안 카메라가 방송에 보일 수 있습니다. 끝나면 다시 확인합니다.",
            ObsDetailCodes.TransitionOverrideUnsupported =>
                "OBS 장면의 전환 재정의를 '없음'으로 바꿔야 확인할 수 있습니다.",
            ObsDetailCodes.StudioModeUnsupported => "OBS 스튜디오 모드를 꺼야 확인할 수 있습니다.",
            ObsDetailCodes.SettingsInvalid => "OBS 설정 파일이 올바르지 않습니다.",
            ObsDetailCodes.SettingsSaveFailed => "OBS 설정을 저장하거나 지우지 못했습니다.",
            ObsDetailCodes.PasswordMissing => "OBS WebSocket 비밀번호가 없습니다. OBS 설정에서 입력해 주세요.",
            ObsDetailCodes.CredentialStoreFailed => "Windows 자격 증명 관리자를 사용할 수 없습니다.",
            ObsDetailCodes.NotReachable => "OBS가 실행 중인지, WebSocket 서버가 켜져 있는지 확인해 주세요.",
            ObsDetailCodes.AuthenticationDisabled => "OBS WebSocket 인증을 켜야 합니다.",
            ObsDetailCodes.AuthenticationFailed => "OBS WebSocket 비밀번호가 맞지 않습니다.",
            ObsDetailCodes.UnsupportedVersion => "지원하지 않는 OBS WebSocket 버전입니다.",
            ObsDetailCodes.SceneNotFound => "OBS에서 필요한 장면이나 소스를 찾을 수 없습니다.",
            ObsDetailCodes.TimedOut => "OBS가 제때 응답하지 않았습니다.",
            ObsDetailCodes.NotReady => "OBS가 아직 준비되지 않았습니다.",
            ObsDetailCodes.Disconnected => "OBS 연결이 끊어졌습니다.",
            ObsDetailCodes.RequestFailed => "OBS가 요청을 처리하지 못했습니다.",
            ObsDetailCodes.TargetUnsupported => "이 보호 대상은 OBS 보호를 지원하지 않습니다.",
            ObsDetailCodes.PreviousSceneUnknown =>
                "돌아갈 장면을 알 수 없습니다. OBS에서 직접 장면을 바꿔 주세요.",
            ObsDetailCodes.SourcesHidden =>
                "지금 장면의 카메라와 화면 캡처를 숨겼습니다. 카메라를 직접 쓰는 다른 앱은 보호되지 않습니다.",
            ObsDetailCodes.SourcesExcluded =>
                "막을 소스는 방송에 나오지 않습니다. 'OBS 설정'에서 체크를 뺀 소스는 계속 보입니다.",
            ObsDetailCodes.NoSourceSelected => "막을 캠이나 화면을 하나 이상 체크해 주세요.",
            ObsDetailCodes.SourceVisible => "지금 OBS 장면에 카메라나 화면이 나올 수 있는 소스가 보입니다.",
            ObsDetailCodes.SourcesLeftHidden =>
                "KeyShield가 숨긴 기록이 없어 소스를 그대로 두었습니다. OBS 소스 목록에서 직접 표시해 주세요.",
            ObsDetailCodes.MicrophonesMuted =>
                "OBS 마이크가 모두 음소거되어 말소리도 나가지 않습니다. 마이크를 직접 쓰는 다른 앱은 보호되지 않습니다.",
            ObsDetailCodes.MicrophonesExcluded =>
                "막을 소리는 모두 음소거했습니다. 'OBS 설정'에서 체크를 뺀 소리는 계속 나갑니다.",
            ObsDetailCodes.NoMicrophoneSelected =>
                "막을 소리를 하나 이상 체크해 주세요. 소리를 막지 않으려면 '오디오 보호 사용'을 꺼 주세요.",
            ObsDetailCodes.ProtectionActive =>
                "보호가 켜져 있어 저장하지 않았습니다. 지금 바꾸면 OBS를 원래대로 되돌릴 수 없으니, 보호를 끈 뒤 다시 저장해 주세요.",
            ObsDetailCodes.MicrophoneLive => "OBS에 음소거되지 않은 마이크가 있습니다.",
            ObsDetailCodes.MicrophoneNotFound => "OBS에 음소거할 마이크가 없습니다.",
            ObsDetailCodes.MicrophonesLeftMuted =>
                "KeyShield가 음소거한 기록이 없어 마이크를 그대로 두었습니다. OBS에서 직접 음소거를 풀어 주세요.",
            _ => null,
        };
    }

    public static string DescribeAutomatic(AgentPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return (preferences.AutoProtectVideo, preferences.AutoProtectAudio) switch
        {
            (true, true) => "영상·오디오",
            (true, false) => "영상만",
            (false, true) => "오디오만",
            _ => "꺼짐",
        };
    }

    public static string DescribeOverallNotice(ProtectionStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return status.Overall switch
        {
            ProtectionState.Protected => "OBS에 적용된 것을 확인했습니다.",
            ProtectionState.PartiallyProtected => "일부만 보호 중입니다. 아래에서 확인해 주세요.",
            ProtectionState.AttentionRequired => "보호되지 않고 있습니다. 아래에서 확인해 주세요.",
            ProtectionState.Unavailable => "지금은 보호할 수 없습니다. 아래에서 확인해 주세요.",
            ProtectionState.Unknown => "실제 보호 상태를 확인할 수 없습니다.",
            _ => "실제 보호 상태를 확인할 수 없습니다.",
        };
    }
}
