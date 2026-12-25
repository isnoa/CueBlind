using KeyShield.Agent.Services;
using KeyShield.Contracts.Protection;

namespace KeyShield.Agent.Providers;

/// <summary>
/// Read-only, thread-safe status facade for existing IProtectionStatusProvider consumers.
/// GetStatus performs no I/O and only merges the latest channel snapshots owned by the coordinator.
/// </summary>
public sealed class CompositeProtectionStatusProvider : IProtectionStatusProvider
{
    private readonly object _sync = new();
    private ProtectionChannelObservation _audio;
    private ProtectionChannelObservation _video;

    public CompositeProtectionStatusProvider()
    {
        _audio = ProtectionChannelObservation.Unavailable(
            UnavailableProtectionStatusProvider.AudioNotConfiguredDetail);
        _video = ProtectionChannelObservation.Unavailable(
            UnavailableProtectionStatusProvider.VideoNotConfiguredDetail);
    }

    public ProtectionStatus GetStatus()
    {
        lock (_sync)
        {
            return CreateStatusLocked();
        }
    }

    internal void UpdateChannel(MediaChannel channel, ProtectionChannelObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ProtectionProviderIdentifiers.ValidateChannel(channel, nameof(channel));

        lock (_sync)
        {
            switch (channel)
            {
                case MediaChannel.Audio:
                    _audio = observation;
                    break;
                case MediaChannel.Video:
                    _video = observation;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(channel));
            }
        }
    }

    private ProtectionStatus CreateStatusLocked()
    {
        ProtectionObservation audio = ToContractObservation(_audio);
        ProtectionObservation video = ToContractObservation(_video);

        string[] details = _audio.Details
            .Concat(_video.Details)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return ProtectionStatus.Create(audio, video, details);
    }

    private static ProtectionObservation ToContractObservation(ProtectionChannelObservation observation)
    {
        return observation.State is ProtectionState.Protected or ProtectionState.PartiallyProtected
            ? ProtectionObservation.Confirmed(observation.State)
            : ProtectionObservation.Unconfirmed(observation.State);
    }
}
