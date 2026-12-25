using System.Threading.Channels;
using KeyShield.Agent.Logging;
using KeyShield.Contracts.Policy;
using KeyShield.Contracts.Protection;

namespace KeyShield.Agent.Providers;

/// <summary>
/// Owns provider lifecycle, channel-scoped concurrency, timeout/fencing, quarantine and
/// Apply -> Query verification. All mutations of a channel snapshot pass through this type.
/// </summary>
public sealed class ProtectionProviderCoordinator : IAsyncDisposable, IDisposable
{
    private static readonly TimeSpan BusyPollInterval = TimeSpan.FromMilliseconds(20);

    private readonly object _sync = new();
    private readonly Dictionary<MediaChannel, ChannelRuntime> _channels;
    private readonly List<IProtectionChannelProvider> _providers;
    private readonly CompositeProtectionStatusProvider _statusProvider;
    private readonly ISafeAgentLogger _logger;
    private readonly ProtectionProviderOptions _options;

    private Task? _startTask;
    private Task? _stopTask;
    private Task? _disposeTask;
    private bool _stopping;
    private bool _disposed;

    public ProtectionProviderCoordinator(
        IEnumerable<IProtectionChannelProvider> providers,
        CompositeProtectionStatusProvider statusProvider,
        ISafeAgentLogger logger,
        ProtectionProviderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(statusProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _statusProvider = statusProvider;
        _logger = logger;
        _options = options ?? ProtectionProviderOptions.Default;
        _options.Validate();

        var byChannel = new Dictionary<MediaChannel, IProtectionChannelProvider>();
        foreach (IProtectionChannelProvider provider in providers)
        {
            ArgumentNullException.ThrowIfNull(provider);
            ProtectionProviderIdentifiers.ValidateChannel(provider.Channel, nameof(provider.Channel));
            ProtectionProviderIdentifiers.ValidateIdentifier(provider.ProviderId, nameof(provider.ProviderId));
            if (!byChannel.TryAdd(provider.Channel, provider))
            {
                throw new ArgumentException(
                    $"Duplicate provider registered for channel {provider.Channel}.",
                    nameof(providers));
            }
        }

        _providers = byChannel.Values.ToList();
        _channels = new Dictionary<MediaChannel, ChannelRuntime>
        {
            [MediaChannel.Audio] = new ChannelRuntime(MediaChannel.Audio, byChannel.GetValueOrDefault(MediaChannel.Audio)),
            [MediaChannel.Video] = new ChannelRuntime(MediaChannel.Video, byChannel.GetValueOrDefault(MediaChannel.Video)),
        };
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_stopping)
            {
                throw new InvalidOperationException("Provider coordinator is stopping.");
            }

            _startTask ??= Task.Run(() => StartCoreAsync(cancellationToken));
            return _startTask;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task stopTask;
        lock (_sync)
        {
            stopTask = EnsureStopTaskUnderLock();
        }

        return WaitForStopAsync(stopTask, cancellationToken);
    }

    /// <summary>
    /// Starts an explicit user-requested apply/deactivate operation and, only after a successful
    /// apply result, re-queries the provider. Apply acknowledgement alone never creates Protected.
    /// </summary>
    public async ValueTask<ProtectionStatus> ApplyAsync(
        MediaChannel channel,
        ProtectionTarget target,
        bool enableProtection,
        CancellationToken cancellationToken = default)
    {
        ProtectionProviderIdentifiers.ValidateChannel(channel, nameof(channel));
        ArgumentNullException.ThrowIfNull(target);
        if (target.Channel != channel)
        {
            throw new ArgumentException("Target channel must match the request channel.", nameof(target));
        }

        cancellationToken.ThrowIfCancellationRequested();
        ChannelRuntime runtime = GetChannel(channel);
        ChannelOperation? operation = null;

        await HoldRechecksAsync(runtime, cancellationToken).ConfigureAwait(false);
        lock (_sync)
        {
            runtime.PendingCommands--;
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_stopping || runtime.Provider is null || runtime.Lifecycle != ProviderLifecycle.Running)
            {
                LogActionBlocked(runtime, "not_running");
                return _statusProvider.GetStatus();
            }

            if (runtime.ActiveOperation is not null || runtime.Quarantined)
            {
                LogActionBlocked(runtime, runtime.Quarantined ? "quarantined" : "busy");
                return _statusProvider.GetStatus();
            }

            operation = BeginOperationLocked(runtime);
            runtime.EnableAcknowledged = false;
        }

        IProtectionChannelProvider provider = runtime.Provider!;
        ProtectionApplyRequest request = new(
            channel,
            target,
            enableProtection,
            operation.OperationId);

        ProviderCallResult<ProtectionApplyResult> call = await InvokeProviderAsync(
            token => provider.ApplyAsync(request, token),
            _options.ApplyTimeout,
            cancellationToken).ConfigureAwait(false);

        if (call.Status == ProviderCallStatus.Canceled)
        {
            HandleCanceled(runtime, operation, call.PendingTask);
            cancellationToken.ThrowIfCancellationRequested();
            return _statusProvider.GetStatus();
        }

        if (call.Status == ProviderCallStatus.TimedOut)
        {
            HandleTimeout(runtime, operation, call.PendingTask);
            return _statusProvider.GetStatus();
        }

        if (call.Status == ProviderCallStatus.Faulted)
        {
            FailOperation(runtime, operation, ProtectionProviderDetailCodes.ApplyFailed);
            return _statusProvider.GetStatus();
        }

        ProtectionApplyResult? applyResult = call.Value;
        if (applyResult is null || !applyResult.IsApplied)
        {
            string detail = applyResult?.Outcome switch
            {
                ProtectionApplyOutcome.Rejected => ProtectionProviderDetailCodes.ApplyRejected,
                ProtectionApplyOutcome.Unavailable => ProtectionProviderDetailCodes.Unavailable,
                _ => ProtectionProviderDetailCodes.ApplyFailed,
            };
            FailOperation(runtime, operation, detail, applyResult?.Error?.Code);
            return _statusProvider.GetStatus();
        }

        lock (_sync)
        {
            if (IsCurrentOperationLocked(runtime, operation))
            {
                runtime.EnableAcknowledged = enableProtection;
            }
        }

        // Apply was acknowledged. Verification through QueryStatusAsync is mandatory.
        return await VerifyOperationAsync(
            runtime,
            operation,
            enableProtection,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Performs a fresh status query. After a timed-out operation has actually terminated, this is
    /// the only path (other than reinitialization) that clears quarantine using a new generation.
    /// </summary>
    public async ValueTask<ProtectionStatus> RefreshChannelAsync(
        MediaChannel channel,
        CancellationToken cancellationToken = default)
    {
        ProtectionProviderIdentifiers.ValidateChannel(channel, nameof(channel));
        cancellationToken.ThrowIfCancellationRequested();
        ChannelRuntime runtime = GetChannel(channel);
        ChannelOperation? operation = null;

        await HoldRechecksAsync(runtime, cancellationToken).ConfigureAwait(false);
        lock (_sync)
        {
            runtime.PendingCommands--;
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_stopping || runtime.Provider is null || runtime.Lifecycle != ProviderLifecycle.Running)
            {
                LogActionBlocked(runtime, "not_running");
                return _statusProvider.GetStatus();
            }

            if (runtime.ActiveOperation is not null)
            {
                LogActionBlocked(runtime, "busy");
                return _statusProvider.GetStatus();
            }

            if (runtime.Quarantined)
            {
                ChannelOperation? quarantined = runtime.QuarantineOperation;
                Task? pending = quarantined?.UnderlyingTask;
                if (pending is not null && !pending.IsCompleted)
                {
                    LogActionBlocked(runtime, "quarantined");
                    return _statusProvider.GetStatus();
                }

                runtime.Quarantined = false;
                runtime.QuarantineOperation = null;
                runtime.ConnectionGeneration++;
            }

            operation = BeginOperationLocked(runtime);
        }

        return await QueryOperationAsync(runtime, operation, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Queries a channel again while it is shown as protected, or while the last command of the user
    /// was an enable that the provider acknowledged. In the second case fresh evidence may show it as
    /// protected again, for example after a long transition. Also queries while the provider cannot reach
    /// what it protects, so that the status follows a program that is started or closed later. The current
    /// status stays visible while the query runs. Never applies protection. Returns true when the channel status changed.
    /// </summary>
    public async ValueTask<bool> RecheckChannelAsync(
        MediaChannel channel,
        CancellationToken cancellationToken = default)
    {
        ProtectionProviderIdentifiers.ValidateChannel(channel, nameof(channel));
        cancellationToken.ThrowIfCancellationRequested();
        ChannelRuntime runtime = GetChannel(channel);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ProtectionChannelObservation before;
        ProtectionChannelObservation after;
        ChannelOperation operation;

        lock (_sync)
        {
            if (_disposed
                || _stopping
                || runtime.Lifecycle != ProviderLifecycle.Running
                || runtime.ActiveOperation is not null
                || runtime.RecheckTask is not null
                || runtime.PendingCommands > 0
                || runtime.Quarantined
                || !(runtime.EnableAcknowledged
                    || IsProtectedState(runtime.Observation)
                    || runtime.Provider is { IsReachabilityUnknown: true }))
            {
                return false;
            }

            before = runtime.Observation!;
            operation = BeginOperationLocked(runtime, isRecheck: true);
            runtime.RecheckTask = finished.Task;
        }

        try
        {
            await QueryOperationAsync(runtime, operation, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                after = runtime.Observation!;
                runtime.RecheckTask = null;
            }

            finished.SetResult();
        }

        if (IsProtectedState(before) && !IsProtectedState(after))
        {
            _logger.Warning(SafeLogEvents.ProviderProtectionLost);
        }

        return !HasSameStatus(before, after);
    }

    /// <summary>
    /// Completes when the provider has asked for a recheck and no operation that may have read the
    /// status before that is still running. An operation started later reads the new status itself.
    /// </summary>
    public async Task WaitForRecheckRequestAsync(MediaChannel channel, CancellationToken cancellationToken)
    {
        ProtectionProviderIdentifiers.ValidateChannel(channel, nameof(channel));
        ChannelRuntime runtime = GetChannel(channel);
        await runtime.RecheckRequests.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        while (IsBusy(runtime))
        {
            await Task.Delay(BusyPollInterval, _options.TimeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    private bool IsBusy(ChannelRuntime runtime)
    {
        lock (_sync)
        {
            return runtime.ActiveOperation is not null
                || runtime.RecheckTask is not null
                || runtime.PendingCommands > 0;
        }
    }

    /// <summary>
    /// Blocks new rechecks and waits for a running one, so that an explicit command is never rejected
    /// as busy because of background monitoring. The caller must decrement PendingCommands under the lock.
    /// </summary>
    private async Task HoldRechecksAsync(ChannelRuntime runtime, CancellationToken cancellationToken)
    {
        Task? recheck;
        lock (_sync)
        {
            runtime.PendingCommands++;
            recheck = runtime.RecheckTask;
        }

        if (recheck is null)
        {
            return;
        }

        try
        {
            await recheck.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_sync)
            {
                runtime.PendingCommands--;
            }

            throw;
        }
    }

    private static bool IsProtectedState(ProtectionChannelObservation? observation)
    {
        return observation?.State is ProtectionState.Protected or ProtectionState.PartiallyProtected;
    }

    private static bool HasSameStatus(
        ProtectionChannelObservation? first,
        ProtectionChannelObservation second)
    {
        return first is not null
            && first.State == second.State
            && first.Details.SequenceEqual(second.Details, StringComparer.Ordinal);
    }

    /// <summary>
    /// Called before a new explicit user request. If the channel is quarantined and the abandoned
    /// provider call has ended, re-queries it under a new generation; otherwise does nothing.
    /// <see cref="ApplyAsync"/> itself never clears quarantine, and no apply is resent here.
    /// </summary>
    public async ValueTask RecoverQuarantinedChannelAsync(
        MediaChannel channel,
        CancellationToken cancellationToken = default)
    {
        ProtectionProviderIdentifiers.ValidateChannel(channel, nameof(channel));
        ChannelRuntime runtime = GetChannel(channel);
        lock (_sync)
        {
            if (!runtime.Quarantined
                || runtime.QuarantineOperation?.UnderlyingTask is { IsCompleted: false })
            {
                return;
            }
        }

        await RefreshChannelAsync(channel, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops, reinitializes and starts one channel provider with a new connection generation,
    /// then performs a fresh query. The previous operation is fenced and can never commit.
    /// </summary>
    public async ValueTask<ProtectionStatus> ReinitializeChannelAsync(
        MediaChannel channel,
        CancellationToken cancellationToken = default)
    {
        ProtectionProviderIdentifiers.ValidateChannel(channel, nameof(channel));
        cancellationToken.ThrowIfCancellationRequested();
        ChannelRuntime runtime = GetChannel(channel);
        IProtectionChannelProvider? provider;
        bool wasInitialized;
        bool previousStopCompleted;

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_stopping)
            {
                throw new InvalidOperationException("Provider coordinator is stopping.");
            }

            provider = runtime.Provider;
            if (provider is null)
            {
                return _statusProvider.GetStatus();
            }

            if (runtime.ReinitializationInProgress
                || runtime.Lifecycle is ProviderLifecycle.Initializing
                    or ProviderLifecycle.Initialized
                    or ProviderLifecycle.Starting
                    or ProviderLifecycle.Reinitializing
                    or ProviderLifecycle.Stopping
                    or ProviderLifecycle.Stopped)
            {
                LogActionBlocked(runtime, "busy");
                return _statusProvider.GetStatus();
            }

            runtime.ReinitializationInProgress = true;
            runtime.ChannelEpoch++;
            runtime.ConnectionGeneration++;
            AbandonActiveOperationLocked(runtime);
            runtime.EnableAcknowledged = false;
            runtime.Quarantined = false;
            runtime.QuarantineOperation = null;
            wasInitialized = runtime.Initialized;
            previousStopCompleted = !wasInitialized;
            runtime.Lifecycle = ProviderLifecycle.Reinitializing;
            runtime.Initialized = false;
            runtime.Started = false;
            UpdateStatusLocked(
                channel,
                ProtectionChannelObservation.Unknown(ProtectionProviderDetailCodes.InitializationPending));
        }

        try
        {
            if (wasInitialized)
            {
                ProviderCallResult<bool> stopCall = await InvokeProviderStopAsync(
                    provider,
                    cancellationToken).ConfigureAwait(false);
                if (stopCall.Status == ProviderCallStatus.Canceled)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (stopCall.Status != ProviderCallStatus.Completed)
                {
                    lock (_sync)
                    {
                        if (runtime.Lifecycle == ProviderLifecycle.Reinitializing)
                        {
                            runtime.Initialized = wasInitialized;
                        }
                    }

                    FailLifecycle(
                        runtime,
                        ProtectionProviderDetailCodes.StopFailed,
                        "stop",
                        stopCall.Exception);
                    return _statusProvider.GetStatus();
                }

                previousStopCompleted = true;
            }

            if (!await TryInitializeChannelAsync(runtime, cancellationToken).ConfigureAwait(false))
            {
                return _statusProvider.GetStatus();
            }

            if (!await TryStartChannelAsync(runtime, cancellationToken).ConfigureAwait(false))
            {
                return _statusProvider.GetStatus();
            }

            return await RunFreshQueryAsync(runtime, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (_sync)
            {
                if (!previousStopCompleted && wasInitialized)
                {
                    runtime.Initialized = true;
                }

                if (runtime.Lifecycle is ProviderLifecycle.Reinitializing
                    or ProviderLifecycle.Initializing
                    or ProviderLifecycle.Starting)
                {
                    runtime.Lifecycle = ProviderLifecycle.Failed;
                    runtime.Started = false;
                    runtime.ChannelEpoch++;
                    UpdateStatusLocked(
                        channel,
                        ProtectionChannelObservation.Unavailable(
                            ProtectionProviderDetailCodes.OperationCanceled));
                }
            }

            throw;
        }
        finally
        {
            lock (_sync)
            {
                runtime.ReinitializationInProgress = false;
            }
        }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        ChannelRuntime[] runtimes = SnapshotChannels();
        foreach (ChannelRuntime runtime in runtimes)
        {
            if (runtime.Provider is null)
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            bool initialized = await TryInitializeChannelAsync(runtime, cancellationToken).ConfigureAwait(false);
            if (!initialized)
            {
                continue;
            }

            bool started = await TryStartChannelAsync(runtime, cancellationToken).ConfigureAwait(false);
            if (!started)
            {
                continue;
            }

            await RunFreshQueryAsync(runtime, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> TryInitializeChannelAsync(
        ChannelRuntime runtime,
        CancellationToken cancellationToken)
    {
        IProtectionChannelProvider provider = runtime.Provider!;
        long attemptGeneration;

        lock (_sync)
        {
            if (_stopping || _disposed)
            {
                return false;
            }

            runtime.Lifecycle = ProviderLifecycle.Initializing;
            runtime.ChannelEpoch++;
            runtime.ConnectionGeneration++;
            attemptGeneration = runtime.ConnectionGeneration;
            AbandonActiveOperationLocked(runtime);
            runtime.Quarantined = false;
            runtime.QuarantineOperation = null;
            runtime.Initialized = false;
            runtime.Started = false;
            UpdateStatusLocked(
                runtime.Channel,
                ProtectionChannelObservation.Unavailable(ProtectionProviderDetailCodes.InitializationPending));
        }

        ProtectionProviderContext context;
        try
        {
            context = new ProtectionProviderContext(
                runtime.Channel,
                provider.ProviderId,
                _options,
                () => runtime.RecheckRequests.Writer.TryWrite(true));
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            TryFailLifecycleAttempt(
                runtime,
                attemptGeneration,
                ProviderLifecycle.Initializing,
                ProtectionProviderDetailCodes.InitializationFailed,
                "init",
                ex);
            return false;
        }

        ProtectionProviderInitResult? result;
        try
        {
            result = await provider.InitializeAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryFailLifecycleAttempt(
                runtime,
                attemptGeneration,
                ProviderLifecycle.Initializing,
                ProtectionProviderDetailCodes.InitializationFailed,
                "init");
            throw;
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            TryFailLifecycleAttempt(
                runtime,
                attemptGeneration,
                ProviderLifecycle.Initializing,
                ProtectionProviderDetailCodes.InitializationFailed,
                "init",
                ex);
            return false;
        }

        if (result is null || !result.Succeeded)
        {
            TryFailLifecycleAttempt(
                runtime,
                attemptGeneration,
                ProviderLifecycle.Initializing,
                ProtectionProviderDetailCodes.InitializationFailed,
                "init");
            return false;
        }

        lock (_sync)
        {
            if (!IsLifecycleAttemptCurrentLocked(
                runtime,
                attemptGeneration,
                ProviderLifecycle.Initializing))
            {
                return false;
            }

            runtime.Initialized = true;
            runtime.Lifecycle = ProviderLifecycle.Initialized;
        }

        _logger.Info(SafeLogEvents.ProviderInitialized);
        return true;
    }

    private async Task<bool> TryStartChannelAsync(
        ChannelRuntime runtime,
        CancellationToken cancellationToken)
    {
        IProtectionChannelProvider provider = runtime.Provider!;
        long attemptGeneration;

        lock (_sync)
        {
            if (!runtime.Initialized
                || _stopping
                || _disposed
                || !IsLifecycleAttemptCurrentLocked(
                    runtime,
                    runtime.ConnectionGeneration,
                    ProviderLifecycle.Initialized))
            {
                return false;
            }

            runtime.Lifecycle = ProviderLifecycle.Starting;
            attemptGeneration = runtime.ConnectionGeneration;
        }

        try
        {
            await provider.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryFailLifecycleAttempt(
                runtime,
                attemptGeneration,
                ProviderLifecycle.Starting,
                ProtectionProviderDetailCodes.StartFailed,
                "start");
            throw;
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            TryFailLifecycleAttempt(
                runtime,
                attemptGeneration,
                ProviderLifecycle.Starting,
                ProtectionProviderDetailCodes.StartFailed,
                "start",
                ex);
            return false;
        }

        lock (_sync)
        {
            if (!IsLifecycleAttemptCurrentLocked(
                runtime,
                attemptGeneration,
                ProviderLifecycle.Starting))
            {
                return false;
            }

            runtime.Started = true;
            runtime.Lifecycle = ProviderLifecycle.Running;
        }

        _logger.Info(SafeLogEvents.ProviderStarted);
        return true;
    }

    private async ValueTask<ProtectionStatus> RunFreshQueryAsync(
        ChannelRuntime runtime,
        CancellationToken cancellationToken)
    {
        ChannelOperation? operation = null;
        lock (_sync)
        {
            if (_stopping
                || runtime.Provider is null
                || runtime.Lifecycle != ProviderLifecycle.Running
                || runtime.ActiveOperation is not null
                || runtime.Quarantined)
            {
                return _statusProvider.GetStatus();
            }

            operation = BeginOperationLocked(runtime);
        }

        return await QueryOperationAsync(runtime, operation, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<ProtectionStatus> VerifyOperationAsync(
        ChannelRuntime runtime,
        ChannelOperation operation,
        bool enableProtection,
        CancellationToken cancellationToken)
    {
        return await QueryOperationAsync(
            runtime,
            operation,
            cancellationToken,
            failureDetail: ProtectionProviderDetailCodes.VerificationFailed,
            verifyDeactivation: !enableProtection).ConfigureAwait(false);
    }

    private async ValueTask<ProtectionStatus> QueryOperationAsync(
        ChannelRuntime runtime,
        ChannelOperation operation,
        CancellationToken cancellationToken,
        string failureDetail = ProtectionProviderDetailCodes.QueryFailed,
        bool verifyDeactivation = false)
    {
        IProtectionChannelProvider provider = runtime.Provider!;
        lock (_sync)
        {
            if (!IsCurrentOperationLocked(runtime, operation))
            {
                return _statusProvider.GetStatus();
            }
        }

        ProviderCallResult<ProtectionChannelObservation> call = await InvokeProviderAsync(
            token => provider.QueryStatusAsync(token),
            _options.VerifyTimeout,
            cancellationToken).ConfigureAwait(false);

        if (call.Status == ProviderCallStatus.Canceled)
        {
            HandleCanceled(runtime, operation, call.PendingTask);
            cancellationToken.ThrowIfCancellationRequested();
            return _statusProvider.GetStatus();
        }

        if (call.Status == ProviderCallStatus.TimedOut)
        {
            HandleTimeout(runtime, operation, call.PendingTask);
            return _statusProvider.GetStatus();
        }

        if (call.Status == ProviderCallStatus.Faulted)
        {
            FailOperation(runtime, operation, failureDetail);
            return _statusProvider.GetStatus();
        }

        ProtectionChannelObservation? observation = call.Value;
        if (observation is null)
        {
            FailOperation(runtime, operation, failureDetail);
            return _statusProvider.GetStatus();
        }

        if (verifyDeactivation)
        {
            observation = ToDeactivationObservation(runtime.Channel, observation);
        }

        CommitObservation(runtime, operation, observation);
        return _statusProvider.GetStatus();
    }

    /// <summary>
    /// Contracts v1 has no "disabled" state. A confirmed user deactivation is AttentionRequired with
    /// a fixed detail; a route still reported as protected is Unknown, never Protected.
    /// </summary>
    private static ProtectionChannelObservation ToDeactivationObservation(
        MediaChannel channel,
        ProtectionChannelObservation observation)
    {
        if (observation.State is ProtectionState.Protected or ProtectionState.PartiallyProtected)
        {
            return ProtectionChannelObservation.Unknown(ProtectionProviderDetailCodes.DeactivationUnconfirmed);
        }

        return observation.Evidence.IsDeactivationConfirmed
            ? ProtectionChannelObservation.AttentionRequired(
                channel == MediaChannel.Audio
                    ? ProtectionProviderDetailCodes.AudioDisabledByUser
                    : ProtectionProviderDetailCodes.VideoDisabledByUser)
            : observation;
    }

    private ChannelOperation BeginOperationLocked(ChannelRuntime runtime, bool isRecheck = false)
    {
        runtime.ChannelEpoch++;
        var operation = new ChannelOperation(
            ++runtime.NextOperationId,
            runtime.ChannelEpoch,
            runtime.ConnectionGeneration);
        runtime.ActiveOperation = operation;
        if (!isRecheck)
        {
            UpdateStatusLocked(
                runtime.Channel,
                ProtectionChannelObservation.Unknown(ProtectionProviderDetailCodes.VerificationPending));
        }

        return operation;
    }

    private void HandleTimeout(
        ChannelRuntime runtime,
        ChannelOperation operation,
        Task? pendingTask)
    {
        bool changed = false;
        lock (_sync)
        {
            if (IsCurrentOperationLocked(runtime, operation))
            {
                operation.TimedOut = true;
                operation.UnderlyingTask = pendingTask;
                runtime.ActiveOperation = null;
                runtime.Quarantined = true;
                runtime.QuarantineOperation = operation;
                runtime.ChannelEpoch++;
                runtime.ConnectionGeneration++;
                UpdateStatusLocked(
                    runtime.Channel,
                    ProtectionChannelObservation.Unavailable(ProtectionProviderDetailCodes.OperationTimedOut));
                changed = true;
            }
        }

        if (changed)
        {
            _logger.Warning(SafeLogEvents.ProviderOperationTimedOut);
            _logger.Warning(SafeLogEvents.ProviderQuarantined);
        }
    }

    private void HandleCanceled(
        ChannelRuntime runtime,
        ChannelOperation operation,
        Task? pendingTask)
    {
        bool quarantined = false;
        lock (_sync)
        {
            if (IsCurrentOperationLocked(runtime, operation))
            {
                operation.Canceled = true;
                operation.UnderlyingTask = pendingTask;
                runtime.ActiveOperation = null;
                runtime.ChannelEpoch++;
                if (pendingTask is not null && !pendingTask.IsCompleted)
                {
                    runtime.Quarantined = true;
                    runtime.QuarantineOperation = operation;
                    runtime.ConnectionGeneration++;
                    quarantined = true;
                }

                UpdateStatusLocked(
                    runtime.Channel,
                    ProtectionChannelObservation.Unavailable(ProtectionProviderDetailCodes.OperationCanceled));
            }
        }

        _logger.Warning(SafeLogEvents.ProviderOperationCanceled);
        if (quarantined)
        {
            _logger.Warning(SafeLogEvents.ProviderQuarantined);
        }
    }

    private void FailOperation(
        ChannelRuntime runtime,
        ChannelOperation operation,
        string detail,
        string? cause = null)
    {
        bool changed = false;
        lock (_sync)
        {
            if (IsCurrentOperationLocked(runtime, operation))
            {
                runtime.ActiveOperation = null;
                runtime.ChannelEpoch++;
                UpdateStatusLocked(
                    runtime.Channel,
                    ProtectionChannelObservation.Create(
                        ProtectionState.Unavailable,
                        ProtectionConfirmation.Unconfirmed,
                        ProtectionVerificationEvidence.None,
                        cause is null ? [detail] : [detail, cause]));
                changed = true;
            }
        }

        if (changed)
        {
            _logger.Warning(SafeLogEvents.ProviderOperationFailed);
        }
    }

    private void CommitObservation(
        ChannelRuntime runtime,
        ChannelOperation operation,
        ProtectionChannelObservation observation)
    {
        bool committed = false;
        lock (_sync)
        {
            if (IsCurrentOperationLocked(runtime, operation))
            {
                runtime.ActiveOperation = null;
                // An unchanged recheck is not logged; it would otherwise fill the log every interval.
                committed = !HasSameStatus(runtime.Observation, observation);
                UpdateStatusLocked(runtime.Channel, observation);
            }
        }

        if (committed)
        {
            _logger.Info(SafeLogEvents.ProviderObservationCommitted);
        }
    }

    private void FailLifecycle(
        ChannelRuntime runtime,
        string detail,
        string reason,
        Exception? exception = null)
    {
        lock (_sync)
        {
            runtime.Lifecycle = ProviderLifecycle.Failed;
            runtime.Started = false;
            runtime.ActiveOperation = null;
            runtime.Quarantined = false;
            runtime.QuarantineOperation = null;
            runtime.ChannelEpoch++;
            UpdateStatusLocked(runtime.Channel, ProtectionChannelObservation.Unavailable(detail));
        }

        LogLifecycleFailure(reason, exception);
    }

    private bool IsLifecycleAttemptCurrentLocked(
        ChannelRuntime runtime,
        long connectionGeneration,
        ProviderLifecycle expectedLifecycle)
    {
        return !_stopping
            && !_disposed
            && runtime.ConnectionGeneration == connectionGeneration
            && runtime.Lifecycle == expectedLifecycle;
    }

    private bool TryFailLifecycleAttempt(
        ChannelRuntime runtime,
        long connectionGeneration,
        ProviderLifecycle expectedLifecycle,
        string detail,
        string reason,
        Exception? exception = null)
    {
        bool changed = false;
        lock (_sync)
        {
            if (IsLifecycleAttemptCurrentLocked(runtime, connectionGeneration, expectedLifecycle))
            {
                runtime.Lifecycle = ProviderLifecycle.Failed;
                runtime.Started = false;
                runtime.ActiveOperation = null;
                runtime.Quarantined = false;
                runtime.QuarantineOperation = null;
                runtime.ChannelEpoch++;
                UpdateStatusLocked(runtime.Channel, ProtectionChannelObservation.Unavailable(detail));
                changed = true;
            }
        }

        if (changed)
        {
            LogLifecycleFailure(reason, exception);
        }

        return changed;
    }

    private void LogLifecycleFailure(string reason, Exception? exception)
    {
        string eventCode = reason switch
        {
            "init" => SafeLogEvents.ProviderInitializationFailed,
            "start" => SafeLogEvents.ProviderStartFailed,
            "stop" => SafeLogEvents.ProviderStopFailed,
            _ => SafeLogEvents.ProviderOperationFailed,
        };
        _logger.Error(eventCode, exception);
    }

    private void AbandonActiveOperationLocked(ChannelRuntime runtime)
    {
        ChannelOperation? operation = runtime.ActiveOperation;
        if (operation is null)
        {
            return;
        }

        operation.Abandoned = true;
        if (operation.UnderlyingTask is not null)
        {
            ObserveFault(operation.UnderlyingTask);
        }

        runtime.ActiveOperation = null;
    }

    private bool IsCurrentOperationLocked(ChannelRuntime runtime, ChannelOperation operation)
    {
        return ReferenceEquals(runtime.ActiveOperation, operation)
            && !operation.Abandoned
            && !operation.TimedOut
            && !operation.Canceled
            && runtime.ChannelEpoch == operation.Epoch
            && runtime.ConnectionGeneration == operation.ConnectionGeneration;
    }

    private async Task<ProviderCallResult<T>> InvokeProviderAsync<T>(
        Func<CancellationToken, ValueTask<T>> action,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var timeoutCts = new CancellationTokenSource(timeout, _options.TimeProvider);
        CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCts.Token);

        Task<T> task = InvokeToTaskAsync(action, linkedCts.Token);
        Task timeoutTask = Task.Delay(Timeout.InfiniteTimeSpan, timeoutCts.Token);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration = cancellationToken.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(),
            canceled);

        Task completed = await Task.WhenAny(task, timeoutTask, canceled.Task).ConfigureAwait(false);
        if (ReferenceEquals(completed, task))
        {
            timeoutCts.Cancel();
            timeoutCts.Dispose();
            linkedCts.Dispose();
            return await ReadCompletedTaskAsync(task, cancellationToken).ConfigureAwait(false);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            timeoutCts.Cancel();
            if (!task.IsCompleted)
            {
                ObserveLateTaskWithDispose(task, timeoutCts, linkedCts);
            }
            else
            {
                _ = task.Exception;
                timeoutCts.Dispose();
                linkedCts.Dispose();
            }

            return ProviderCallResult<T>.Canceled(task);
        }

        timeoutCts.Cancel();
        if (!task.IsCompleted)
        {
            ObserveLateTaskWithDispose(task, timeoutCts, linkedCts);
        }
        else
        {
            _ = task.Exception;
            timeoutCts.Dispose();
            linkedCts.Dispose();
        }

        return ProviderCallResult<T>.TimedOut(task);
    }

    private async Task<ProviderCallResult<bool>> InvokeProviderStopAsync(
        IProtectionChannelProvider provider,
        CancellationToken cancellationToken)
    {
        ProviderCallResult<bool> call = await InvokeProviderAsync(
            async token =>
            {
                await provider.StopAsync(token).ConfigureAwait(false);
                return true;
            },
            _options.StopTimeout,
            cancellationToken).ConfigureAwait(false);
        return call;
    }

    private static async Task<T> InvokeToTaskAsync<T>(
        Func<CancellationToken, ValueTask<T>> action,
        CancellationToken cancellationToken)
    {
        return await action(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ProviderCallResult<T>> ReadCompletedTaskAsync<T>(
        Task<T> task,
        CancellationToken cancellationToken)
    {
        try
        {
            T value = await task.ConfigureAwait(false);
            return ProviderCallResult<T>.Completed(value);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ProviderCallResult<T>.Canceled(task);
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            return ProviderCallResult<T>.Faulted(ex);
        }
    }

    private static void ObserveLateTaskWithDispose(
        Task task,
        CancellationTokenSource timeoutCts,
        CancellationTokenSource linkedCts)
    {
        _ = task.ContinueWith(
            completed =>
            {
                _ = completed.Exception;
                timeoutCts.Dispose();
                linkedCts.Dispose();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void ObserveFault(Task task)
    {
        _ = task.ContinueWith(
            completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    private static bool IsFatal(Exception exception)
    {
        return exception is OutOfMemoryException
            or StackOverflowException
            or AccessViolationException
            or AppDomainUnloadedException;
    }

    private async Task StopCoreAsync()
    {
        List<IProtectionChannelProvider> providersToStop = new();

        lock (_sync)
        {
            foreach (ChannelRuntime runtime in _channels.Values)
            {
                runtime.ChannelEpoch++;
                runtime.ConnectionGeneration++;
                AbandonActiveOperationLocked(runtime);
                runtime.Quarantined = false;
                runtime.QuarantineOperation = null;
                runtime.Started = false;

                if (runtime.Provider is not null)
                {
                    runtime.Lifecycle = ProviderLifecycle.Stopping;
                    if (runtime.Initialized)
                    {
                        providersToStop.Add(runtime.Provider);
                    }

                    UpdateStatusLocked(
                        runtime.Channel,
                        ProtectionChannelObservation.Unavailable(ProtectionProviderDetailCodes.Stopped));
                }
            }
        }

        foreach (IProtectionChannelProvider provider in providersToStop)
        {
            ProviderCallResult<bool> stopCall = await InvokeProviderStopAsync(
                provider,
                CancellationToken.None).ConfigureAwait(false);
            if (stopCall.Status == ProviderCallStatus.Completed)
            {
                _logger.Info(SafeLogEvents.ProviderStopped);
            }
            else
            {
                _logger.Error(SafeLogEvents.ProviderStopFailed, stopCall.Exception);
            }
        }

        lock (_sync)
        {
            foreach (ChannelRuntime runtime in _channels.Values)
            {
                if (runtime.Provider is not null)
                {
                    runtime.Lifecycle = ProviderLifecycle.Stopped;
                }

                runtime.Initialized = false;
                runtime.Started = false;
            }
        }
    }

    private Task EnsureStopTaskUnderLock()
    {
        if (_stopTask is not null)
        {
            return _stopTask;
        }

        _stopping = true;
        _stopTask = Task.Run(StopCoreAsync);
        return _stopTask;
    }

    private async Task WaitForStopAsync(Task stopTask, CancellationToken cancellationToken)
    {
        try
        {
            if (cancellationToken.CanBeCanceled)
            {
                await stopTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await stopTask.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cleanup remains tracked and completes in the background.
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            _logger.Error(SafeLogEvents.ProviderStopFailed, ex);
        }
    }

    private async Task DisposeCoreAsync(Task stopTask)
    {
        try
        {
            await stopTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            _logger.Error(SafeLogEvents.ProviderStopFailed, ex);
        }

        foreach (IProtectionChannelProvider provider in _providers)
        {
            try
            {
                await provider.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (!IsFatal(ex))
            {
                _logger.Error(SafeLogEvents.ProviderDisposeFailed, ex);
            }
        }
    }

    private ChannelRuntime GetChannel(MediaChannel channel)
    {
        if (!_channels.TryGetValue(channel, out ChannelRuntime? runtime))
        {
            throw new ArgumentOutOfRangeException(nameof(channel));
        }

        return runtime;
    }

    private ChannelRuntime[] SnapshotChannels()
    {
        lock (_sync)
        {
            return _channels.Values.ToArray();
        }
    }

    private void UpdateStatusLocked(MediaChannel channel, ProtectionChannelObservation observation)
    {
        _channels[channel].Observation = observation;
        _statusProvider.UpdateChannel(channel, observation);
    }

    private void LogActionBlocked(ChannelRuntime runtime, string reason)
    {
        if (reason == "quarantined")
        {
            _logger.Warning(SafeLogEvents.ProviderActionBlockedQuarantined);
        }
        else if (reason == "busy")
        {
            _logger.Warning(SafeLogEvents.ProviderActionBlockedBusy);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task disposeTask;
        lock (_sync)
        {
            _disposed = true;
            Task stopTask = EnsureStopTaskUnderLock();
            disposeTask = _disposeTask ??= Task.Run(() => DisposeCoreAsync(stopTask));
        }

        await disposeTask.ConfigureAwait(false);
    }

    public void Dispose()
    {
        try
        {
            DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            System.Diagnostics.Debug.WriteLine(
                $"KeyShield provider coordinator dispose failed: {ex.GetType().Name}");
        }
    }

    private enum ProviderLifecycle
    {
        NotConfigured,
        NotStarted,
        Initializing,
        Initialized,
        Starting,
        Running,
        Reinitializing,
        Failed,
        Stopping,
        Stopped,
    }

    private enum ProviderCallStatus
    {
        Completed,
        Faulted,
        TimedOut,
        Canceled,
    }

    private sealed class ChannelRuntime
    {
        public ChannelRuntime(MediaChannel channel, IProtectionChannelProvider? provider)
        {
            Channel = channel;
            Provider = provider;
            Lifecycle = provider is null
                ? ProviderLifecycle.NotConfigured
                : ProviderLifecycle.NotStarted;
        }

        public MediaChannel Channel { get; }

        public IProtectionChannelProvider? Provider { get; }

        public ProviderLifecycle Lifecycle { get; set; }

        public bool Initialized { get; set; }

        public bool Started { get; set; }

        public long ChannelEpoch { get; set; }

        public long ConnectionGeneration { get; set; }

        public long NextOperationId { get; set; }

        public ChannelOperation? ActiveOperation { get; set; }

        public bool Quarantined { get; set; }

        public ChannelOperation? QuarantineOperation { get; set; }

        public bool ReinitializationInProgress { get; set; }

        public ProtectionChannelObservation? Observation { get; set; }

        /// <summary>The last command was an enable and the provider accepted it. Not proof of protection.</summary>
        public bool EnableAcknowledged { get; set; }

        public Task? RecheckTask { get; set; }

        /// <summary>Holds at most one request; further ones are covered by the same recheck.</summary>
        public Channel<bool> RecheckRequests { get; } = System.Threading.Channels.Channel.CreateBounded<bool>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

        public int PendingCommands { get; set; }
    }

    private sealed class ChannelOperation
    {
        public ChannelOperation(
            long operationId,
            long epoch,
            long connectionGeneration)
        {
            OperationId = operationId;
            Epoch = epoch;
            ConnectionGeneration = connectionGeneration;
        }

        public long OperationId { get; }

        public long Epoch { get; }

        public long ConnectionGeneration { get; }

        public bool TimedOut { get; set; }

        public bool Canceled { get; set; }

        public bool Abandoned { get; set; }

        public Task? UnderlyingTask { get; set; }
    }

    private sealed record ProviderCallResult<T>(
        ProviderCallStatus Status,
        T? Value,
        Task<T>? PendingTask,
        Exception? Exception)
    {
        public static ProviderCallResult<T> Completed(T value)
        {
            return new ProviderCallResult<T>(ProviderCallStatus.Completed, value, null, null);
        }

        public static ProviderCallResult<T> Faulted(Exception exception)
        {
            return new ProviderCallResult<T>(ProviderCallStatus.Faulted, default, null, exception);
        }

        public static ProviderCallResult<T> TimedOut(Task<T> task)
        {
            return new ProviderCallResult<T>(ProviderCallStatus.TimedOut, default, task, null);
        }

        public static ProviderCallResult<T> Canceled(Task<T> task)
        {
            return new ProviderCallResult<T>(ProviderCallStatus.Canceled, default, task, null);
        }
    }
}
