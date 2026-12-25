using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using KeyShield.Agent.Modules.Obs;

namespace KeyShield.Obs.Tests;

/// <summary>
/// Test-only obs-websocket v5 stand-in, written from the published protocol. It is not evidence of
/// compatibility with a real OBS release.
/// </summary>
internal sealed class MockObsServer : IAsyncDisposable
{
    public const string Password = "mock-only-password";

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _acceptLoop;
    private readonly ConcurrentBag<WebSocket> _sockets = [];
    private long _transitionStarted;

    public MockObsServer(int port = 0)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync();
    }

    public int Port { get; }

    public bool AuthenticationEnabled { get; init; } = true;

    public int HelloRpcVersion { get; init; } = 1;

    public int NegotiatedRpcVersion { get; init; } = 1;

    public bool SendHello { get; init; } = true;

    public string CurrentScene { get; set; } = "Camera";

    public TimeSpan TransitionDuration { get; set; }

    public bool StudioMode { get; set; }

    /// <summary>
    /// Like OBS, a scene with its own transition leaves the cursor of the selected transition at 1.0.
    /// </summary>
    public string? TransitionOverride { get; set; }

    public int Connections { get; private set; }

    public List<string> Scenes { get; } = ["Camera", "Privacy"];

    /// <summary>Scenes that OBS no longer finds.</summary>
    public HashSet<string> RemovedScenes { get; } = [];

    /// <summary>Items of scenes and groups by name; a name that is missing has none.</summary>
    public ConcurrentDictionary<string, ObsSceneItem[]> SceneItems { get; } = new(
        [KeyValuePair.Create("Privacy", new[] { new ObsSceneItem("Background", "color_source_v3", false, true) })]);

    /// <summary>Inputs by name. Muted is null for a source without sound, such as an image.</summary>
    public ConcurrentDictionary<string, (string Kind, bool? Muted)> Inputs { get; } = new(
    [
        KeyValuePair.Create("Mic", ("wasapi_input_capture", (bool?)false)),
        KeyValuePair.Create("Webcam", ("dshow_input", (bool?)false)),
        KeyValuePair.Create("Desktop", ("wasapi_output_capture", (bool?)false)),
        KeyValuePair.Create("Background", ("color_source", (bool?)null)),
    ]);

    public List<JsonObject> Received { get; } = [];

    /// <summary>Clients and the event categories they asked for; others are not sent, as in OBS.</summary>
    private readonly ConcurrentDictionary<WebSocket, (SemaphoreSlim Sending, int Events)> _subscribers = [];

    public string? RequestedSubProtocol { get; private set; }

    /// <summary>Replaces the normal answer to a request when set.</summary>
    public Func<WebSocket, JsonObject, Task>? OnRequest { get; set; }

    public static Task SendTextAsync(WebSocket socket, string text)
    {
        return socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, default);
    }

    public static string Response(JsonObject request, bool result, int code, JsonObject? data = null)
    {
        var d = new JsonObject
        {
            ["requestType"] = request["requestType"]!.DeepClone(),
            ["requestId"] = request["requestId"]!.DeepClone(),
            ["requestStatus"] = new JsonObject { ["result"] = result, ["code"] = code },
        };
        if (data is not null)
        {
            d["responseData"] = data;
        }

        return new JsonObject { ["op"] = 7, ["d"] = d }.ToJsonString();
    }

    public string Answer(JsonObject request)
    {
        switch ((string)request["requestType"]!)
        {
            case "GetCurrentProgramScene":
                return Response(request, true, 100, new JsonObject { ["sceneName"] = CurrentScene });
            case "GetSceneList":
                return Response(request, true, 100, new JsonObject
                {
                    ["currentProgramSceneName"] = CurrentScene,
                    ["scenes"] = new JsonArray(
                        Scenes.Select(name => (JsonNode)new JsonObject { ["sceneName"] = name }).ToArray()),
                });
            case "SetCurrentProgramScene":
                string scene = (string)request["requestData"]!["sceneName"]!;
                if (!Scenes.Contains(scene))
                {
                    return Response(request, false, 600);
                }

                CurrentScene = scene;
                _transitionStarted = Stopwatch.GetTimestamp();
                return Response(request, true, 100);
            case "GetSceneItemList":
            case "GetGroupSceneItemList":
                if (RemovedScenes.Contains((string)request["requestData"]!["sceneName"]!))
                {
                    return Response(request, false, 600);
                }

                SceneItems.TryGetValue((string)request["requestData"]!["sceneName"]!, out ObsSceneItem[]? items);
                return Response(request, true, 100, new JsonObject
                {
                    ["sceneItems"] = new JsonArray((items ?? []).Select(item => (JsonNode)new JsonObject
                    {
                        ["sourceName"] = item.SourceName,
                        ["sourceType"] = item.InputKind is null ? "OBS_SOURCE_TYPE_SCENE" : "OBS_SOURCE_TYPE_INPUT",
                        ["inputKind"] = item.InputKind,
                        ["isGroup"] = item.InputKind is null ? item.IsGroup : null,
                        ["sceneItemEnabled"] = item.IsEnabled,
                        ["sceneItemId"] = item.Id,
                    }).ToArray()),
                });
            case "SetSceneItemEnabled":
                JsonNode change = request["requestData"]!;
                if (!SceneItems.TryGetValue((string)change["sceneName"]!, out ObsSceneItem[]? current)
                    || current.All(item => item.Id != (int)change["sceneItemId"]!))
                {
                    return Response(request, false, 600);
                }

                SceneItems[(string)change["sceneName"]!] = [.. current.Select(item =>
                    item.Id == (int)change["sceneItemId"]!
                        ? item with { IsEnabled = (bool)change["sceneItemEnabled"]! }
                        : item)];
                return Response(request, true, 100);
            case "GetInputList":
                return Response(request, true, 100, new JsonObject
                {
                    ["inputs"] = new JsonArray(Inputs.Select(input => (JsonNode)new JsonObject
                    {
                        ["inputName"] = input.Key,
                        ["inputKind"] = input.Value.Kind + "_v2",
                        ["unversionedInputKind"] = input.Value.Kind,
                    }).ToArray()),
                });
            case "GetInputMute":
            case "SetInputMute":
                string inputName = (string)request["requestData"]!["inputName"]!;
                if (!Inputs.TryGetValue(inputName, out (string Kind, bool? Muted) input))
                {
                    return Response(request, false, 600);
                }

                if (input.Muted is null)
                {
                    return Response(request, false, 604);
                }

                if ((string)request["requestType"]! == "GetInputMute")
                {
                    return Response(request, true, 100, new JsonObject { ["inputMuted"] = input.Muted });
                }

                Inputs[inputName] = (input.Kind, (bool)request["requestData"]!["inputMuted"]!);
                return Response(request, true, 100);
            case "GetStudioModeEnabled":
                return Response(request, true, 100, new JsonObject { ["studioModeEnabled"] = StudioMode });
            case "GetSceneSceneTransitionOverride":
                return Response(request, true, 100, new JsonObject
                {
                    ["transitionName"] = TransitionOverride,
                    ["transitionDuration"] = null,
                });
            case "GetCurrentSceneTransitionCursor":
                double cursor = TransitionOverride is not null || TransitionDuration == TimeSpan.Zero
                    ? 1.0
                    : Math.Min(1.0, Stopwatch.GetElapsedTime(_transitionStarted) / TransitionDuration);
                return Response(request, true, 100, new JsonObject { ["transitionCursor"] = cursor });
            default:
                return Response(request, false, 204);
        }
    }

    /// <summary>The user selects a scene in OBS.</summary>
    public async Task SwitchSceneAsync(string scene)
    {
        CurrentScene = scene;
        _transitionStarted = Stopwatch.GetTimestamp();
        await AnnounceSwitchAsync();
    }

    /// <summary>The user edits a scene in OBS.</summary>
    public async Task ChangeItemsAsync(string scene, string eventType, params ObsSceneItem[] items)
    {
        SceneItems[scene] = items;
        await AnnounceAsync(eventType, 128, new JsonObject { ["sceneName"] = scene });
    }

    /// <summary>The user mutes or unmutes an input in OBS, or adds one.</summary>
    public async Task ChangeInputAsync(string name, string kind, bool? muted, string eventType = "InputMuteStateChanged")
    {
        Inputs[name] = (kind, muted);
        await AnnounceAsync(eventType, 8, new JsonObject { ["inputName"] = name });
    }

    /// <summary>
    /// Like OBS 33.0.3: the transition is announced when it starts, the scene only after it has ended.
    /// </summary>
    private async Task AnnounceSwitchAsync()
    {
        string scene = CurrentScene;
        await AnnounceAsync("SceneTransitionStarted", 16, new JsonObject { ["transitionName"] = "Fade" });
        if (TransitionDuration == TimeSpan.Zero)
        {
            await AnnounceAsync("CurrentProgramSceneChanged", 4, new JsonObject { ["sceneName"] = scene });
            return;
        }

        _ = Task.Delay(TransitionDuration).ContinueWith(
            _ => AnnounceAsync("CurrentProgramSceneChanged", 4, new JsonObject { ["sceneName"] = scene }),
            TaskScheduler.Default);
    }

    private async Task AnnounceAsync(string type, int category, JsonObject data)
    {
        string message = new JsonObject
        {
            ["op"] = 5,
            ["d"] = new JsonObject
            {
                ["eventType"] = type,
                ["eventIntent"] = category,
                ["eventData"] = data,
            },
        }.ToJsonString();
        foreach ((WebSocket socket, (SemaphoreSlim sending, int events)) in _subscribers)
        {
            if ((events & category) == 0)
            {
                continue;
            }

            try
            {
                await SendLockedAsync(socket, sending, message);
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException
                or OperationCanceledException or InvalidOperationException)
            {
                // That client is gone; the others must still be told.
                _subscribers.TryRemove(socket, out _);
            }
        }
    }

    private static async Task SendLockedAsync(WebSocket socket, SemaphoreSlim sending, string message)
    {
        await sending.WaitAsync();
        try
        {
            await SendTextAsync(socket, message);
        }
        finally
        {
            sending.Release();
        }
    }

    /// <summary>Drops every connection without a close handshake, as when OBS is killed.</summary>
    public void KillConnection()
    {
        foreach (WebSocket socket in _sockets)
        {
            socket.Abort();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        KillConnection();
        await _acceptLoop;
        _stop.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        // OBS serves several clients at once, for example the provider and the settings window.
        var connections = new List<Task>();
        try
        {
            while (true)
            {
                connections.Add(ServeClientAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or InvalidOperationException)
        {
            // The server was stopped, possibly between two accepts.
        }

        await Task.WhenAll(connections);
    }

    private async Task ServeClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                await ServeAsync(client.GetStream());
            }
            catch (Exception ex) when (
                ex is OperationCanceledException or WebSocketException or IOException or SocketException
                    or ObjectDisposedException)
            {
                // The peer or the test ended this connection.
            }
        }
    }

    private async Task ServeAsync(NetworkStream stream)
    {
        var headers = new StringBuilder();
        byte[] one = new byte[1];
        while (!headers.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await stream.ReadAsync(one, _stop.Token) == 0)
            {
                return;
            }

            headers.Append((char)one[0]);
        }

        string Header(string name) => headers.ToString().Split("\r\n")
            .First(line => line.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))[(name.Length + 1)..].Trim();
        RequestedSubProtocol = Header("Sec-WebSocket-Protocol");
        string accept = Convert.ToBase64String(SHA1.HashData(
            Encoding.ASCII.GetBytes(Header("Sec-WebSocket-Key") + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
            + $"Sec-WebSocket-Accept: {accept}\r\nSec-WebSocket-Protocol: obswebsocket.json\r\n\r\n"), _stop.Token);

        using WebSocket socket = WebSocket.CreateFromStream(
            stream, new WebSocketCreationOptions { IsServer = true, SubProtocol = "obswebsocket.json" });
        _sockets.Add(socket);
        Connections++;
        const string salt = "lM1GncleQOaCu9lT1yeUZhFYnqhsLLP1G5lAGo3ixaI=";
        string challenge = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        if (SendHello)
        {
            var hello = new JsonObject
            {
                ["obsStudioVersion"] = "0.0.0-mock",
                ["obsWebSocketVersion"] = "0.0.0-mock",
                ["rpcVersion"] = HelloRpcVersion,
            };
            if (AuthenticationEnabled)
            {
                hello["authentication"] = new JsonObject { ["challenge"] = challenge, ["salt"] = salt };
            }

            await SendTextAsync(socket, new JsonObject { ["op"] = 0, ["d"] = hello }.ToJsonString());
        }

        bool identified = false;
        var sending = new SemaphoreSlim(1, 1);
        while (await ReceiveAsync(socket) is { } message)
        {
            lock (Received)
            {
                Received.Add(message);
            }

            var data = (JsonObject)message["d"]!;
            if (!identified)
            {
                string secret = Sha(Password + salt);
                if ((int)message["op"]! != 1 || (string?)data["authentication"] != Sha(secret + challenge))
                {
                    await socket.CloseAsync((WebSocketCloseStatus)4009, "mock comment", _stop.Token);
                    return;
                }

                identified = true;
                _subscribers[socket] = (sending, (int)data["eventSubscriptions"]!);

                await SendTextAsync(socket, new JsonObject
                {
                    ["op"] = 2,
                    ["d"] = new JsonObject { ["negotiatedRpcVersion"] = NegotiatedRpcVersion },
                }.ToJsonString());
            }
            else if (OnRequest is { } handler)
            {
                await handler(socket, data);
            }
            else
            {
                await SendLockedAsync(socket, sending, Answer(data));
                switch ((string)data["requestType"]!)
                {
                    case "SetCurrentProgramScene":
                        await AnnounceSwitchAsync();
                        break;
                    case "SetSceneItemEnabled":
                        await AnnounceAsync("SceneItemEnableStateChanged", 128, []);
                        break;
                    case "SetInputMute":
                        await AnnounceAsync("InputMuteStateChanged", 8, []);
                        break;
                }
            }
        }
    }

    private async Task<JsonObject?> ReceiveAsync(WebSocket socket)
    {
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[4096];
        while (true)
        {
            WebSocketReceiveResult result = await socket.ReceiveAsync(chunk, _stop.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, _stop.Token);
                return null;
            }

            buffer.Write(chunk, 0, result.Count);
            if (result.EndOfMessage)
            {
                return (JsonObject)JsonNode.Parse(buffer.ToArray())!;
            }
        }
    }

    private static string Sha(string value) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
