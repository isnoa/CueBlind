using KeyShield.Contracts.Protection;

namespace KeyShield.Contracts.Policy;

public sealed record ProtectionTarget
{
    public string TargetId { get; }

    public string ApplicationId { get; }

    public string MediaPath { get; }

    public MediaChannel Channel { get; }

    private ProtectionTarget(
        string targetId,
        string applicationId,
        string mediaPath,
        MediaChannel channel)
    {
        TargetId = targetId;
        ApplicationId = applicationId;
        MediaPath = mediaPath;
        Channel = channel;
    }

    public static ProtectionTarget Create(
        string targetId,
        string applicationId,
        string mediaPath,
        MediaChannel channel)
    {
        ContractGuard.ValidateIdentifier(targetId, nameof(targetId));
        ContractGuard.ValidateIdentifier(applicationId, nameof(applicationId));
        ContractGuard.ValidateIdentifier(mediaPath, nameof(mediaPath));
        ContractGuard.ValidateDefinedEnum(channel, nameof(channel));

        return new ProtectionTarget(targetId, applicationId, mediaPath, channel);
    }
}

public sealed class ProtectionAllowlist
{
    public const int MaxTargets = 64;

    private readonly Dictionary<string, ProtectionTarget> _targets;

    public IReadOnlyList<ProtectionTarget> Targets { get; }

    private ProtectionAllowlist(Dictionary<string, ProtectionTarget> targets)
    {
        _targets = targets;
        Targets = Array.AsReadOnly(targets.Values.ToArray());
    }

    public static ProtectionAllowlist Create(IEnumerable<ProtectionTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);

        var entries = new Dictionary<string, ProtectionTarget>(StringComparer.Ordinal);
        foreach (ProtectionTarget target in targets)
        {
            ArgumentNullException.ThrowIfNull(target);

            if (entries.Count >= MaxTargets)
            {
                throw new ContractValidationException(
                    $"Protection allowlist may contain at most {MaxTargets} targets.");
            }

            if (!entries.TryAdd(target.TargetId, target))
            {
                throw new ContractValidationException("Protection allowlist contains a duplicate target ID.");
            }
        }

        return new ProtectionAllowlist(entries);
    }

    public bool Contains(string? targetId)
    {
        return targetId is not null && _targets.ContainsKey(targetId);
    }

    public bool TryGet(string? targetId, out ProtectionTarget? target)
    {
        if (targetId is null)
        {
            target = null;
            return false;
        }

        return _targets.TryGetValue(targetId, out target);
    }

    public bool IsAllowed(ProtectionTarget? target)
    {
        if (target is null || !_targets.TryGetValue(target.TargetId, out ProtectionTarget? registered))
        {
            return false;
        }

        return registered == target;
    }

    public bool IsAllowed(string? applicationId, string? mediaPath, MediaChannel channel)
    {
        foreach (ProtectionTarget target in _targets.Values)
        {
            if (target.Channel == channel
                && string.Equals(target.ApplicationId, applicationId, StringComparison.Ordinal)
                && string.Equals(target.MediaPath, mediaPath, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
