using KeyShield.Agent.Logging;
using KeyShield.Agent.Settings;
using KeyShield.Contracts.Policy;
using KeyShield.Contracts.Protection;

namespace KeyShield.Agent.Services;

public interface IProtectionStatusProvider
{
    ProtectionStatus GetStatus();
}

public sealed class UnavailableProtectionStatusProvider : IProtectionStatusProvider
{
    public const string AudioNotConfiguredDetail = "audio_protection_not_configured";
    public const string VideoNotConfiguredDetail = "video_protection_not_configured";

    public ProtectionStatus GetStatus()
    {
        return ProtectionStatus.Create(
            ProtectionObservation.Unconfirmed(ProtectionState.Unavailable),
            ProtectionObservation.Unconfirmed(ProtectionState.Unavailable),
            [AudioNotConfiguredDetail, VideoNotConfiguredDetail]);
    }
}

public interface IPolicyExecutionService
{
    ProtectionPolicy Policy { get; }

    ProtectionStatus Status { get; }

    bool IsInitialized { get; }

    event EventHandler? StateChanged;

    void Initialize();

    void RefreshStatus();

    PolicyDecision EvaluateSensitiveContext(SensitiveContextDetection detection, string targetId);

    void SetUserSelection(bool audioProtectionEnabled, bool videoProtectionEnabled);

    /// <summary>Atomically updates one channel selection and preserves the other channel.</summary>
    void SetChannelSelection(MediaChannel channel, bool protectionEnabled);

    void SetMode(ProtectionMode mode);

    /// <summary>
    /// Adds or replaces an allowlisted target after an explicit user action in the Agent. Returns
    /// false when the change could not be saved and will be lost on restart.
    /// </summary>
    bool RegisterTarget(ProtectionTarget target);

    /// <summary>Removes an allowlisted target. Returns false when the change could not be saved.</summary>
    bool RemoveTarget(string targetId);
}

public sealed class PolicyExecutionService : IPolicyExecutionService
{
    // Serializes policy read-modify-write with its persistence, and status reads with their publication.
    // StateChanged is always raised outside this lock.
    private readonly object _updateLock = new();
    private readonly SettingsStore _settingsStore;
    private readonly IProtectionStatusProvider _statusProvider;
    private readonly ISafeAgentLogger _logger;

    // The file holds settings that could not be used. Saving would replace them with the defaults.
    private SettingsLoadStatus? _persistenceBlockedBy;

    public PolicyExecutionService(
        SettingsStore settingsStore,
        IProtectionStatusProvider statusProvider,
        ISafeAgentLogger logger)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(statusProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _settingsStore = settingsStore;
        _statusProvider = statusProvider;
        _logger = logger;
        Policy = AgentSettings.Default.ToPolicy();
        Status = ProtectionStatus.Create(
            ProtectionObservation.Unconfirmed(ProtectionState.Unknown),
            ProtectionObservation.Unconfirmed(ProtectionState.Unknown),
            ["agent_not_initialized"]);
    }

    public ProtectionPolicy Policy { get; private set; }

    public ProtectionStatus Status { get; private set; }

    public bool IsInitialized { get; private set; }

    public event EventHandler? StateChanged;

    public void Initialize()
    {
        if (IsInitialized)
        {
            return;
        }

        SettingsLoadResult loadResult = _settingsStore.Load();
        ProtectionStatus status = _statusProvider.GetStatus();

        Policy = loadResult.Settings.ToPolicy();
        Status = status;
        _persistenceBlockedBy = loadResult.Status is SettingsLoadStatus.UnsupportedVersion or SettingsLoadStatus.IoError
            ? loadResult.Status
            : null;
        IsInitialized = true;

        switch (loadResult.Status)
        {
            case SettingsLoadStatus.Loaded:
                _logger.Info(SafeLogEvents.SettingsLoaded);
                break;
            case SettingsLoadStatus.Missing:
                _logger.Warning(SafeLogEvents.SettingsMissingUsingDefaults);
                break;
            case SettingsLoadStatus.Invalid:
                _logger.Warning(SafeLogEvents.SettingsInvalidUsingDefaults);
                break;
            case SettingsLoadStatus.UnsupportedVersion:
                _logger.Warning(SafeLogEvents.SettingsUnsupportedVersionUsingDefaults);
                break;
            case SettingsLoadStatus.IoError:
                _logger.Warning(SafeLogEvents.SettingsLoadFailedUsingDefaults);
                break;
            default:
                _logger.Warning(SafeLogEvents.SettingsInvalidUsingDefaults);
                break;
        }

        _logger.Info(SafeLogEvents.PolicyInitialized);
        OnStateChanged();
    }

    public void RefreshStatus()
    {
        EnsureInitialized();
        lock (_updateLock)
        {
            try
            {
                Status = _statusProvider.GetStatus();
            }
            catch (Exception ex)
            {
                Status = ProtectionStatus.Create(
                    ProtectionObservation.Unconfirmed(ProtectionState.Unavailable),
                    ProtectionObservation.Unconfirmed(ProtectionState.Unavailable),
                    ["status_refresh_failed"]);
                _logger.Error(SafeLogEvents.StatusRefreshFailed, ex);
            }
        }

        OnStateChanged();
    }

    public PolicyDecision EvaluateSensitiveContext(SensitiveContextDetection detection, string targetId)
    {
        EnsureInitialized();
        return Policy.EvaluateSensitiveContext(detection, targetId);
    }

    public void SetUserSelection(bool audioProtectionEnabled, bool videoProtectionEnabled)
    {
        UpdatePolicy(policy => policy.WithUserSelection(audioProtectionEnabled, videoProtectionEnabled));
    }

    public void SetChannelSelection(MediaChannel channel, bool protectionEnabled)
    {
        UpdatePolicy(policy => channel switch
        {
            MediaChannel.Audio => policy.WithUserSelection(protectionEnabled, policy.VideoProtectionEnabled),
            MediaChannel.Video => policy.WithUserSelection(policy.AudioProtectionEnabled, protectionEnabled),
            _ => throw new ArgumentOutOfRangeException(nameof(channel)),
        });
    }

    public void SetMode(ProtectionMode mode)
    {
        UpdatePolicy(policy => ProtectionPolicy.Create(
            mode,
            policy.AudioProtectionEnabled,
            policy.VideoProtectionEnabled,
            policy.Allowlist));
    }

    public bool RegisterTarget(ProtectionTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return UpdatePolicy(policy => WithTargets(
            policy,
            policy.Allowlist.Targets.Where(existing => existing.TargetId != target.TargetId).Append(target)));
    }

    public bool RemoveTarget(string targetId)
    {
        ArgumentException.ThrowIfNullOrEmpty(targetId);
        return UpdatePolicy(policy => WithTargets(
            policy,
            policy.Allowlist.Targets.Where(existing => existing.TargetId != targetId)));
    }

    private static ProtectionPolicy WithTargets(ProtectionPolicy policy, IEnumerable<ProtectionTarget> targets)
    {
        return ProtectionPolicy.Create(
            policy.Mode,
            policy.AudioProtectionEnabled,
            policy.VideoProtectionEnabled,
            ProtectionAllowlist.Create(targets));
    }

    private bool UpdatePolicy(Func<ProtectionPolicy, ProtectionPolicy> update)
    {
        EnsureInitialized();
        bool saved;
        lock (_updateLock)
        {
            Policy = update(Policy);
            saved = PersistPolicy();
        }

        OnStateChanged();
        return saved;
    }

    private bool PersistPolicy()
    {
        if (_persistenceBlockedBy is not null)
        {
            _logger.Warning(_persistenceBlockedBy == SettingsLoadStatus.UnsupportedVersion
                ? SafeLogEvents.SettingsSaveBlockedUnsupportedVersion
                : SafeLogEvents.SettingsSaveFailed);
            _logger.Info(SafeLogEvents.PolicyUpdated);
            return false;
        }

        SettingsSaveResult result = _settingsStore.TrySave(AgentSettings.FromPolicy(Policy));
        if (result.Status == SettingsSaveStatus.Saved)
        {
            _logger.Info(SafeLogEvents.SettingsSaved);
        }
        else
        {
            _logger.Warning(SafeLogEvents.SettingsSaveFailed);
        }

        _logger.Info(SafeLogEvents.PolicyUpdated);
        return result.Status == SettingsSaveStatus.Saved;
    }

    private void EnsureInitialized()
    {
        if (!IsInitialized)
        {
            throw new InvalidOperationException("Policy execution service is not initialized.");
        }
    }

    private void OnStateChanged()
    {
        StateChanged?.Invoke(this, EventArgs.Empty);
    }
}
