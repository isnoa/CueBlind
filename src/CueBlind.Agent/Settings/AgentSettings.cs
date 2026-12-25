using CueBlind.Contracts;
using CueBlind.Contracts.Policy;
using CueBlind.Contracts.Protection;

namespace CueBlind.Agent.Settings;

public sealed record AgentSettings
{
    public const int CurrentVersion = 2;

    public int Version { get; }

    public ProtectionMode Mode { get; }

    public bool CameraProtectionEnabled { get; }

    public bool ScreenProtectionEnabled { get; }

    public bool AudioProtectionEnabled { get; }

    public ProtectionAllowlist Allowlist { get; }

    public static AgentSettings Default { get; } = Create(
        ProtectionMode.Manual,
        cameraProtectionEnabled: false,
        screenProtectionEnabled: false,
        audioProtectionEnabled: false,
        ProtectionAllowlist.Create(Array.Empty<ProtectionTarget>()));

    private AgentSettings(
        int version,
        ProtectionMode mode,
        bool cameraProtectionEnabled,
        bool screenProtectionEnabled,
        bool audioProtectionEnabled,
        ProtectionAllowlist allowlist)
    {
        Version = version;
        Mode = mode;
        CameraProtectionEnabled = cameraProtectionEnabled;
        ScreenProtectionEnabled = screenProtectionEnabled;
        AudioProtectionEnabled = audioProtectionEnabled;
        Allowlist = allowlist;
    }

    public static AgentSettings Create(
        ProtectionMode mode,
        bool cameraProtectionEnabled,
        bool screenProtectionEnabled,
        bool audioProtectionEnabled,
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
            cameraProtectionEnabled,
            screenProtectionEnabled,
            audioProtectionEnabled,
            allowlist);
    }

    public static AgentSettings FromPolicy(ProtectionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return Create(
            policy.Mode,
            policy.CameraProtectionEnabled,
            policy.ScreenProtectionEnabled,
            policy.AudioProtectionEnabled,
            policy.Allowlist);
    }

    public ProtectionPolicy ToPolicy()
    {
        return ProtectionPolicy.Create(
            Mode,
            CameraProtectionEnabled,
            ScreenProtectionEnabled,
            AudioProtectionEnabled,
            Allowlist);
    }
}
