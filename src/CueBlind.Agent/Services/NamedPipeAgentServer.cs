using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using CueBlind.Agent.Logging;
using CueBlind.Agent.Modules.Obs;
using CueBlind.Agent.Providers;
using CueBlind.Contracts.Ipc;
using CueBlind.Contracts.Policy;
using CueBlind.Contracts.Protection;
using CueBlind.Transport;
using Microsoft.Win32.SafeHandles;

namespace CueBlind.Agent.Services;

public sealed class NamedPipeAgentServer : IDisposable, IAsyncDisposable
{
    public const int MaxConcurrentConnections = 4;

    private readonly IPolicyExecutionService _policyService;
    private readonly ProtectionControl? _control;
    private readonly ISafeAgentLogger _logger;
    private readonly string _pipeName;
    private readonly SecurityIdentifier _currentUserSid;
    private readonly int _currentSessionId;
    private readonly CancellationTokenSource _stopCts = new();
    private readonly SemaphoreSlim _connectionSlots = new(MaxConcurrentConnections, MaxConcurrentConnections);
    private readonly object _stateLock = new();
    private readonly Dictionary<int, NamedPipeServerStream> _activeStreams = new();
    private readonly List<Task> _connectionTasks = new();

    private Task? _acceptLoop;
    private Task? _stopTask;
    private NamedPipeServerStream? _pendingServer;
    private int _nextConnectionId;
    private bool _started;
    private bool _disposed;
    private bool _resourcesDisposed;

    public NamedPipeAgentServer(IPolicyExecutionService policyService, ISafeAgentLogger logger)
        : this(policyService, logger, control: null, ResolveCurrentPipeName())
    {
    }

    public NamedPipeAgentServer(
        IPolicyExecutionService policyService,
        ISafeAgentLogger logger,
        ProtectionControl control)
        : this(policyService, logger, control, ResolveCurrentPipeName())
    {
    }

    public NamedPipeAgentServer(
        IPolicyExecutionService policyService,
        ISafeAgentLogger logger,
        string pipeName)
        : this(policyService, logger, control: null, pipeName)
    {
    }

    public NamedPipeAgentServer(
        IPolicyExecutionService policyService,
        ISafeAgentLogger logger,
        ProtectionProviderCoordinator coordinator,
        string pipeName)
        : this(policyService, logger, new ProtectionControl(policyService, coordinator, logger), pipeName)
    {
    }

    public NamedPipeAgentServer(
        IPolicyExecutionService policyService,
        ISafeAgentLogger logger,
        ProtectionControl? control,
        string pipeName)
    {
        ArgumentNullException.ThrowIfNull(policyService);
        ArgumentNullException.ThrowIfNull(logger);
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            throw new ArgumentException("Pipe name is required.", nameof(pipeName));
        }

        _policyService = policyService;
        _control = control;
        _logger = logger;
        _pipeName = pipeName;
        _currentUserSid = GetCurrentUserSid();
        using Process currentProcess = Process.GetCurrentProcess();
        _currentSessionId = currentProcess.SessionId;
    }

    public string PipeName => _pipeName;

    /// <summary>Only tests change it.</summary>
    public string MinExtensionVersion { get; init; } = ProtocolConstants.MinExtensionVersion;

    /// <summary>Learns from every request which browser the extension runs in.</summary>
    public BrowserConnections? Browsers { get; init; }

    public static string ResolveCurrentPipeName()
    {
        SecurityIdentifier sid = GetCurrentUserSid();
        int sessionId = Process.GetCurrentProcess().SessionId;
        return BuildPipeName(sid.Value, sessionId, ProtocolConstants.CurrentSchemaVersion);
    }

    public static string BuildPipeName(string userSid, int sessionId, int schemaVersion)
    {
        if (string.IsNullOrWhiteSpace(userSid))
        {
            throw new ArgumentException("User SID is required.", nameof(userSid));
        }

        _ = new SecurityIdentifier(userSid);
        if (sessionId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sessionId), sessionId, "Session ID cannot be negative.");
        }

        if (schemaVersion < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(schemaVersion), schemaVersion, "Schema version must be positive.");
        }

        return $"CueBlind.Agent.{userSid}.s{sessionId}.v{schemaVersion}";
    }

    public static PipeSecurity CreatePipeSecurityForUser(SecurityIdentifier userSid)
    {
        ArgumentNullException.ThrowIfNull(userSid);
        var security = new PipeSecurity();
        security.SetOwner(userSid);
        security.AddAccessRule(new PipeAccessRule(
            userSid,
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
            AccessControlType.Allow));
        return security;
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_started)
        {
            throw new InvalidOperationException("Named Pipe agent server is already started.");
        }

        NamedPipeServerStream initial;
        try
        {
            initial = CreateServerStream(useFirstPipeInstance: true);
        }
        catch (Exception ex)
        {
            _logger.Error(SafeLogEvents.PipeServerStartFailed, ex);
            throw;
        }

        _pendingServer = initial;
        _started = true;
        _logger.Info(SafeLogEvents.PipeServerStarted);
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_stopCts.Token));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task stopTask;
        lock (_stateLock)
        {
            if (!_started)
            {
                return Task.CompletedTask;
            }

            stopTask = EnsureStopTaskUnderLock();
        }

        return WaitForStopAsync(stopTask, cancellationToken);
    }

    /// <summary>Must be called while holding <see cref="_stateLock"/>.</summary>
    private Task EnsureStopTaskUnderLock()
    {
        return _stopTask ??= Task.Run(StopCoreAsync);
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
            // StopCoreAsync remains tracked and releases shared resources only after every task stops.
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"CueBlind pipe shutdown wait failed: {ex.GetType().Name}");
        }
    }

    private async Task StopCoreAsync()
    {
        try
        {
            _stopCts.Cancel();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"CueBlind pipe shutdown cancel failed: {ex.GetType().Name}");
        }

        try
        {
            await ClosePendingServerAsync().ConfigureAwait(false);
            await CloseActiveServersAsync().ConfigureAwait(false);
            await WaitForAcceptLoopAsync().ConfigureAwait(false);
            // Connections accepted just before cancellation are active now; close them before waiting.
            await CloseActiveServersAsync().ConfigureAwait(false);
            await WaitForConnectionTasksAsync().ConfigureAwait(false);
            _logger.Info(SafeLogEvents.PipeServerStopped);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"CueBlind pipe shutdown failed: {ex.GetType().Name}");
        }
        finally
        {
            // Cleanup steps may have failed unexpectedly; still wait for the accept loop and connection
            // tasks as far as possible before releasing shared CTS/semaphore resources.
            try
            {
                await WaitForAcceptLoopAsync().ConfigureAwait(false);
                await CloseActiveServersAsync().ConfigureAwait(false);
                await WaitForConnectionTasksAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"CueBlind pipe shutdown cleanup failed: {ex.GetType().Name}");
            }
            finally
            {
                DisposeSharedResources();
            }
        }
    }

    private async Task ClosePendingServerAsync()
    {
        NamedPipeServerStream? pending;
        lock (_stateLock)
        {
            pending = _pendingServer;
            _pendingServer = null;
        }

        if (pending is not null)
        {
            await DisposeServerStreamAsync(pending).ConfigureAwait(false);
        }
    }

    private async Task CloseActiveServersAsync()
    {
        NamedPipeServerStream[] active;
        lock (_stateLock)
        {
            active = _activeStreams.Values.ToArray();
        }

        foreach (NamedPipeServerStream stream in active)
        {
            await DisposeServerStreamAsync(stream).ConfigureAwait(false);
        }
    }

    private async Task WaitForAcceptLoopAsync()
    {
        Task? acceptLoop = _acceptLoop;
        if (acceptLoop is not null)
        {
            await ObserveCompletionAsync(acceptLoop).ConfigureAwait(false);
        }
    }

    private async Task WaitForConnectionTasksAsync()
    {
        Task[] connectionTasks;
        lock (_stateLock)
        {
            connectionTasks = _connectionTasks.ToArray();
        }

        if (connectionTasks.Length > 0)
        {
            await ObserveCompletionAsync(Task.WhenAll(connectionTasks)).ConfigureAwait(false);
        }
    }

    private async Task ObserveCompletionAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            try
            {
                _logger.Error(SafeLogEvents.PipeConnectionFailed, ex);
            }
            catch (Exception logEx)
            {
                Debug.WriteLine($"CueBlind pipe diagnostic failed: {logEx.GetType().Name}");
            }
        }
    }

    private void DisposeSharedResources()
    {
        lock (_stateLock)
        {
            if (_resourcesDisposed)
            {
                return;
            }

            _resourcesDisposed = true;
            _stopCts.Dispose();
            _connectionSlots.Dispose();
        }
    }

    public void Dispose()
    {
        Task? stopTask;
        lock (_stateLock)
        {
            _disposed = true;
            stopTask = _started ? EnsureStopTaskUnderLock() : null;
        }

        if (stopTask is not null)
        {
            try
            {
                stopTask.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"CueBlind pipe shutdown wait failed: {ex.GetType().Name}");
            }
        }

        DisposeSharedResources();
    }

    public async ValueTask DisposeAsync()
    {
        Task? stopTask;
        lock (_stateLock)
        {
            _disposed = true;
            stopTask = _started ? EnsureStopTaskUnderLock() : null;
        }

        if (stopTask is not null)
        {
            try
            {
                await stopTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"CueBlind pipe shutdown wait failed: {ex.GetType().Name}");
            }
        }

        DisposeSharedResources();
    }

    private NamedPipeServerStream CreateServerStream(bool useFirstPipeInstance)
    {
        // The explicit current-user-SID ACL and PIPE_REJECT_REMOTE_CLIENTS are applied by the factory;
        // client SID/session checks in IsClientCurrentUser provide defense in depth.
        return WindowsNamedPipeServerFactory.Create(
            _pipeName,
            MaxConcurrentConnections,
            useFirstPipeInstance,
            CreatePipeSecurityForUser(_currentUserSid));
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        NamedPipeServerStream? pending = _pendingServer;
        _pendingServer = null;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await _connectionSlots.WaitAsync(cancellationToken);

                NamedPipeServerStream server;
                try
                {
                    server = pending ?? CreateServerStream(useFirstPipeInstance: false);
                    pending = null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _connectionSlots.Release();
                    _logger.Error(SafeLogEvents.PipeConnectionFailed, ex);
                    await Task.Delay(100, cancellationToken);
                    continue;
                }

                try
                {
                    await server.WaitForConnectionAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    _connectionSlots.Release();
                    await DisposeServerStreamAsync(server);
                    return;
                }
                catch (Exception ex)
                {
                    _connectionSlots.Release();
                    await DisposeServerStreamAsync(server);
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    _logger.Error(SafeLogEvents.PipeConnectionFailed, ex);
                    continue;
                }

                int connectionId;
                lock (_stateLock)
                {
                    connectionId = ++_nextConnectionId;
                    _activeStreams[connectionId] = server;
                }

                Task connectionTask = HandleConnectionAsync(connectionId, server, cancellationToken);
                lock (_stateLock)
                {
                    _connectionTasks.Add(connectionTask);
                }

                _ = connectionTask.ContinueWith(
                    completed =>
                    {
                        if (completed.IsFaulted)
                        {
                            // Observe faults even when the task is removed before shutdown awaits it.
                            _ = completed.Exception;
                        }

                        lock (_stateLock)
                        {
                            _connectionTasks.Remove(completed);
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            if (pending is not null)
            {
                await DisposeServerStreamAsync(pending);
            }
        }
    }

    private async Task HandleConnectionAsync(
        int connectionId,
        NamedPipeServerStream pipe,
        CancellationToken cancellationToken)
    {
        try
        {
            bool clientVerified = false;
            uint clientProcessId = 0;
            while (!cancellationToken.IsCancellationRequested)
            {
                byte[]? payload;
                try
                {
                    payload = await TransportFraming.ReadFrameAsync(pipe, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (EndOfStreamException)
                {
                    return;
                }
                catch (IOException)
                {
                    return;
                }
                catch (InvalidDataException)
                {
                    _logger.Warning(SafeLogEvents.PipeRequestInvalidFrame);
                    return;
                }

                if (payload is null)
                {
                    return;
                }

                if (!clientVerified)
                {
                    if (!IsClientCurrentUser(pipe, out clientProcessId))
                    {
                        _logger.Warning(SafeLogEvents.PipeClientRejected);
                        return;
                    }

                    clientVerified = true;
                }

                ProtocolParseResult parseResult = ProtocolCodec.Parse(payload);
                ProtocolMessage response;
                if (!parseResult.IsSuccess)
                {
                    _logger.Warning(SafeLogEvents.PipeRequestProtocolParseFailed);
                    response = parseResult.Error!.ToMessage();
                }
                else
                {
                    Browsers?.Report(clientProcessId, parseResult.Message!.Extension);
                    try
                    {
                        response = await HandleMessageAsync(parseResult.Message!, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                }

                try
                {
                    byte[] responseBytes = ProtocolCodec.Serialize(response);
                    await TransportFraming.WriteFrameAsync(pipe, responseBytes, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                _logger.Error(SafeLogEvents.PipeConnectionFailed, ex);
            }
        }
        finally
        {
            lock (_stateLock)
            {
                _activeStreams.Remove(connectionId);
            }

            await DisposeServerStreamAsync(pipe);
            _connectionSlots.Release();
        }
    }

    private async Task<ProtocolMessage> HandleMessageAsync(
        ProtocolMessage message,
        CancellationToken cancellationToken)
    {
        switch (message)
        {
            case SensitiveContextDetectedMessage detected:
            {
                SensitiveContextDetection detection = SensitiveContextDetection.Create(
                    detected.Origin,
                    detected.Signals);
                if (_control is not null)
                {
                    await _control.HandleDetectionAsync(detection).ConfigureAwait(false);
                }

                return CreateAnswer(detected, _policyService.Status);
            }

            case ProtectionSetMessage set:
                return await HandleProtectionSetAsync(set, cancellationToken).ConfigureAwait(false);

            // The monitor keeps this status current, so a query only reads it and never calls a provider.
            case ProtectionQueryMessage query:
                return CreateAnswer(query, _policyService.Status);

            default:
                _logger.Warning(SafeLogEvents.PipeRequestUnexpectedDirection);
                return ProtocolErrorMessage.Create(message.RequestId, ProtocolErrorCode.UnknownMessageType);
        }
    }

    private async Task<ProtocolMessage> HandleProtectionSetAsync(
        ProtectionSetMessage set,
        CancellationToken cancellationToken)
    {
        if (!_policyService.Policy.Allowlist.TryGet(set.Target, out ProtectionTarget? target)
            || target is null)
        {
            _logger.Warning(SafeLogEvents.PipeRequestTargetNotAllowlisted);
            return ProtocolErrorMessage.Create(set.RequestId, ProtocolErrorCode.InvalidSchema);
        }

        if (Enum.GetValues<MediaChannel>().Any(channel => channel != target.Channel && set.IsRequested(channel)))
        {
            _logger.Warning(SafeLogEvents.PipeRequestChannelMismatch);
            return ProtocolErrorMessage.Create(set.RequestId, ProtocolErrorCode.InvalidSchema);
        }

        if (set.Source != ProtectionSetSource.UserAction)
        {
            _logger.Warning(SafeLogEvents.PipeRequestSourceNotAllowed);
            return ProtocolErrorMessage.Create(set.RequestId, ProtocolErrorCode.InvalidSchema);
        }

        bool targetEnabled = set.IsRequested(target.Channel);
        if (_control is null)
        {
            _policyService.SetChannelSelection(target.Channel, targetEnabled);
            _logger.Warning(SafeLogEvents.PipeRequestCoordinatorUnavailable);
            return ProtectionStatusMessage.Create(
                set.RequestId!,
                ProtectionControl.CreateUnavailableStatus(ProtectionProviderDetailCodes.CoordinatorUnavailable));
        }

        return CreateAnswer(
            set,
            await _control.SetAsync(target, targetEnabled, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// The extension does not know what the user turned on. A provider that only looks at OBS reports the same for
    /// a channel that is off and for one that was lost, for example after a start, so the answer tells them apart.
    /// An extension that is too old is told so, but what it reports still counts: rather protect than refuse.
    /// </summary>
    private ProtectionStatusMessage CreateAnswer(ProtocolMessage request, ProtectionStatus status)
    {
        ProtectionPolicy policy = _policyService.Policy;
        MediaChannel[] off =
        [
            .. Enum.GetValues<MediaChannel>().Where(channel =>
                !policy.IsEnabled(channel) && status[channel].State == ProtectionState.AttentionRequired),
        ];
        IEnumerable<string> details = status.Details
            .Where(detail => !ObsDetailCodes.IsNormalWhileOff(detail)
                || ObsDetailCodes.Split(detail).Channel is not { } channel
                || !off.Contains(channel))
            .Concat(off.Select(ProtectionProviderDetailCodes.DisabledByUser))
            .Concat(ExtensionCompatibility.IsOutdated(request.Extension?.Version, MinExtensionVersion)
                ? [ExtensionCompatibility.UpdateRequired]
                : [])
            .Distinct(StringComparer.Ordinal);
        return ProtectionStatusMessage.Create(
            request.RequestId!,
            ProtectionStatus.Create(status.Camera, status.Screen, status.Audio, details));
    }

    private bool IsClientCurrentUser(NamedPipeServerStream pipe, out uint clientProcessId)
    {
        clientProcessId = 0;
        try
        {
            string? userName = pipe.GetImpersonationUserName();
            if (string.IsNullOrWhiteSpace(userName))
            {
                return false;
            }

            var account = new NTAccount(userName);
            var sid = account.Translate(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (sid is null || !sid.Equals(_currentUserSid))
            {
                return false;
            }

            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out clientProcessId)
                || clientProcessId == 0
                || clientProcessId > int.MaxValue)
            {
                return false;
            }

            using Process clientProcess = Process.GetProcessById((int)clientProcessId);
            return clientProcess.SessionId == _currentSessionId;
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or InvalidOperationException
            or System.Security.SecurityException
            or IdentityNotMappedException
            or ArgumentException
            or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(
        SafePipeHandle pipe,
        out uint clientProcessId);

    private async Task DisposeServerStreamAsync(NamedPipeServerStream stream)
    {
        try
        {
            await stream.DisposeAsync();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"CueBlind pipe stream dispose failed: {ex.GetType().Name}");
        }
    }

    private static SecurityIdentifier GetCurrentUserSid()
    {
        WindowsIdentity identity = WindowsIdentity.GetCurrent();
        try
        {
            return identity.User
                ?? throw new InvalidOperationException("Current Windows user SID is unavailable.");
        }
        finally
        {
            identity.Dispose();
        }
    }
}
