using System.IO;
using System.Net.WebSockets;
using System.Text.Json;

namespace KeyShield.Agent.Modules.Obs;

/// <summary>Changes in OBS that a connection reports without a request.</summary>
public enum ObsChanges
{
    /// <summary>The program scene, its transition or the items of a scene.</summary>
    Program,

    /// <summary>Inputs that were added or removed and their mute state.</summary>
    Inputs,
}

/// <summary>
/// Authenticated obs-websocket v5 connection to OBS on this computer. Only the requests exposed as
/// methods can be sent; there is no way to send an arbitrary OBS request. Requests run one at a time.
/// After a timeout, cancellation or protocol error the outcome in OBS is unknown, so the connection
/// is closed and a new one is required. Messages are read continuously, so that a watched change or a
/// lost connection is noticed without a request.
/// </summary>
public sealed class ObsWebSocketClient : IAsyncDisposable
{
    public const int DefaultPort = 4455;

    private const string JsonSubProtocol = "obswebsocket.json";
    private const int SupportedRpcVersion = 1;
    private const int MaxMessageBytes = 1024 * 1024;

    private const int OpHello = 0;
    private const int OpIdentify = 1;
    private const int OpIdentified = 2;
    private const int OpEvent = 5;
    private const int OpRequest = 6;
    private const int OpRequestResponse = 7;

    private const int SubscribeNone = 0;
    private const int SubscribeScenes = 1 << 2;
    private const int SubscribeInputs = 1 << 3;
    private const int SubscribeTransitions = 1 << 4;
    private const int SubscribeSceneItems = 1 << 7;
    private const int SubscribeProgramChanges = SubscribeScenes | SubscribeTransitions | SubscribeSceneItems;

    private const int StatusSuccess = 100;
    private const int StatusNotReady = 207;
    private const int StatusResourceNotFound = 600;
    private const int StatusInvalidResourceState = 604;

    private const int CloseAuthenticationFailed = 4009;
    private const int CloseUnsupportedRpcVersion = 4010;

    private static readonly TimeSpan CloseTimeout = TimeSpan.FromMilliseconds(500);

    private readonly ClientWebSocket _socket;
    private readonly TimeSpan _requestTimeout;
    private readonly Action<string?>? _onChanged;
    private readonly ObsChanges _watchedChanges;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private TaskCompletionSource<JsonDocument>? _pendingResponse;
    private Task _reader = Task.CompletedTask;
    private volatile bool _faulted;
    private int _disposed;

    private ObsWebSocketClient(
        ClientWebSocket socket,
        TimeSpan requestTimeout,
        Action<string?>? onChanged,
        ObsChanges watchedChanges)
    {
        _socket = socket;
        _requestTimeout = requestTimeout;
        _onChanged = onChanged;
        _watchedChanges = watchedChanges;
    }

    public bool IsConnected => !_faulted && _socket.State == WebSocketState.Open;

    /// <summary>
    /// Connects to 127.0.0.1 and authenticates. Only the port is selectable, so the password proof
    /// cannot be sent to another computer. An OBS server without authentication is refused.
    /// </summary>
    /// <param name="connectTimeout">Limit for connecting and authenticating together.</param>
    /// <param name="requestTimeout">Limit for each later request.</param>
    /// <param name="onChanged">
    /// Called with the new program scene after a switch, and with null for every other watched change
    /// and when the connection ended. It runs on the reading loop and must return quickly.
    /// </param>
    /// <param name="watchedChanges">What <paramref name="onChanged"/> is called for.</param>
    public static async Task<ObsWebSocketClient> ConnectAsync(
        int port,
        string password,
        TimeSpan connectTimeout,
        TimeSpan requestTimeout,
        CancellationToken cancellationToken = default,
        Action<string?>? onChanged = null,
        ObsChanges watchedChanges = ObsChanges.Program)
    {
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port));
        }

        ArgumentException.ThrowIfNullOrEmpty(password);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(connectTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(requestTimeout, TimeSpan.Zero);

        var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol(JsonSubProtocol);
        // The system proxy must never see local OBS traffic.
        socket.Options.Proxy = null;
        var client = new ObsWebSocketClient(socket, requestTimeout, onChanged, watchedChanges);
        try
        {
            await client.RunAsync(
                connectTimeout,
                async token =>
                {
                    try
                    {
                        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (
                        ex is WebSocketException || !cancellationToken.IsCancellationRequested)
                    {
                        // Windows retries a refused local connection for about two seconds, so a
                        // timeout at this stage also means that nothing is listening.
                        throw new ObsClientException(ObsFailure.ConnectFailed, ex);
                    }

                    await client.IdentifyAsync(password, token).ConfigureAwait(false);
                    return true;
                },
                cancellationToken).ConfigureAwait(false);
            client._reader = Task.Run(client.ReadMessagesAsync, CancellationToken.None);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task<string> GetCurrentProgramSceneAsync(CancellationToken cancellationToken = default)
    {
        return RequestAsync(
            "GetCurrentProgramScene",
            writeData: null,
            data => GetRequiredString(data, "sceneName"),
            cancellationToken);
    }

    public Task<IReadOnlyList<string>> GetSceneNamesAsync(CancellationToken cancellationToken = default)
    {
        return RequestAsync<IReadOnlyList<string>>(
            "GetSceneList",
            writeData: null,
            data => GetRequired(data, "scenes", JsonValueKind.Array)
                .EnumerateArray()
                .Select(scene => GetRequiredString(scene, "sceneName"))
                .ToArray(),
            cancellationToken);
    }

    /// <summary>Items of a scene or, with <paramref name="isGroup"/>, of a group. Not recursive.</summary>
    public Task<IReadOnlyList<ObsSceneItem>> GetSceneItemsAsync(
        string sceneName,
        bool isGroup,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sceneName);
        return RequestAsync<IReadOnlyList<ObsSceneItem>>(
            isGroup ? "GetGroupSceneItemList" : "GetSceneItemList",
            ForScene(sceneName),
            data => GetRequired(data, "sceneItems", JsonValueKind.Array)
                .EnumerateArray()
                .Select(ReadSceneItem)
                .ToArray(),
            cancellationToken);
    }

    public Task<bool> GetStudioModeEnabledAsync(CancellationToken cancellationToken = default)
    {
        return RequestAsync(
            "GetStudioModeEnabled",
            writeData: null,
            data => GetRequiredBoolean(data, "studioModeEnabled"),
            cancellationToken);
    }

    /// <summary>True when the scene uses its own transition instead of the one selected in OBS.</summary>
    public Task<bool> HasTransitionOverrideAsync(string sceneName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sceneName);
        return RequestAsync(
            "GetSceneSceneTransitionOverride",
            ForScene(sceneName),
            data => data.GetProperty("transitionName").ValueKind switch
            {
                JsonValueKind.Null => false,
                JsonValueKind.String => true,
                _ => throw new ObsClientException(ObsFailure.ProtocolError),
            },
            cancellationToken);
    }

    /// <summary>
    /// Progress from 0.0 to 1.0 of the transition selected in OBS; 1.0 when it is not running. It
    /// does not describe a transition overridden for one scene.
    /// </summary>
    public Task<double> GetTransitionCursorAsync(CancellationToken cancellationToken = default)
    {
        return RequestAsync(
            "GetCurrentSceneTransitionCursor",
            writeData: null,
            data =>
            {
                double cursor = GetRequired(data, "transitionCursor", JsonValueKind.Number).GetDouble();
                return cursor is >= 0.0 and <= 1.0
                    ? cursor
                    : throw new ObsClientException(ObsFailure.ProtocolError);
            },
            cancellationToken);
    }

    /// <summary>
    /// Asks OBS to switch the program scene. Completion only means OBS accepted the request; it does
    /// not prove that the scene is active or that the transition has finished.
    /// </summary>
    public Task SetCurrentProgramSceneAsync(string sceneName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sceneName);
        return RequestAsync("SetCurrentProgramScene", ForScene(sceneName), _ => true, cancellationToken);
    }

    /// <summary>Asks OBS to show or hide an item of a scene or group. Completion does not prove the new state.</summary>
    public Task SetSceneItemEnabledAsync(
        string sceneName,
        int itemId,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sceneName);
        return RequestAsync(
            "SetSceneItemEnabled",
            writer =>
            {
                writer.WriteString("sceneName", sceneName);
                writer.WriteNumber("sceneItemId", itemId);
                writer.WriteBoolean("sceneItemEnabled", enabled);
            },
            _ => true,
            cancellationToken);
    }

    /// <summary>All inputs, including the audio devices of the OBS settings.</summary>
    public Task<IReadOnlyList<ObsInput>> GetInputsAsync(CancellationToken cancellationToken = default)
    {
        return RequestAsync<IReadOnlyList<ObsInput>>(
            "GetInputList",
            writeData: null,
            data => GetRequired(data, "inputs", JsonValueKind.Array)
                .EnumerateArray()
                .Select(input => new ObsInput(
                    GetRequiredString(input, "inputName"),
                    GetRequiredString(input, "unversionedInputKind")))
                .ToArray(),
            cancellationToken);
    }

    /// <summary>Whether the user mute of an input is on, or null when the input has no sound.</summary>
    public async Task<bool?> GetInputMuteAsync(string inputName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(inputName);
        try
        {
            return await RequestAsync(
                "GetInputMute",
                writer => writer.WriteString("inputName", inputName),
                data => GetRequiredBoolean(data, "inputMuted"),
                cancellationToken).ConfigureAwait(false);
        }
        catch (ObsClientException ex) when (ex.Failure == ObsFailure.InvalidResourceState)
        {
            return null;
        }
    }

    /// <summary>Asks OBS to mute or unmute an input. Completion does not prove the new state.</summary>
    public Task SetInputMuteAsync(string inputName, bool muted, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(inputName);
        return RequestAsync(
            "SetInputMute",
            writer =>
            {
                writer.WriteString("inputName", inputName);
                writer.WriteBoolean("inputMuted", muted);
            },
            _ => true,
            cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Close politely only when idle; disposing the socket aborts a request still in progress.
        bool idle = _gate.Wait(0);
        if (idle && IsConnected)
        {
            using var timeout = new CancellationTokenSource(CloseTimeout);
            try
            {
                // The reading loop receives the answer of OBS and ends.
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token)
                    .ConfigureAwait(false);
                await _reader.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (
                ex is WebSocketException or OperationCanceledException or IOException or InvalidOperationException)
            {
                // The connection is being discarded; the abort below releases it.
            }
        }

        _faulted = true;
        _socket.Dispose();
        await _reader.ConfigureAwait(false);
        if (idle)
        {
            // A request that was already waiting must fail instead of waiting forever.
            _gate.Release();
        }
    }

    private async Task IdentifyAsync(string password, CancellationToken cancellationToken)
    {
        string authentication;
        using (JsonDocument hello = await ReceiveAsync(cancellationToken).ConfigureAwait(false))
        {
            JsonElement data = GetData(hello, OpHello);
            if (GetRequiredInt(data, "rpcVersion") < SupportedRpcVersion)
            {
                throw new ObsClientException(ObsFailure.UnsupportedVersion);
            }

            if (!data.TryGetProperty("authentication", out JsonElement challenge))
            {
                throw new ObsClientException(ObsFailure.AuthenticationNotEnabled);
            }

            authentication = ObsAuthentication.CreateResponse(
                password,
                GetRequiredString(challenge, "salt"),
                GetRequiredString(challenge, "challenge"));
        }

        await SendAsync(
            OpIdentify,
            writer =>
            {
                writer.WriteNumber("rpcVersion", SupportedRpcVersion);
                writer.WriteString("authentication", authentication);
                writer.WriteNumber("eventSubscriptions", _onChanged is null
                    ? SubscribeNone
                    : _watchedChanges == ObsChanges.Inputs ? SubscribeInputs : SubscribeProgramChanges);
            },
            cancellationToken).ConfigureAwait(false);

        using JsonDocument identified = await ReceiveAsync(cancellationToken).ConfigureAwait(false);
        if (GetRequiredInt(GetData(identified, OpIdentified), "negotiatedRpcVersion") != SupportedRpcVersion)
        {
            throw new ObsClientException(ObsFailure.UnsupportedVersion);
        }
    }

    private async Task<T> RequestAsync<T>(
        string requestType,
        Action<Utf8JsonWriter>? writeData,
        Func<JsonElement, T> readResponse,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsConnected)
            {
                throw new ObsClientException(ObsFailure.Disconnected);
            }

            return await RunAsync(
                _requestTimeout,
                async token =>
                {
                    string requestId = Guid.NewGuid().ToString("N");
                    Task<JsonDocument> response = ExpectResponse();
                    await SendAsync(
                        OpRequest,
                        writer =>
                        {
                            writer.WriteString("requestType", requestType);
                            writer.WriteString("requestId", requestId);
                            if (writeData is not null)
                            {
                                writer.WriteStartObject("requestData");
                                writeData(writer);
                                writer.WriteEndObject();
                            }
                        },
                        token).ConfigureAwait(false);

                    using JsonDocument message = await response.WaitAsync(token).ConfigureAwait(false);
                    return ReadResponse(GetData(message, OpRequestResponse), requestType, requestId, readResponse);
                },
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static Action<Utf8JsonWriter> ForScene(string sceneName)
    {
        return writer => writer.WriteString("sceneName", sceneName);
    }

    private Task<JsonDocument> ExpectResponse()
    {
        lock (_sync)
        {
            if (_faulted)
            {
                throw new ObsClientException(ObsFailure.Disconnected);
            }

            _pendingResponse = new TaskCompletionSource<JsonDocument>(TaskCreationOptions.RunContinuationsAsynchronously);
            return _pendingResponse.Task;
        }
    }

    private TaskCompletionSource<JsonDocument>? TakePendingResponse()
    {
        TaskCompletionSource<JsonDocument>? pending = _pendingResponse;
        _pendingResponse = null;
        return pending;
    }

    /// <summary>Reads until the connection ends. Never throws; a waiting request receives the failure.</summary>
    private async Task ReadMessagesAsync()
    {
        try
        {
            while (true)
            {
                JsonDocument message = await ReceiveAsync(CancellationToken.None).ConfigureAwait(false);
                if (GetRequiredInt(message.RootElement, "op") == OpEvent)
                {
                    using (message)
                    {
                        HandleEvent(message);
                    }

                    continue;
                }

                TaskCompletionSource<JsonDocument>? pending;
                lock (_sync)
                {
                    pending = TakePendingResponse();
                }

                // An answer nobody asked for means that the connection is out of step.
                if (pending is null || !pending.TrySetResult(message))
                {
                    message.Dispose();
                    throw new ObsClientException(ObsFailure.ProtocolError);
                }
            }
        }
        catch (Exception ex)
        {
            TaskCompletionSource<JsonDocument>? pending;
            lock (_sync)
            {
                _faulted = true;
                pending = TakePendingResponse();
            }

            _socket.Abort();
            if (pending is not null)
            {
                pending.TrySetException(ex);
                // The request may already have given up because of its own time limit.
                _ = pending.Task.Exception;
            }

            if (Volatile.Read(ref _disposed) == 0)
            {
                _onChanged?.Invoke(null);
            }
        }
    }

    private void HandleEvent(JsonDocument message)
    {
        JsonElement data = GetData(message, OpEvent);
        switch (GetRequiredString(data, "eventType"))
        {
            case "SceneTransitionStarted":
                // OBS reports the changed scene only after the transition, when the new scene has
                // already been visible for its whole duration.
                _onChanged?.Invoke(null);
                return;
            case "SceneItemCreated":
            case "SceneItemRemoved":
            case "SceneItemEnableStateChanged":
            case "InputCreated":
            case "InputRemoved":
            case "InputMuteStateChanged":
                _onChanged?.Invoke(null);
                return;
            case "CurrentProgramSceneChanged":
                break;
            default:
                return;
        }

        string? scene = data.TryGetProperty("eventData", out JsonElement eventData)
            && eventData.ValueKind == JsonValueKind.Object
            && eventData.TryGetProperty("sceneName", out JsonElement name)
            && name.ValueKind == JsonValueKind.String
                ? name.GetString()
                : null;
        _onChanged?.Invoke(scene);
    }

    private static ObsSceneItem ReadSceneItem(JsonElement item)
    {
        bool isScene = GetRequiredString(item, "sourceType") == "OBS_SOURCE_TYPE_SCENE";
        return new ObsSceneItem(
            GetRequiredString(item, "sourceName"),
            isScene ? null : GetRequiredString(item, "inputKind"),
            isScene && GetRequiredBoolean(item, "isGroup"),
            GetRequiredBoolean(item, "sceneItemEnabled"),
            GetRequiredInt(item, "sceneItemId"));
    }

    private static T ReadResponse<T>(
        JsonElement data,
        string requestType,
        string requestId,
        Func<JsonElement, T> readResponse)
    {
        if (GetRequiredString(data, "requestId") != requestId
            || GetRequiredString(data, "requestType") != requestType)
        {
            throw new ObsClientException(ObsFailure.ProtocolError);
        }

        JsonElement status = GetRequired(data, "requestStatus", JsonValueKind.Object);
        int code = GetRequiredInt(status, "code");
        bool succeeded = GetRequiredBoolean(status, "result");
        if (succeeded != (code == StatusSuccess))
        {
            throw new ObsClientException(ObsFailure.ProtocolError);
        }

        if (!succeeded)
        {
            throw new ObsClientException(code switch
            {
                StatusNotReady => ObsFailure.NotReady,
                StatusResourceNotFound => ObsFailure.ResourceNotFound,
                StatusInvalidResourceState => ObsFailure.InvalidResourceState,
                _ => ObsFailure.RequestRejected,
            });
        }

        data.TryGetProperty("responseData", out JsonElement responseData);
        return readResponse(responseData);
    }

    /// <summary>Applies the timeout and maps every failure to a fixed category.</summary>
    private async Task<T> RunAsync<T>(
        TimeSpan limit,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        try
        {
            return await operation(timeout.Token).ConfigureAwait(false);
        }
        catch (ObsClientException ex) when (
            ex.Failure is ObsFailure.NotReady or ObsFailure.ResourceNotFound
                or ObsFailure.InvalidResourceState or ObsFailure.RequestRejected)
        {
            // OBS answered normally, so the connection is still in step.
            throw;
        }
        catch (Exception ex)
        {
            _faulted = true;
            _socket.Abort();
            cancellationToken.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested && ex is not ObsClientException)
            {
                throw new ObsClientException(ObsFailure.TimedOut, ex);
            }

            throw ex switch
            {
                ObsClientException obs => obs,
                // Neither the caller nor the time limit canceled: the reading loop aborted the socket.
                WebSocketException or IOException or ObjectDisposedException or OperationCanceledException =>
                    new ObsClientException(ObsFailure.Disconnected, ex),
                // JsonElement reports wrong value kinds and invalid text as InvalidOperationException.
                JsonException or InvalidOperationException or FormatException or KeyNotFoundException =>
                    new ObsClientException(ObsFailure.ProtocolError, ex),
                _ => ex,
            };
        }
    }

    private async Task SendAsync(int op, Action<Utf8JsonWriter> writeData, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("op", op);
            writer.WriteStartObject("d");
            writeData(writer);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        await _socket.SendAsync(
            buffer.GetBuffer().AsMemory(0, (int)buffer.Length),
            WebSocketMessageType.Text,
            endOfMessage: true,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonDocument> ReceiveAsync(CancellationToken cancellationToken)
    {
        using var message = new MemoryStream();
        byte[] chunk = new byte[4096];
        while (true)
        {
            ValueWebSocketReceiveResult result =
                await _socket.ReceiveAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                throw new ObsClientException((int?)_socket.CloseStatus switch
                {
                    CloseAuthenticationFailed => ObsFailure.AuthenticationFailed,
                    CloseUnsupportedRpcVersion => ObsFailure.UnsupportedVersion,
                    _ => ObsFailure.Disconnected,
                });
            }

            if (result.MessageType != WebSocketMessageType.Text
                || message.Length + result.Count > MaxMessageBytes)
            {
                throw new ObsClientException(ObsFailure.ProtocolError);
            }

            message.Write(chunk, 0, result.Count);
            if (result.EndOfMessage)
            {
                return JsonDocument.Parse(message.ToArray());
            }
        }
    }

    private static JsonElement GetData(JsonDocument message, int expectedOp)
    {
        if (GetRequiredInt(message.RootElement, "op") != expectedOp)
        {
            throw new ObsClientException(ObsFailure.ProtocolError);
        }

        return GetRequired(message.RootElement, "d", JsonValueKind.Object);
    }

    private static JsonElement GetRequired(JsonElement parent, string name, JsonValueKind kind)
    {
        if (parent.ValueKind != JsonValueKind.Object
            || !parent.TryGetProperty(name, out JsonElement value)
            || value.ValueKind != kind)
        {
            throw new ObsClientException(ObsFailure.ProtocolError);
        }

        return value;
    }

    private static string GetRequiredString(JsonElement parent, string name)
    {
        string value = GetRequired(parent, name, JsonValueKind.String).GetString()!;
        return value.Length > 0 ? value : throw new ObsClientException(ObsFailure.ProtocolError);
    }

    private static int GetRequiredInt(JsonElement parent, string name)
    {
        return GetRequired(parent, name, JsonValueKind.Number).GetInt32();
    }

    private static bool GetRequiredBoolean(JsonElement parent, string name)
    {
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out JsonElement value)
            ? value.GetBoolean()
            : throw new ObsClientException(ObsFailure.ProtocolError);
    }
}
