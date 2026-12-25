namespace KeyShield.Contracts.Policy;

public enum ProtectionSetSource
{
    UserAction,
    AutomaticMode,
}

public sealed record ProtectionPolicy
{
    public ProtectionMode Mode { get; }

    public bool AudioProtectionEnabled { get; }

    public bool VideoProtectionEnabled { get; }

    public ProtectionAllowlist Allowlist { get; }

    private ProtectionPolicy(
        ProtectionMode mode,
        bool audioProtectionEnabled,
        bool videoProtectionEnabled,
        ProtectionAllowlist allowlist)
    {
        Mode = mode;
        AudioProtectionEnabled = audioProtectionEnabled;
        VideoProtectionEnabled = videoProtectionEnabled;
        Allowlist = allowlist;
    }

    public static ProtectionPolicy Create(
        ProtectionMode mode,
        bool audioProtectionEnabled,
        bool videoProtectionEnabled,
        ProtectionAllowlist allowlist)
    {
        ContractGuard.ValidateDefinedEnum(mode, nameof(mode));
        ArgumentNullException.ThrowIfNull(allowlist);

        return new ProtectionPolicy(mode, audioProtectionEnabled, videoProtectionEnabled, allowlist);
    }

    public ProtectionPolicy WithUserSelection(bool audioProtectionEnabled, bool videoProtectionEnabled)
    {
        return Create(Mode, audioProtectionEnabled, videoProtectionEnabled, Allowlist);
    }

    public PolicyDecision EvaluateSensitiveContext(SensitiveContextDetection detection, string targetId)
    {
        ArgumentNullException.ThrowIfNull(detection);

        if (!Allowlist.Contains(targetId))
        {
            return new PolicyDecision(
                Mode,
                TargetAllowed: false,
                AudioProtectionRequested: false,
                VideoProtectionRequested: false,
                RequiresUserAttention: true);
        }

        if (detection.Confidence == DetectionConfidence.None)
        {
            return new PolicyDecision(
                Mode,
                TargetAllowed: true,
                AudioProtectionRequested: false,
                VideoProtectionRequested: false,
                RequiresUserAttention: false);
        }

        if (Mode == ProtectionMode.Manual)
        {
            return new PolicyDecision(
                Mode,
                TargetAllowed: true,
                AudioProtectionRequested: false,
                VideoProtectionRequested: false,
                RequiresUserAttention: true);
        }

        bool anyEnabled = AudioProtectionEnabled || VideoProtectionEnabled;
        return new PolicyDecision(
            Mode,
            TargetAllowed: true,
            AudioProtectionRequested: AudioProtectionEnabled,
            VideoProtectionRequested: VideoProtectionEnabled,
            RequiresUserAttention: !anyEnabled);
    }
}

public sealed record PolicyDecision(
    ProtectionMode Mode,
    bool TargetAllowed,
    bool AudioProtectionRequested,
    bool VideoProtectionRequested,
    bool RequiresUserAttention)
{
    public bool AnyProtectionRequested => AudioProtectionRequested || VideoProtectionRequested;
}
