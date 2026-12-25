using CueBlind.Agent.Providers;
using CueBlind.Contracts.Protection;

namespace CueBlind.Agent.Modules.Obs;

/// <summary>
/// Fixed status details. They never contain scene or input names, passwords or text from OBS. What only concerns the
/// camera or only the screen ends with the channel, for example "obs_sources_hidden:camera".
/// </summary>
public static class ObsDetailCodes
{
    public const string ProgramSceneVerified = "obs_program_scene_verified";
    public const string PrivacySceneInactive = "obs_privacy_scene_inactive";
    public const string PrivacySceneHasSource = "obs_privacy_scene_has_source";
    public const string PrivacySceneUnverified = "obs_privacy_scene_unverified_source";
    public const string TransitionInProgress = "obs_transition_in_progress";
    public const string TransitionOverrideUnsupported = "obs_transition_override_unsupported";
    public const string StudioModeUnsupported = "obs_studio_mode_unsupported";
    public const string SettingsInvalid = "obs_settings_invalid";
    public const string SettingsSaveFailed = "obs_settings_save_failed";
    public const string PasswordMissing = "obs_password_missing";
    public const string CredentialStoreFailed = "obs_credential_store_failed";
    public const string NotReachable = "obs_not_reachable";
    public const string AuthenticationDisabled = "obs_authentication_disabled";
    public const string AuthenticationFailed = "obs_authentication_failed";
    public const string UnsupportedVersion = "obs_version_unsupported";
    public const string SceneNotFound = "obs_scene_not_found";
    public const string TimedOut = "obs_timed_out";
    public const string NotReady = "obs_not_ready";
    public const string Disconnected = "obs_disconnected";
    public const string RequestFailed = "obs_request_failed";
    public const string TargetUnsupported = "obs_target_unsupported";
    public const string PreviousSceneUnknown = "obs_previous_scene_unknown";
    public const string SourcesHidden = "obs_sources_hidden";
    public const string SourceVisible = "obs_source_visible";
    public const string SourcesLeftHidden = "obs_sources_left_hidden";

    /// <summary>Protected, but a source that the user excluded can still be seen.</summary>
    public const string SourcesExcluded = "obs_sources_excluded";

    /// <summary>The scene shows nothing of this channel but what the user excluded, so nothing is kept back.</summary>
    public const string SourcesNotBlocked = "obs_sources_not_blocked";

    /// <summary>Protection is off, but the scene shows nothing of this channel anyway.</summary>
    public const string NothingVisible = "obs_nothing_visible";

    /// <summary>The other one of camera and screen keeps the privacy scene on the air.</summary>
    public const string PrivacySceneShared = "obs_privacy_scene_shared";
    public const string NoSourceSelected = "obs_no_source_selected";
    public const string NothingSelected = "obs_nothing_selected";
    public const string MicrophonesMuted = "obs_microphones_muted";
    public const string MicrophoneLive = "obs_microphone_live";
    public const string MicrophoneNotFound = "obs_microphone_not_found";
    public const string MicrophonesLeftMuted = "obs_microphones_left_muted";

    /// <summary>Protected, but an input that the user excluded can still be heard.</summary>
    public const string MicrophonesExcluded = "obs_microphones_excluded";
    public const string NoMicrophoneSelected = "obs_no_microphone_selected";

    /// <summary>A changed setting would make it impossible to undo what is hidden or muted now.</summary>
    public const string ProtectionActive = "obs_protection_active";

    public static string For(MediaChannel channel, string code) =>
        $"{code}:{ProtectionProviderDetailCodes.GetName(channel)}";

    /// <summary>The code, and the channel it is about, or null when it can be about every channel.</summary>
    public static (string Code, MediaChannel? Channel) Split(string detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        foreach (MediaChannel channel in Enum.GetValues<MediaChannel>())
        {
            string suffix = ":" + ProtectionProviderDetailCodes.GetName(channel);
            if (detail.EndsWith(suffix, StringComparison.Ordinal))
            {
                return (detail[..^suffix.Length], channel);
            }
        }

        return (detail, detail is MicrophonesMuted or MicrophoneLive or MicrophoneNotFound or MicrophonesExcluded
            or MicrophonesLeftMuted ? MediaChannel.Audio : null);
    }

    /// <summary>Only says that OBS sends the camera, screen or microphone, which is normal while protection is off.</summary>
    public static bool IsNormalWhileOff(string detail) => Split(detail).Code
        is MicrophoneLive or SourceVisible or SourcesNotBlocked or NothingVisible or PrivacySceneInactive or PrivacySceneShared;

    /// <summary>Protection is on, but the user excluded everything that it could keep back here.</summary>
    public static bool IsLeftOut(ProtectionStatus status, MediaChannel channel)
    {
        ArgumentNullException.ThrowIfNull(status);
        return status[channel].State == ProtectionState.AttentionRequired
            && status.Details.Contains(For(channel, SourcesNotBlocked), StringComparer.Ordinal);
    }

    public static string FromFailure(ObsFailure failure)
    {
        return failure switch
        {
            ObsFailure.ConnectFailed => NotReachable,
            ObsFailure.AuthenticationNotEnabled => AuthenticationDisabled,
            ObsFailure.AuthenticationFailed => AuthenticationFailed,
            ObsFailure.UnsupportedVersion => UnsupportedVersion,
            ObsFailure.ResourceNotFound => SceneNotFound,
            ObsFailure.TimedOut => TimedOut,
            ObsFailure.NotReady => NotReady,
            ObsFailure.Disconnected => Disconnected,
            _ => RequestFailed,
        };
    }
}
