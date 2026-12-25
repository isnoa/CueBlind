using System.ComponentModel;
using KeyShield.Agent.Providers;
using KeyShield.Agent.Services;
using KeyShield.Contracts.Policy;
using KeyShield.Contracts.Protection;

namespace KeyShield.Agent.Modules.Obs;

/// <summary>An OBS setup problem described by a fixed <see cref="ObsDetailCodes"/> value.</summary>
public sealed class ObsSetupException(string detail, Exception? innerException = null)
    : Exception("OBS is not set up.", innerException)
{
    public string Detail { get; } = detail;
}

/// <param name="VideoSources">Everything that can show the camera or the screen, cameras first.</param>
/// <param name="AudioSources">Everything that can pick up the room.</param>
public sealed record ObsSceneList(
    IReadOnlyList<string> Scenes,
    string CurrentScene,
    IReadOnlyList<ObsInput> VideoSources,
    IReadOnlyList<ObsInput> AudioSources);

/// <summary>Conditions the user should know about; none of them prevents saving.</summary>
/// <param name="ContentProblem">A fixed detail when the scene shows a camera or could show one.</param>
/// <param name="SourcesToHide">Sources of the current scene that would be hidden, or null when the scene is switched.</param>
/// <param name="Microphones">Inputs that audio protection will mute, or null when it is not used.</param>
public sealed record ObsSaveResult(
    bool IsCurrentScene,
    bool HasTransitionOverride,
    bool StudioModeEnabled,
    string? ContentProblem = null,
    IReadOnlyList<string>? Microphones = null,
    IReadOnlyList<string>? SourcesToHide = null);

/// <summary>
/// Saves the OBS connection, password and protection targets. Runs only for an explicit action in the
/// Agent window and never switches an OBS scene, hides a source or mutes an input.
/// </summary>
public sealed class ObsSetupService
{
    /// <summary>The target names the browser popup asks for.</summary>
    public const string TargetId = "obs_profile";
    public const string AudioTargetId = "obs_microphones";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    private readonly ObsSettingsStore _settings;
    private readonly IObsCredentialStore _credentials;
    private readonly IPolicyExecutionService _policy;
    private readonly ProtectionProviderCoordinator _coordinator;
    private readonly ObsRestoreStore _restore;

    public ObsSetupService(
        ObsSettingsStore settings,
        IObsCredentialStore credentials,
        IPolicyExecutionService policy,
        ProtectionProviderCoordinator coordinator,
        ObsRestoreStore restore)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(restore);
        _settings = settings;
        _credentials = credentials;
        _policy = policy;
        _coordinator = coordinator;
        _restore = restore;
    }

    public ObsSettings? LoadSettings()
    {
        return _settings.TryLoad(out ObsSettings? settings) == ObsSettingsStatus.Loaded ? settings : null;
    }

    public bool HasStoredPassword()
    {
        return !string.IsNullOrEmpty(UseCredentials(store => store.ReadPassword()));
    }

    /// <param name="password">Typed password, or null to use the stored one.</param>
    public Task<ObsSceneList> LoadScenesAsync(int port, string? password)
    {
        return ConnectAsync(port, password, async client => new ObsSceneList(
            await client.GetSceneNamesAsync().ConfigureAwait(false),
            await client.GetCurrentProgramSceneAsync().ConfigureAwait(false),
            await ObsSceneContent.FindInputsAsync(client).ConfigureAwait(false),
            [.. (await ObsMicrophones.FindAsync(client).ConfigureAwait(false))
                .Select(found => new ObsInput(found.Name, found.Kind))]));
    }

    /// <summary>Saves only after OBS accepted the password and confirmed that the scene exists.</summary>
    /// <param name="privacyScene">May be empty when sources are hidden instead.</param>
    /// <param name="muteMicrophones">Whether the user allows audio protection to mute the microphones.</param>
    /// <param name="keepVisible">Sources that protection leaves visible.</param>
    /// <param name="keepAudible">Inputs that protection does not mute.</param>
    public async Task<ObsSaveResult> SaveAsync(
        int port,
        string? password,
        string privacyScene,
        bool muteMicrophones = false,
        ObsVideoMethod videoMethod = ObsVideoMethod.SwitchScene,
        IReadOnlyList<string>? keepVisible = null,
        IReadOnlyList<string>? keepAudible = null)
    {
        ArgumentNullException.ThrowIfNull(privacyScene);
        keepVisible ??= [];
        keepAudible ??= [];
        bool switchesScene = videoMethod == ObsVideoMethod.SwitchScene;
        if (switchesScene)
        {
            ArgumentException.ThrowIfNullOrEmpty(privacyScene);
        }

        ObsRestoreRecord record = _restore.Current;
        if (record.Port == port
            && ((!muteMicrophones && record.MutedInputs.Count > 0)
                || (record.PreviousScene is not null
                    && LoadSettings() is { VideoMethod: ObsVideoMethod.SwitchScene } previous
                    && (!switchesScene || previous.PrivacyScene != privacyScene))))
        {
            // Nothing could unmute the microphones or return to the scene afterwards.
            throw new ObsSetupException(ObsDetailCodes.ProtectionActive);
        }

        ObsSaveResult result = await ConnectAsync(port, password, async client =>
        {
            string current = await client.GetCurrentProgramSceneAsync().ConfigureAwait(false);
            IReadOnlyList<string> scenes = await client.GetSceneNamesAsync().ConfigureAwait(false);
            if (switchesScene && !scenes.Contains(privacyScene, StringComparer.Ordinal))
            {
                throw new ObsSetupException(ObsDetailCodes.SceneNotFound);
            }

            // Protection that leaves everything as it is must not be shown as protection.
            if (!switchesScene
                && await ObsSceneContent.FindInputsAsync(client).ConfigureAwait(false) is { Count: > 0 } sources
                && sources.All(source => keepVisible.Contains(source.Name)))
            {
                throw new ObsSetupException(ObsDetailCodes.NoSourceSelected);
            }

            IReadOnlyList<ObsMicrophone> microphones = muteMicrophones
                ? await ObsMicrophones.FindAsync(client).ConfigureAwait(false)
                : [];
            if (microphones.Count > 0 && microphones.All(found => keepAudible.Contains(found.Name)))
            {
                throw new ObsSetupException(ObsDetailCodes.NoMicrophoneSelected);
            }

            return new ObsSaveResult(
                switchesScene && current == privacyScene,
                await client.HasTransitionOverrideAsync(switchesScene ? privacyScene : current).ConfigureAwait(false),
                await client.GetStudioModeEnabledAsync().ConfigureAwait(false),
                switchesScene
                    ? await ObsSceneContent
                        .FindPrivacySceneProblemAsync(client, privacyScene, keepVisible)
                        .ConfigureAwait(false)
                    : null,
                muteMicrophones
                    ? [.. microphones.Select(found => found.Name).Except(keepAudible)]
                    : null,
                switchesScene
                    ? null
                    : [.. (await ObsSceneContent.FindExposedAsync(client, current).ConfigureAwait(false))
                        .Select(found => found.Item.SourceName)
                        .Except(keepVisible)]);
        }).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(password))
        {
            UseCredentials(store =>
            {
                store.SavePassword(password);
                return true;
            });
        }

        bool saved = _settings.TrySave(new ObsSettings
            {
                Port = port,
                PrivacyScene = privacyScene,
                VideoMethod = videoMethod,
                MuteMicrophones = muteMicrophones,
                KeepVisible = keepVisible,
                KeepAudible = keepAudible,
            })
            && _policy.RegisterTarget(ProtectionTarget.Create(
                TargetId,
                ObsProtectionProvider.TargetApplicationId,
                ObsVideoProtectionProvider.TargetMediaPath,
                MediaChannel.Video))
            && (muteMicrophones
                ? _policy.RegisterTarget(ProtectionTarget.Create(
                    AudioTargetId,
                    ObsProtectionProvider.TargetApplicationId,
                    ObsAudioProtectionProvider.TargetMediaPath,
                    MediaChannel.Audio))
                : RemoveAudioTarget());
        await RefreshAsync().ConfigureAwait(false);
        return saved ? result : throw new ObsSetupException(ObsDetailCodes.SettingsSaveFailed);
    }

    /// <summary>Removes everything saved by this service. Scenes, hidden sources and mutes in OBS stay as they are.</summary>
    public async Task RemoveAsync()
    {
        bool removed = _policy.RemoveTarget(TargetId) & RemoveAudioTarget();
        _policy.SetChannelSelection(MediaChannel.Video, protectionEnabled: false);
        removed &= _settings.TryDelete() & _restore.TryClear();
        try
        {
            UseCredentials(store =>
            {
                store.DeletePassword();
                return true;
            });
        }
        finally
        {
            await RefreshAsync().ConfigureAwait(false);
        }

        if (!removed)
        {
            throw new ObsSetupException(ObsDetailCodes.SettingsSaveFailed);
        }
    }

    private bool RemoveAudioTarget()
    {
        bool removed = _policy.RemoveTarget(AudioTargetId);
        _policy.SetChannelSelection(MediaChannel.Audio, protectionEnabled: false);
        return removed;
    }

    private async Task<T> ConnectAsync<T>(int port, string? password, Func<ObsWebSocketClient, Task<T>> operation)
    {
        string? effective = string.IsNullOrEmpty(password)
            ? UseCredentials(store => store.ReadPassword())
            : password;
        if (string.IsNullOrEmpty(effective))
        {
            throw new ObsSetupException(ObsDetailCodes.PasswordMissing);
        }

        try
        {
            await using ObsWebSocketClient client = await ObsWebSocketClient
                .ConnectAsync(port, effective, Timeout, Timeout)
                .ConfigureAwait(false);
            return await operation(client).ConfigureAwait(false);
        }
        catch (ObsClientException ex)
        {
            throw new ObsSetupException(ObsDetailCodes.FromFailure(ex.Failure), ex);
        }
    }

    private T UseCredentials<T>(Func<IObsCredentialStore, T> action)
    {
        try
        {
            return action(_credentials);
        }
        catch (Win32Exception ex)
        {
            throw new ObsSetupException(ObsDetailCodes.CredentialStoreFailed, ex);
        }
    }

    private async Task RefreshAsync()
    {
        await Task.WhenAll(
            _coordinator.RefreshChannelAsync(MediaChannel.Video).AsTask(),
            _coordinator.RefreshChannelAsync(MediaChannel.Audio).AsTask()).ConfigureAwait(false);
        _policy.RefreshStatus();
    }
}
