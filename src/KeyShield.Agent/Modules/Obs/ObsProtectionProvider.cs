using System.ComponentModel;
using System.Diagnostics;
using KeyShield.Agent.Providers;
using KeyShield.Contracts.Policy;
using KeyShield.Contracts.Protection;

namespace KeyShield.Agent.Modules.Obs;

/// <summary>
/// Connection, time limits and failure handling shared by the OBS providers. Each provider has its
/// own connection, so a problem in one channel never delays the other.
/// </summary>
public abstract class ObsProtectionProvider : IProtectionChannelProvider
{
    /// <summary>An allowlisted target must use this value and the media path of the provider.</summary>
    public const string TargetApplicationId = "obs-studio";

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(500);

    // Finish before the coordinator's own limit; exceeding that would quarantine the channel.
    private static readonly TimeSpan BudgetReserve = TimeSpan.FromMilliseconds(200);

    private readonly ObsSettingsStore _settings;
    private readonly IObsCredentialStore _credentials;
    private readonly string _mediaPath;
    private readonly string _notConfiguredDetail;
    private readonly ObsChanges _watchedChanges;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ProtectionProviderContext? _context;
    private TimeSpan _applyBudget;
    private TimeSpan _queryBudget;
    private ObsWebSocketClient? _client;
    private int _settingsRevision;
    private bool _running;
    private volatile bool _unreachable;

    protected ObsProtectionProvider(
        ObsSettingsStore settings,
        IObsCredentialStore credentials,
        string mediaPath,
        string notConfiguredDetail,
        ObsChanges watchedChanges)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(credentials);
        _settings = settings;
        _credentials = credentials;
        _mediaPath = mediaPath;
        _notConfiguredDetail = notConfiguredDetail;
        _watchedChanges = watchedChanges;
    }

    public abstract MediaChannel Channel { get; }

    public abstract string ProviderId { get; }

    /// <summary>OBS is closed, still starting, or was closed since the last operation.</summary>
    public bool IsReachabilityUnknown => _unreachable || _client is { IsConnected: false };

    private bool CanReuseConnection =>
        _client is { IsConnected: true } && _settingsRevision == _settings.Revision;

    public ValueTask<ProtectionProviderInitResult> InitializeAsync(
        ProtectionProviderContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _applyBudget = context.ApplyTimeout - BudgetReserve;
        _queryBudget = context.VerifyTimeout - BudgetReserve;
        return ValueTask.FromResult(ProtectionProviderInitResult.Success);
    }

    public ValueTask StartAsync(CancellationToken cancellationToken)
    {
        // OBS may not be running yet. Each operation connects when needed.
        _running = true;
        return ValueTask.CompletedTask;
    }

    public ValueTask<ProtectionChannelObservation> QueryStatusAsync(CancellationToken cancellationToken)
    {
        return RunAsync(_queryBudget, QueryAsync, ProtectionChannelObservation.Unavailable, cancellationToken);
    }

    public ValueTask<ProtectionApplyResult> ApplyAsync(
        ProtectionApplyRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Target.ApplicationId != TargetApplicationId || request.Target.MediaPath != _mediaPath)
        {
            return ValueTask.FromResult(ProtectionApplyResult.Rejected(ObsDetailCodes.TargetUnsupported));
        }

        return RunAsync(
            _applyBudget,
            (client, budget, token) => request.EnableProtection
                ? EnableAsync(client, budget, token)
                : DisableAsync(client, token),
            ProtectionApplyResult.Unavailable,
            cancellationToken);
    }

    /// <summary>Leaves OBS as it is, so stopping KeyShield never exposes the camera or microphone.</summary>
    public async ValueTask StopAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _running = false;
            await DisconnectAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public ValueTask DisposeAsync() => StopAsync(CancellationToken.None);

    /// <summary>Reads the settings of this provider. Returns false when the user has not set it up.</summary>
    protected abstract bool TryUseSettings(ObsSettings settings);

    protected abstract Task<ProtectionChannelObservation> QueryAsync(
        ObsWebSocketClient client,
        Budget budget,
        CancellationToken token);

    protected abstract Task<ProtectionApplyResult> EnableAsync(
        ObsWebSocketClient client,
        Budget budget,
        CancellationToken token);

    protected abstract Task<ProtectionApplyResult> DisableAsync(ObsWebSocketClient client, CancellationToken token);

    /// <summary>OBS answered that this route is currently not protected.</summary>
    protected static ProtectionChannelObservation Inactive(string detail)
    {
        return ProtectionChannelObservation.Create(
            ProtectionState.AttentionRequired,
            ProtectionConfirmation.Unconfirmed,
            new ProtectionVerificationEvidence(
                targetExists: true,
                routeActive: false,
                postApplyQueryMatched: true),
            [detail]);
    }

    /// <summary>Runs one operation within its budget and turns every expected failure into a fixed detail.</summary>
    private async ValueTask<T> RunAsync<T>(
        TimeSpan limit,
        Func<ObsWebSocketClient, Budget, CancellationToken, Task<T>> operation,
        Func<string, T> fail,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_running)
            {
                return fail(ProtectionProviderDetailCodes.Stopped);
            }

            _unreachable = false;
            var budget = new Budget(limit);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(limit);
            try
            {
                bool reused = CanReuseConnection;
                try
                {
                    ObsWebSocketClient client = await ConnectAsync(limit, timeout.Token).ConfigureAwait(false);
                    return await operation(client, budget, timeout.Token).ConfigureAwait(false);
                }
                catch (ObsClientException ex) when (reused && ex.Failure == ObsFailure.Disconnected)
                {
                    // OBS was restarted since the last operation. Every operation is safe to repeat.
                    ObsWebSocketClient client = await ConnectAsync(limit, timeout.Token).ConfigureAwait(false);
                    return await operation(client, budget, timeout.Token).ConfigureAwait(false);
                }
            }
            catch (ObsSetupException ex)
            {
                return fail(ex.Detail);
            }
            catch (ObsClientException ex)
            {
                // Not after a refused password: OBS would announce every further attempt.
                _unreachable = ex.Failure is ObsFailure.ConnectFailed or ObsFailure.Disconnected
                    or ObsFailure.NotReady or ObsFailure.TimedOut;
                return fail(ObsDetailCodes.FromFailure(ex.Failure));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _unreachable = true;
                return fail(ObsDetailCodes.TimedOut);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ObsWebSocketClient> ConnectAsync(TimeSpan requestTimeout, CancellationToken token)
    {
        if (CanReuseConnection)
        {
            return _client!;
        }

        await DisconnectAsync().ConfigureAwait(false);
        _settingsRevision = _settings.Revision;
        ObsSettings settings = _settings.TryLoad(out ObsSettings? loaded) switch
        {
            ObsSettingsStatus.Loaded => loaded!,
            ObsSettingsStatus.Missing =>
                throw new ObsSetupException(_notConfiguredDetail),
            _ => throw new ObsSetupException(ObsDetailCodes.SettingsInvalid),
        };
        if (!TryUseSettings(settings))
        {
            throw new ObsSetupException(_notConfiguredDetail);
        }

        string? password;
        try
        {
            password = _credentials.ReadPassword();
        }
        catch (Win32Exception ex)
        {
            throw new ObsSetupException(ObsDetailCodes.CredentialStoreFailed, ex);
        }

        if (string.IsNullOrEmpty(password))
        {
            throw new ObsSetupException(ObsDetailCodes.PasswordMissing);
        }

        _client = await ObsWebSocketClient
            .ConnectAsync(
                settings.Port,
                password,
                ConnectTimeout,
                requestTimeout,
                token,
                // Only a hint: the recheck asks OBS again before the status changes.
                _ => _context?.RequestRecheck(),
                _watchedChanges)
            .ConfigureAwait(false);
        return _client;
    }

    private async Task DisconnectAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
            _client = null;
        }
    }

    protected sealed class Budget(TimeSpan limit)
    {
        private readonly long _started = Stopwatch.GetTimestamp();

        public TimeSpan Remaining => limit - Stopwatch.GetElapsedTime(_started);
    }
}
