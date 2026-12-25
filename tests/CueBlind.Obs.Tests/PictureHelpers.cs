using CueBlind.Agent.Modules.Obs;
using CueBlind.Agent.Providers;
using CueBlind.Agent.Services;
using CueBlind.Contracts.Policy;
using CueBlind.Contracts.Protection;

namespace CueBlind.Obs.Tests;

/// <summary>Most tests turn camera and screen on together, as the shortcut and the automatic protection do.</summary>
internal static class PictureHelpers
{
    private static readonly MediaChannel[] Pictures = [MediaChannel.Camera, MediaChannel.Screen];

    public static Task<ObsSaveResult> SaveAsync(
        this ObsSetupService setup,
        int port,
        string? password,
        string privacyScene,
        bool muteMicrophones = false,
        ObsVideoMethod videoMethod = ObsVideoMethod.SwitchScene,
        IReadOnlyList<string>? keepVisible = null,
        IReadOnlyList<string>? keepAudible = null,
        bool protectCamera = true,
        bool protectScreen = true) => setup.SaveAsync(
            new ObsSettings
            {
                Port = port,
                PrivacyScene = privacyScene,
                VideoMethod = videoMethod,
                ProtectCamera = protectCamera,
                ProtectScreen = protectScreen,
                MuteMicrophones = muteMicrophones,
                KeepVisible = keepVisible ?? [],
                KeepAudible = keepAudible ?? [],
            },
            password);

    /// <summary>The state of both, or the one that is not protected.</summary>
    public static ProtectionState PictureState(this ProtectionStatus status) =>
        Pictures.Select(channel => status[channel].State).FirstOrDefault(
            state => state != ProtectionState.Protected, ProtectionState.Protected);

    public static bool IsPictureEnabled(this ProtectionPolicy policy) => Pictures.Any(policy.IsEnabled);

    /// <summary>The user's choice for both, and the status after the last of them.</summary>
    public static async Task<ProtectionStatus> SetPictureAsync(
        this ProtectionControl control,
        ProtectionPolicy policy,
        bool enabled)
    {
        ProtectionStatus? status = null;
        foreach (ProtectionTarget target in policy.Allowlist.Targets.Where(target => Pictures.Contains(target.Channel)))
        {
            status = await control.SetAsync(target, enabled);
        }

        return status!;
    }

    public static async Task RefreshPictureAsync(this ProtectionProviderCoordinator coordinator)
    {
        foreach (MediaChannel channel in Pictures)
        {
            await coordinator.RefreshChannelAsync(channel);
        }
    }
}
