namespace CueBlind.Agent.Logging;

public static class SafeLogEvents
{
    public const string HostStarting = "agent.host.starting";
    public const string HostStarted = "agent.host.started";
    public const string HostStopping = "agent.host.stopping";
    public const string HostStopped = "agent.host.stopped";
    public const string HostStartFailed = "agent.host.start_failed";
    public const string HostStopFailed = "agent.host.stop_failed";
    public const string SingleInstanceAcquired = "agent.single_instance.acquired";
    public const string SingleInstanceBlocked = "agent.single_instance.blocked";
    public const string SingleInstanceAbandoned = "agent.single_instance.abandoned";
    public const string SettingsLoaded = "agent.settings.loaded";
    public const string SettingsMissingUsingDefaults = "agent.settings.missing_defaults";
    public const string SettingsInvalidUsingDefaults = "agent.settings.invalid_defaults";
    public const string SettingsUnsupportedVersionUsingDefaults = "agent.settings.unsupported_version_defaults";
    public const string SettingsLoadFailedUsingDefaults = "agent.settings.load_failed_defaults";
    public const string SettingsSaved = "agent.settings.saved";
    public const string SettingsSaveFailed = "agent.settings.save_failed";
    public const string SettingsSaveBlockedUnsupportedVersion = "agent.settings.save_blocked_unsupported_version";
    public const string FormerSettingsNotMoved = "agent.settings.former_not_moved";
    public const string PolicyInitialized = "agent.policy.initialized";
    public const string PolicyUpdated = "agent.policy.updated";
    public const string StatusRefreshFailed = "agent.status.refresh_failed";
    public const string UnhandledException = "agent.unhandled_exception";
    public const string SessionEnding = "agent.session.ending";
    public const string PipeServerStarted = "agent.pipe.started";
    public const string PipeServerStopped = "agent.pipe.stopped";
    public const string PipeServerStartFailed = "agent.pipe.start_failed";
    public const string PipeClientRejected = "agent.pipe.client_rejected";
    public const string PipeConnectionFailed = "agent.pipe.connection_failed";
    public const string PipeRequestInvalidFrame = "agent.pipe.request_rejected.invalid_frame";
    public const string PipeRequestProtocolParseFailed = "agent.pipe.request_rejected.protocol_parse_failed";
    public const string PipeRequestTargetNotAllowlisted = "agent.pipe.request_rejected.target_not_allowlisted";
    public const string PipeRequestChannelMismatch = "agent.pipe.request_rejected.channel_mismatch";
    public const string PipeRequestSourceNotAllowed = "agent.pipe.request_rejected.source_not_allowed";
    public const string PipeRequestCoordinatorUnavailable = "agent.pipe.request_rejected.coordinator_unavailable";
    public const string PipeRequestUnexpectedDirection = "agent.pipe.request_rejected.unexpected_direction";
    public const string PipeRequestProviderFailed = "agent.pipe.request_provider_failed";
    public const string ProviderInitialized = "agent.provider.initialized";
    public const string ProviderInitializationFailed = "agent.provider.initialization_failed";
    public const string ProviderStarted = "agent.provider.started";
    public const string ProviderStartFailed = "agent.provider.start_failed";
    public const string ProviderStopped = "agent.provider.stopped";
    public const string ProviderStopFailed = "agent.provider.stop_failed";
    public const string ProviderDisposeFailed = "agent.provider.dispose_failed";
    public const string ProviderObservationCommitted = "agent.provider.observation_committed";
    public const string ProviderOperationFailed = "agent.provider.operation_failed";
    public const string ProviderOperationTimedOut = "agent.provider.operation_timed_out";
    public const string ProviderOperationCanceled = "agent.provider.operation_canceled";
    public const string ProviderQuarantined = "agent.provider.quarantined";
    public const string ProviderActionBlockedQuarantined = "agent.provider.action_blocked_quarantined";
    public const string ProviderActionBlockedBusy = "agent.provider.action_blocked_busy";
    public const string ProviderProtectionLost = "agent.provider.protection_lost";
    public const string ProviderRecheckFailed = "agent.provider.recheck_failed";
    public const string ObsRestoreSaveFailed = "agent.obs.restore_save_failed";
    public const string BrowserConnectionsSaveFailed = "agent.browsers.save_failed";
    public const string UpdateCheckFailed = "agent.update.check_failed";
    public const string UpdateInstalling = "agent.update.installing";
    public const string UpdateFailed = "agent.update.failed";
    public const string InvalidEvent = "agent.invalid_event";

    private static readonly HashSet<string> KnownEvents = new(StringComparer.Ordinal)
    {
        HostStarting,
        HostStarted,
        HostStopping,
        HostStopped,
        HostStartFailed,
        HostStopFailed,
        SingleInstanceAcquired,
        SingleInstanceBlocked,
        SingleInstanceAbandoned,
        SettingsLoaded,
        SettingsMissingUsingDefaults,
        SettingsInvalidUsingDefaults,
        SettingsUnsupportedVersionUsingDefaults,
        SettingsLoadFailedUsingDefaults,
        SettingsSaved,
        SettingsSaveFailed,
        SettingsSaveBlockedUnsupportedVersion,
        PolicyInitialized,
        PolicyUpdated,
        StatusRefreshFailed,
        UnhandledException,
        SessionEnding,
        PipeServerStarted,
        PipeServerStopped,
        PipeServerStartFailed,
        PipeClientRejected,
        PipeConnectionFailed,
        PipeRequestInvalidFrame,
        PipeRequestProtocolParseFailed,
        PipeRequestTargetNotAllowlisted,
        PipeRequestChannelMismatch,
        PipeRequestSourceNotAllowed,
        PipeRequestCoordinatorUnavailable,
        PipeRequestUnexpectedDirection,
        PipeRequestProviderFailed,
        ProviderInitialized,
        ProviderInitializationFailed,
        ProviderStarted,
        ProviderStartFailed,
        ProviderStopped,
        ProviderStopFailed,
        ProviderDisposeFailed,
        ProviderObservationCommitted,
        ProviderOperationFailed,
        ProviderOperationTimedOut,
        ProviderOperationCanceled,
        ProviderQuarantined,
        ProviderActionBlockedQuarantined,
        ProviderActionBlockedBusy,
        ProviderProtectionLost,
        ProviderRecheckFailed,
        ObsRestoreSaveFailed,
        BrowserConnectionsSaveFailed,
        UpdateCheckFailed,
        UpdateInstalling,
        UpdateFailed,
        FormerSettingsNotMoved,
        InvalidEvent,
    };

    public static bool IsKnown(string? eventCode)
    {
        return eventCode is not null && KnownEvents.Contains(eventCode);
    }
}

internal static class SafeLogEventName
{
    public static bool IsValid(string? value)
    {
        return SafeLogEvents.IsKnown(value);
    }
}
