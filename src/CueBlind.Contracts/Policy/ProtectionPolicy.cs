using CueBlind.Contracts.Protection;

namespace CueBlind.Contracts.Policy;

public enum ProtectionSetSource
{
    UserAction,
    AutomaticMode,
}

public sealed record ProtectionPolicy
{
    public ProtectionMode Mode { get; }

    public bool CameraProtectionEnabled { get; }

    public bool ScreenProtectionEnabled { get; }

    public bool AudioProtectionEnabled { get; }

    public ProtectionAllowlist Allowlist { get; }

    public bool IsAnyEnabled => CameraProtectionEnabled || ScreenProtectionEnabled || AudioProtectionEnabled;

    private ProtectionPolicy(
        ProtectionMode mode,
        bool cameraProtectionEnabled,
        bool screenProtectionEnabled,
        bool audioProtectionEnabled,
        ProtectionAllowlist allowlist)
    {
        Mode = mode;
        CameraProtectionEnabled = cameraProtectionEnabled;
        ScreenProtectionEnabled = screenProtectionEnabled;
        AudioProtectionEnabled = audioProtectionEnabled;
        Allowlist = allowlist;
    }

    public static ProtectionPolicy Create(
        ProtectionMode mode,
        bool cameraProtectionEnabled,
        bool screenProtectionEnabled,
        bool audioProtectionEnabled,
        ProtectionAllowlist allowlist)
    {
        ContractGuard.ValidateDefinedEnum(mode, nameof(mode));
        ArgumentNullException.ThrowIfNull(allowlist);

        return new ProtectionPolicy(
            mode, cameraProtectionEnabled, screenProtectionEnabled, audioProtectionEnabled, allowlist);
    }

    public bool IsEnabled(MediaChannel channel) => channel switch
    {
        MediaChannel.Camera => CameraProtectionEnabled,
        MediaChannel.Screen => ScreenProtectionEnabled,
        MediaChannel.Audio => AudioProtectionEnabled,
        _ => throw new ArgumentOutOfRangeException(nameof(channel)),
    };

    /// <summary>Changes one channel and keeps the others.</summary>
    public ProtectionPolicy WithChannel(MediaChannel channel, bool enabled)
    {
        ContractGuard.ValidateDefinedEnum(channel, nameof(channel));
        return Create(
            Mode,
            channel == MediaChannel.Camera ? enabled : CameraProtectionEnabled,
            channel == MediaChannel.Screen ? enabled : ScreenProtectionEnabled,
            channel == MediaChannel.Audio ? enabled : AudioProtectionEnabled,
            Allowlist);
    }

    public ProtectionPolicy WithMode(ProtectionMode mode) => Create(
        mode, CameraProtectionEnabled, ScreenProtectionEnabled, AudioProtectionEnabled, Allowlist);

    public ProtectionPolicy WithAllowlist(ProtectionAllowlist allowlist) => Create(
        Mode, CameraProtectionEnabled, ScreenProtectionEnabled, AudioProtectionEnabled, allowlist);

    public PolicyDecision EvaluateSensitiveContext(SensitiveContextDetection detection, string targetId)
    {
        ArgumentNullException.ThrowIfNull(detection);

        bool allowed = Allowlist.Contains(targetId);
        bool detected = detection.Confidence != DetectionConfidence.None;
        bool requested = allowed && detected && Mode == ProtectionMode.Automatic;
        return new PolicyDecision(
            Mode,
            TargetAllowed: allowed,
            CameraProtectionRequested: requested && CameraProtectionEnabled,
            ScreenProtectionRequested: requested && ScreenProtectionEnabled,
            AudioProtectionRequested: requested && AudioProtectionEnabled,
            RequiresUserAttention: !allowed || (detected && !(requested && IsAnyEnabled)));
    }
}

public sealed record PolicyDecision(
    ProtectionMode Mode,
    bool TargetAllowed,
    bool CameraProtectionRequested,
    bool ScreenProtectionRequested,
    bool AudioProtectionRequested,
    bool RequiresUserAttention)
{
    public bool AnyProtectionRequested =>
        CameraProtectionRequested || ScreenProtectionRequested || AudioProtectionRequested;
}
