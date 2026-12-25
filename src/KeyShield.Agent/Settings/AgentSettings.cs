using KeyShield.Contracts;
using KeyShield.Contracts.Policy;
using KeyShield.Contracts.Protection;

namespace KeyShield.Agent.Settings;

public sealed record AgentSettings
{
    public const int CurrentVersion = 1;

    public int Version { get; }

    public ProtectionMode Mode { get; }

    public bool AudioProtectionEnabled { get; }

    public bool VideoProtectionEnabled { get; }

    public ProtectionAllowlist Allowlist { get; }

    public static AgentSettings Default { get; } = Create(
        ProtectionMode.Manual,
        audioProtectionEnabled: false,
        videoProtectionEnabled: false,
        ProtectionAllowlist.Create(Array.Empty<ProtectionTarget>()));

    private AgentSettings(
        int version,
        ProtectionMode mode,
        bool audioProtectionEnabled,
        bool videoProtectionEnabled,
        ProtectionAllowlist allowlist)
    {
        Version = version;
        Mode = mode;
        AudioProtectionEnabled = audioProtectionEnabled;
        VideoProtectionEnabled = videoProtectionEnabled;
        Allowlist = allowlist;
    }

    public static AgentSettings Create(
        ProtectionMode mode,
        bool audioProtectionEnabled,
        bool videoProtectionEnabled,
        ProtectionAllowlist allowlist)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ContractValidationException("Undefined protection mode.");
        }

        ArgumentNullException.ThrowIfNull(allowlist);

        return new AgentSettings(
            CurrentVersion,
            mode,
            audioProtectionEnabled,
            videoProtectionEnabled,
            allowlist);
    }

    public static AgentSettings FromPolicy(ProtectionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return Create(
            policy.Mode,
            policy.AudioProtectionEnabled,
            policy.VideoProtectionEnabled,
            policy.Allowlist);
    }

    public ProtectionPolicy ToPolicy()
    {
        return ProtectionPolicy.Create(
            Mode,
            AudioProtectionEnabled,
            VideoProtectionEnabled,
            Allowlist);
    }
}
