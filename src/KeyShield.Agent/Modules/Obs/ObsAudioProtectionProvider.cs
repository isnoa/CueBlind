using KeyShield.Agent.Providers;
using KeyShield.Agent.Services;
using KeyShield.Contracts.Policy;
using KeyShield.Contracts.Protection;

namespace KeyShield.Agent.Modules.Obs;

/// <summary>
/// Protects the OBS audio output by muting every input that can pick up the room, except those the user
/// excluded, so neither typing nor speech leaves OBS. Protected is reported only while OBS confirms that all of them are muted.
/// Other routes, such as an app that opens the microphone directly, are not covered.
/// </summary>
public sealed class ObsAudioProtectionProvider : ObsProtectionProvider
{
    public const string TargetMediaPath = "obs.microphone_inputs";

    private readonly ObsRestoreStore _restore;
    private IReadOnlyList<string> _keepAudible = [];

    public ObsAudioProtectionProvider(
        ObsSettingsStore settings,
        IObsCredentialStore credentials,
        ObsRestoreStore restore)
        : base(
            settings,
            credentials,
            TargetMediaPath,
            UnavailableProtectionStatusProvider.AudioNotConfiguredDetail,
            ObsChanges.Inputs)
    {
        ArgumentNullException.ThrowIfNull(restore);
        _restore = restore;
    }

    public override MediaChannel Channel => MediaChannel.Audio;

    public override string ProviderId => "obs_microphone_mute";

    protected override bool TryUseSettings(ObsSettings settings)
    {
        _restore.UsePort(settings.Port);
        _keepAudible = settings.KeepAudible;
        return settings.MuteMicrophones;
    }

    protected override async Task<ProtectionChannelObservation> QueryAsync(
        ObsWebSocketClient client,
        Budget budget,
        CancellationToken token)
    {
        IReadOnlyList<ObsMicrophone> microphones = await ObsMicrophones.FindAsync(client, token).ConfigureAwait(false);
        if (!microphones.Any(IsProtected))
        {
            return ProtectionChannelObservation.Unavailable(ObsDetailCodes.MicrophoneNotFound);
        }

        // The user turned these on again. If they are muted later, that is the user's choice.
        string[] live = [.. microphones.Where(microphone => !microphone.IsMuted).Select(microphone => microphone.Name)];
        _restore.Update(record => record.MutedInputs.Any(live.Contains)
            ? record with { MutedInputs = [.. record.MutedInputs.Except(live)] }
            : record);
        if (microphones.Any(microphone => !microphone.IsMuted && IsProtected(microphone)))
        {
            return Inactive(ObsDetailCodes.MicrophoneLive);
        }

        string detail = live.Length == 0 ? ObsDetailCodes.MicrophonesMuted : ObsDetailCodes.MicrophonesExcluded;
        return ProtectionChannelObservation.VerifiedProtected(
            ProtectionVerificationEvidence.Complete(detail),
            [detail]);
    }

    protected override async Task<ProtectionApplyResult> EnableAsync(
        ObsWebSocketClient client,
        Budget budget,
        CancellationToken token)
    {
        string[] live =
        [
            .. (await ObsMicrophones.FindAsync(client, token).ConfigureAwait(false))
                .Where(microphone => !microphone.IsMuted && IsProtected(microphone))
                .Select(microphone => microphone.Name),
        ];
        if (live.Length > 0)
        {
            // Remember them first: OBS may mute them even when its answer never arrives.
            _restore.Update(record => record with { MutedInputs = [.. record.MutedInputs.Union(live)] });
        }

        foreach (string name in live)
        {
            await client.SetInputMuteAsync(name, muted: true, token).ConfigureAwait(false);
        }

        return ProtectionApplyResult.Applied;
    }

    protected override async Task<ProtectionApplyResult> DisableAsync(
        ObsWebSocketClient client,
        CancellationToken token)
    {
        IReadOnlyList<ObsMicrophone> microphones = await ObsMicrophones.FindAsync(client, token).ConfigureAwait(false);
        IReadOnlyList<string> mutedByKeyShield = _restore.Current.MutedInputs;
        // Also those that the user excluded while they were muted.
        foreach (ObsMicrophone microphone in microphones)
        {
            if (microphone.IsMuted && mutedByKeyShield.Contains(microphone.Name))
            {
                await client.SetInputMuteAsync(microphone.Name, muted: false, token).ConfigureAwait(false);
            }
        }

        // Never unmute what the user muted, or what KeyShield has no record of.
        ObsMicrophone[] selected = [.. microphones.Where(IsProtected)];
        bool allLeftMuted = selected.Length > 0
            && selected.All(microphone => microphone.IsMuted && !mutedByKeyShield.Contains(microphone.Name));
        _restore.Update(record => record.MutedInputs.Count == 0 ? record : record with { MutedInputs = [] });
        return allLeftMuted
            ? ProtectionApplyResult.Rejected(ObsDetailCodes.MicrophonesLeftMuted)
            : ProtectionApplyResult.Applied;
    }

    private bool IsProtected(ObsMicrophone microphone) => !_keepAudible.Contains(microphone.Name);
}
