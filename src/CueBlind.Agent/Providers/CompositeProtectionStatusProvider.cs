using CueBlind.Agent.Services;
using CueBlind.Contracts.Protection;

namespace CueBlind.Agent.Providers;

/// <summary>
/// Read-only, thread-safe status facade for existing IProtectionStatusProvider consumers.
/// GetStatus performs no I/O and only merges the latest channel snapshots owned by the coordinator.
/// </summary>
public sealed class CompositeProtectionStatusProvider : IProtectionStatusProvider
{
    private readonly object _sync = new();
    private readonly Dictionary<MediaChannel, ProtectionChannelObservation> _channels =
        Enum.GetValues<MediaChannel>().ToDictionary(
            channel => channel,
            channel => ProtectionChannelObservation.Unavailable(ProtectionProviderDetailCodes.NotConfigured(channel)));

    public ProtectionStatus GetStatus()
    {
        lock (_sync)
        {
            return ProtectionStatus.Create(
                ToContractObservation(_channels[MediaChannel.Camera]),
                ToContractObservation(_channels[MediaChannel.Screen]),
                ToContractObservation(_channels[MediaChannel.Audio]),
                Enum.GetValues<MediaChannel>()
                    .SelectMany(channel => _channels[channel].Details)
                    .Distinct(StringComparer.Ordinal));
        }
    }

    internal void UpdateChannel(MediaChannel channel, ProtectionChannelObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ProtectionProviderIdentifiers.ValidateChannel(channel, nameof(channel));

        lock (_sync)
        {
            _channels[channel] = observation;
        }
    }

    private static ProtectionObservation ToContractObservation(ProtectionChannelObservation observation)
    {
        return observation.State is ProtectionState.Protected or ProtectionState.PartiallyProtected
            ? ProtectionObservation.Confirmed(observation.State)
            : ProtectionObservation.Unconfirmed(observation.State);
    }
}
