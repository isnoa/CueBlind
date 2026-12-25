using System.ComponentModel;
using CueBlind.Agent.Providers;
using CueBlind.Agent.Services;
using CueBlind.Contracts.Policy;
using CueBlind.Contracts.Protection;

namespace CueBlind.Agent.Modules.Obs;

/// <summary>An OBS setup problem described by a fixed <see cref="ObsDetailCodes"/> value.</summary>
public sealed class ObsSetupException(string detail, Exception? innerException = null)
    : Exception("OBS is not set up.", innerException)
{
    public string Detail { get; } = detail;
}

/// <param name="PictureSources">Everything that can show the camera or the screen.</param>
/// <param name="AudioSources">Everything that can pick up the room.</param>
public sealed record ObsSceneList(
    IReadOnlyList<string> Scenes,
    string CurrentScene,
    IReadOnlyList<ObsInput> PictureSources,
    IReadOnlyList<ObsInput> AudioSources);

/// <summary>Conditions the user should know about; none of them prevents saving.</summary>
/// <param name="ContentProblems">Fixed details when the scene shows a camera or the screen, or could show one.</param>
/// <param name="NothingToProtect">Chosen channels without a source that would be hidden or muted now.</param>
public sealed record ObsSaveResult(
    bool IsCurrentScene,
    bool HasTransitionOverride,
    bool StudioModeEnabled,
    IReadOnlyList<string> ContentProblems,
    IReadOnlyList<MediaChannel> NothingToProtect);

/// <summary>
/// Saves the OBS connection, password and protection targets. Runs only for an explicit action in the
/// Agent window and never switches an OBS scene, hides a source or mutes an input.
/// </summary>
public sealed class ObsSetupService
{
    /// <summary>The target names the browser popup asks for.</summary>
    public const string CameraTargetId = "obs_camera";
    public const string ScreenTargetId = "obs_screen";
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

    /// <summary>The targets of the camera and the screen.</summary>
    public static IEnumerable<ProtectionTarget> CreatePictureTargets() =>
        [CreateTarget(MediaChannel.Camera), CreateTarget(MediaChannel.Screen)];

    private static ProtectionTarget CreateTarget(MediaChannel channel) => ProtectionTarget.Create(
        GetTargetId(channel),
        ObsProtectionProvider.TargetApplicationId,
        channel == MediaChannel.Audio
            ? ObsAudioProtectionProvider.TargetMediaPath
            : ObsVideoProtectionProvider.GetTargetMediaPath(channel),
        channel);

    private static string GetTargetId(MediaChannel channel) => channel switch
    {
        MediaChannel.Camera => CameraTargetId,
        MediaChannel.Screen => ScreenTargetId,
        MediaChannel.Audio => AudioTargetId,
        _ => throw new ArgumentOutOfRangeException(nameof(channel)),
    };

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
    /// <param name="settings">The privacy scene may be empty when sources are hidden instead.</param>
    /// <param name="password">Typed password, or null to use the stored one.</param>
    public async Task<ObsSaveResult> SaveAsync(ObsSettings settings, string? password)
    {
        ArgumentNullException.ThrowIfNull(settings);
        bool switchesScene = settings.VideoMethod == ObsVideoMethod.SwitchScene;
        if (switchesScene)
        {
            ArgumentException.ThrowIfNullOrEmpty(settings.PrivacyScene);
        }

        MediaChannel[] chosen = [.. Enum.GetValues<MediaChannel>().Where(settings.Protects)];
        if (chosen.Length == 0)
        {
            throw new ObsSetupException(ObsDetailCodes.NothingSelected);
        }

        ObsRestoreRecord record = _restore.Current;
        if (record.Port == settings.Port
            && (Enum.GetValues<MediaChannel>().Any(channel => !settings.Protects(channel) && record.HasChanged(channel))
                || (record.PreviousScene is not null
                    && LoadSettings() is { VideoMethod: ObsVideoMethod.SwitchScene } previous
                    && (!switchesScene || previous.PrivacyScene != settings.PrivacyScene))))
        {
            // Nothing could show or unmute it, or return to the scene afterwards.
            throw new ObsSetupException(ObsDetailCodes.ProtectionActive);
        }

        ObsSaveResult result = await ConnectAsync(
                settings.Port, password, client => CheckAsync(client, settings, chosen))
            .ConfigureAwait(false);

        if (!string.IsNullOrEmpty(password))
        {
            UseCredentials(store =>
            {
                store.SavePassword(password);
                return true;
            });
        }

        bool saved = _settings.TrySave(settings);
        foreach (MediaChannel channel in Enum.GetValues<MediaChannel>())
        {
            saved = saved
                && (chosen.Contains(channel) ? _policy.RegisterTarget(CreateTarget(channel)) : RemoveTarget(channel));
        }

        await RefreshAsync().ConfigureAwait(false);
        return saved ? result : throw new ObsSetupException(ObsDetailCodes.SettingsSaveFailed);
    }

    private static async Task<ObsSaveResult> CheckAsync(
        ObsWebSocketClient client,
        ObsSettings settings,
        IReadOnlyList<MediaChannel> chosen)
    {
        bool switchesScene = settings.VideoMethod == ObsVideoMethod.SwitchScene;
        string current = await client.GetCurrentProgramSceneAsync().ConfigureAwait(false);
        IReadOnlyList<string> scenes = await client.GetSceneNamesAsync().ConfigureAwait(false);
        if (switchesScene && !scenes.Contains(settings.PrivacyScene, StringComparer.Ordinal))
        {
            throw new ObsSetupException(ObsDetailCodes.SceneNotFound);
        }

        MediaChannel[] pictures = [.. chosen.Where(channel => channel != MediaChannel.Audio)];
        var problems = new List<string>();
        var nothing = new List<MediaChannel>();
        if (switchesScene)
        {
            foreach (MediaChannel channel in pictures)
            {
                if (await ObsSceneContent
                    .FindPrivacySceneProblemAsync(client, settings.PrivacyScene, channel, settings.KeepVisible)
                    .ConfigureAwait(false) is { } problem)
                {
                    problems.Add(problem);
                }
            }
        }
        else
        {
            IReadOnlyList<ObsInput> inputs = await ObsSceneContent.FindInputsAsync(client).ConfigureAwait(false);
            IReadOnlyList<ObsExposedItem> visible =
                await ObsSceneContent.FindExposedAsync(client, current).ConfigureAwait(false);
            ObsInput[] sources =
            [
                .. inputs.Where(input => pictures.Any(channel =>
                    ObsSceneContent.CanShow(ObsSceneContent.GetPicture(input.Kind), channel))),
            ];
            if (sources.Length > 0 && sources.All(source => settings.KeepVisible.Contains(source.Name)))
            {
                // Nothing would ever be kept back. For only one of the two that is a choice, shown as such.
                throw new ObsSetupException(ObsDetailCodes.NoSourceSelected);
            }

            foreach (MediaChannel channel in pictures)
            {
                if (!visible.Any(found =>
                    found.CanShow(channel) && !settings.KeepVisible.Contains(found.Item.SourceName)))
                {
                    nothing.Add(channel);
                }
            }
        }

        if (settings.MuteMicrophones)
        {
            IReadOnlyList<ObsMicrophone> microphones = await ObsMicrophones.FindAsync(client).ConfigureAwait(false);
            if (microphones.Count == 0)
            {
                nothing.Add(MediaChannel.Audio);
            }
            else if (microphones.All(found => settings.KeepAudible.Contains(found.Name)))
            {
                throw new ObsSetupException(ObsDetailCodes.NoMicrophoneSelected);
            }
        }

        return new ObsSaveResult(
            switchesScene && pictures.Length > 0 && current == settings.PrivacyScene,
            pictures.Length > 0 && await client
                .HasTransitionOverrideAsync(switchesScene ? settings.PrivacyScene : current)
                .ConfigureAwait(false),
            pictures.Length > 0 && await client.GetStudioModeEnabledAsync().ConfigureAwait(false),
            problems,
            nothing);
    }

    /// <summary>Removes everything saved by this service. Scenes, hidden sources and mutes in OBS stay as they are.</summary>
    public async Task RemoveAsync()
    {
        bool removed = true;
        foreach (MediaChannel channel in Enum.GetValues<MediaChannel>())
        {
            removed &= RemoveTarget(channel);
        }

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

    private bool RemoveTarget(MediaChannel channel)
    {
        bool removed = _policy.RemoveTarget(GetTargetId(channel));
        _policy.SetChannelSelection(channel, protectionEnabled: false);
        _restore.SetProtected(channel, false);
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
        await Task.WhenAll(Enum.GetValues<MediaChannel>()
            .Select(channel => _coordinator.RefreshChannelAsync(channel).AsTask())).ConfigureAwait(false);
        _policy.RefreshStatus();
    }
}
