using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using CueBlind.Agent.Modules.Obs;

namespace CueBlind.Obs.Tests;

internal static class Program
{
    private static readonly TimeSpan Normal = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(300);

    /// <param name="args">Optionally the part to run, for example "2/4", so that parts can run at the same time.</param>
    private static async Task<int> Main(string[] args)
    {
        (string Name, Func<Task> Run)[] tests =
        [
            // Must run first: .NET captures the default proxy when the first connection is made.
            (nameof(Connect_NeverUsesSystemProxy), Connect_NeverUsesSystemProxy),
            (nameof(Authentication_MatchesKnownVector), Authentication_MatchesKnownVector),
            (nameof(Connect_AuthenticatesWithoutSendingPassword), Connect_AuthenticatesWithoutSendingPassword),
            (nameof(Connect_FailuresAreClassified), Connect_FailuresAreClassified),
            (nameof(Connect_HonorsTimeoutAndCallerCancellation), Connect_HonorsTimeoutAndCallerCancellation),
            (nameof(Scene_SwitchIsConfirmedByQuery), Scene_SwitchIsConfirmedByQuery),
            (nameof(Scene_AcceptedRequestIsNotProofOfSwitch), Scene_AcceptedRequestIsNotProofOfSwitch),
            (nameof(Request_ObsErrorsKeepConnectionUsable), Request_ObsErrorsKeepConnectionUsable),
            (nameof(Request_MalformedAnswersCloseConnection), Request_MalformedAnswersCloseConnection),
            (nameof(Request_TimeoutClosesConnectionAndDropsLateAnswer), Request_TimeoutClosesConnectionAndDropsLateAnswer),
            (nameof(Request_CallerCancellationIsNotReportedAsObsFailure), Request_CallerCancellationIsNotReportedAsObsFailure),
            (nameof(Request_DisconnectIsReportedAndReconnectWorks), Request_DisconnectIsReportedAndReconnectWorks),
            (nameof(Request_EventsAndFragmentsAreHandled), Request_EventsAndFragmentsAreHandled),
            (nameof(Events_ReportSceneChangeAndConnectionLoss), Events_ReportSceneChangeAndConnectionLoss),
            (nameof(Request_ConcurrentCallsAreSerialized), Request_ConcurrentCallsAreSerialized),
            (nameof(Dispose_EndsRequestInProgress), Dispose_EndsRequestInProgress),
            (nameof(Dispose_WhileRequestsAreQueuedNeverHangs), Dispose_WhileRequestsAreQueuedNeverHangs),
            .. ObsVideoProviderTests.GetTests(),
            .. ObsAudioProviderTests.GetTests(),
            .. ObsSetupTests.GetTests(),
            .. ControlTests.GetTests(),
            .. ResidentTests.GetTests(),
            .. UpdateTests.GetTests(),
            .. SplitTests.GetTests(),
            .. FormerNameTests.GetTests(),
        ];

        if (args is [var part] && part.Split('/') is [var number, var count])
        {
            tests = [.. tests.Where((_, index) => index % int.Parse(count) == int.Parse(number) - 1)];
        }

        int failed = 0;
        foreach (var (name, run) in tests)
        {
            try
            {
                await run().WaitAsync(TimeSpan.FromSeconds(30));
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        Console.WriteLine($"{tests.Length - failed} passed, {failed} failed, {tests.Length} total");
        return failed == 0 ? 0 : 1;
    }

    private static Task Authentication_MatchesKnownVector()
    {
        // Inputs come from the obs-websocket protocol document; the result was computed separately.
        AssertEqual(
            "1Ct943GAT+6YQUUX47Ia/ncufilbe6+oD6lY+5kaCu4=",
            ObsAuthentication.CreateResponse(
                "supersecretpassword",
                "lM1GncleQOaCu9lT1yeUZhFYnqhsLLP1G5lAGo3ixaI=",
                "+IxH4CnCiqpX1rM9scsNynZzbOe4KhDeYcTNS3PDaeY="),
            "authentication string");
        return Task.CompletedTask;
    }

    private static async Task Connect_AuthenticatesWithoutSendingPassword()
    {
        await using var server = new MockObsServer();
        await using ObsWebSocketClient client = await ConnectAsync(server);
        AssertTrue(client.IsConnected, "connected");
        AssertEqual("obswebsocket.json", server.RequestedSubProtocol, "subprotocol");
        JsonObject identify = server.Received.Single();
        AssertEqual(1, (int)identify["d"]!["rpcVersion"]!, "rpc version");
        AssertEqual(0, (int)identify["d"]!["eventSubscriptions"]!, "no event subscriptions");
        AssertTrue(!identify.ToJsonString().Contains(MockObsServer.Password, StringComparison.Ordinal), "no password on wire");
    }

    private static async Task Connect_NeverUsesSystemProxy()
    {
        IWebProxy original = HttpClient.DefaultProxy;
        var proxy = new RecordingProxy();
        HttpClient.DefaultProxy = proxy;
        try
        {
            await using var server = new MockObsServer();
            await using ObsWebSocketClient client = await ConnectAsync(server);
            AssertTrue(client.IsConnected, "connected directly");
            AssertEqual(0, proxy.Calls, "system proxy never consulted");
        }
        finally
        {
            HttpClient.DefaultProxy = original;
        }
    }

    private static async Task Connect_FailuresAreClassified()
    {
        await using (var server = new MockObsServer())
        {
            ObsClientException wrong = await AssertFailureAsync(
                ObsFailure.AuthenticationFailed,
                () => ObsWebSocketClient.ConnectAsync(server.Port, "wrong-secret", Normal, Normal));
            AssertTrue(
                !wrong.ToString().Contains("wrong-secret", StringComparison.Ordinal)
                    && !wrong.ToString().Contains("mock comment", StringComparison.Ordinal),
                "no secret or remote text in the error");
        }

        await using (var server = new MockObsServer { AuthenticationEnabled = false })
        {
            await AssertFailureAsync(ObsFailure.AuthenticationNotEnabled, () => ConnectAsync(server));
            AssertEqual(0, server.Received.Count, "nothing sent to a server without authentication");
        }

        await using (var server = new MockObsServer { HelloRpcVersion = 0 })
        {
            await AssertFailureAsync(ObsFailure.UnsupportedVersion, () => ConnectAsync(server));
        }

        await using (var server = new MockObsServer { NegotiatedRpcVersion = 2 })
        {
            await AssertFailureAsync(ObsFailure.UnsupportedVersion, () => ConnectAsync(server));
        }

        int closedPort;
        await using (var server = new MockObsServer())
        {
            closedPort = server.Port;
        }

        await AssertFailureAsync(
            ObsFailure.ConnectFailed,
            () => ObsWebSocketClient.ConnectAsync(closedPort, MockObsServer.Password, Normal, Normal));
        await AssertFailureAsync(
            ObsFailure.ConnectFailed,
            () => ObsWebSocketClient.ConnectAsync(closedPort, MockObsServer.Password, Short, Normal));
    }

    private static async Task Connect_HonorsTimeoutAndCallerCancellation()
    {
        await using var server = new MockObsServer { SendHello = false };
        var elapsed = Stopwatch.StartNew();
        await AssertFailureAsync(ObsFailure.TimedOut, () => ConnectAsync(server, Short));
        AssertTrue(elapsed.Elapsed < TimeSpan.FromSeconds(3), "timeout is bounded");

        using var cts = new CancellationTokenSource(100);
        await AssertCanceledAsync(
            () => ObsWebSocketClient.ConnectAsync(server.Port, MockObsServer.Password, Normal, Normal, cts.Token));
    }

    private static async Task Scene_SwitchIsConfirmedByQuery()
    {
        await using var server = new MockObsServer();
        server.Scenes.Add("보호 \"장면\"");
        await using ObsWebSocketClient client = await ConnectAsync(server);
        AssertTrue(
            (await client.GetSceneNamesAsync()).SequenceEqual(["Camera", "Privacy", "보호 \"장면\""]), "scene names");
        AssertEqual("Camera", await client.GetCurrentProgramSceneAsync(), "before");
        await client.SetCurrentProgramSceneAsync("보호 \"장면\"");
        AssertEqual("보호 \"장면\"", await client.GetCurrentProgramSceneAsync(), "after");
    }

    private static async Task Scene_AcceptedRequestIsNotProofOfSwitch()
    {
        await using var server = new MockObsServer();
        server.OnRequest = (socket, request) => MockObsServer.SendTextAsync(
            socket,
            (string)request["requestType"]! == "SetCurrentProgramScene"
                ? MockObsServer.Response(request, true, 100)
                : server.Answer(request));
        await using ObsWebSocketClient client = await ConnectAsync(server);
        await client.SetCurrentProgramSceneAsync("Privacy");
        AssertEqual("Camera", await client.GetCurrentProgramSceneAsync(), "query exposes the unchanged scene");
    }

    private static async Task Request_ObsErrorsKeepConnectionUsable()
    {
        await using var server = new MockObsServer();
        await using ObsWebSocketClient client = await ConnectAsync(server);
        await AssertFailureAsync(ObsFailure.ResourceNotFound, () => client.SetCurrentProgramSceneAsync("Missing"));
        AssertEqual("Camera", server.CurrentScene, "scene unchanged");

        foreach (var (code, failure) in new[] { (207, ObsFailure.NotReady), (702, ObsFailure.RequestRejected) })
        {
            server.OnRequest = (socket, request) =>
                MockObsServer.SendTextAsync(socket, MockObsServer.Response(request, false, code));
            await AssertFailureAsync(failure, () => client.GetCurrentProgramSceneAsync());
        }

        server.OnRequest = null;
        AssertEqual("Camera", await client.GetCurrentProgramSceneAsync(), "connection still usable");
    }

    private static async Task Request_MalformedAnswersCloseConnection()
    {
        static JsonObject Scene() => new() { ["sceneName"] = "Privacy" };
        static string Edit(JsonObject request, Action<JsonObject> edit)
        {
            var message = (JsonObject)JsonNode.Parse(MockObsServer.Response(request, true, 100, Scene()))!;
            edit(message);
            return message.ToJsonString();
        }

        (string Name, Func<JsonObject, string> Answer)[] cases =
        [
            ("not json", _ => "{"),
            ("not an object", _ => "[]"),
            ("wrong op", r => Edit(r, m => m["op"] = 2)),
            ("op is text", r => Edit(r, m => m["op"] = "7")),
            ("op is fractional", r => Edit(r, m => m["op"] = 7.5)),
            ("no data", r => Edit(r, m => m.Remove("d"))),
            ("other request id", r => Edit(r, m => m["d"]!["requestId"] = "other")),
            ("other request type", r => Edit(r, m => m["d"]!["requestType"] = "GetVersion")),
            ("no status", r => Edit(r, m => ((JsonObject)m["d"]!).Remove("requestStatus"))),
            ("no result", r => Edit(r, m => ((JsonObject)m["d"]!["requestStatus"]!).Remove("result"))),
            ("result is text", r => Edit(r, m => m["d"]!["requestStatus"]!["result"] = "true")),
            ("success with error code", r => MockObsServer.Response(r, true, 600, Scene())),
            ("failure with success code", r => MockObsServer.Response(r, false, 100, Scene())),
            ("no response data", r => MockObsServer.Response(r, true, 100)),
            ("scene is null", r => Edit(r, m => m["d"]!["responseData"]!["sceneName"] = null)),
            ("scene is empty", r => Edit(r, m => m["d"]!["responseData"]!["sceneName"] = "")),
            ("invalid text", r => MockObsServer.Response(r, true, 100, Scene()).Replace("Privacy", "\\ud800")),
            ("too large", r => MockObsServer.Response(
                r, true, 100, new JsonObject { ["sceneName"] = new string('a', 1024 * 1024) })),
        ];

        foreach (var (name, answer) in cases)
        {
            await using var server = new MockObsServer();
            server.OnRequest = (socket, request) => MockObsServer.SendTextAsync(socket, answer(request));
            await using ObsWebSocketClient client = await ConnectAsync(server);
            await AssertFailureAsync(ObsFailure.ProtocolError, () => client.GetCurrentProgramSceneAsync(), name);
            AssertTrue(!client.IsConnected, $"{name}: connection closed");
        }

        await using var binaryServer = new MockObsServer();
        binaryServer.OnRequest = (socket, _) =>
            socket.SendAsync(new byte[] { 1 }, WebSocketMessageType.Binary, true, default);
        await using ObsWebSocketClient binaryClient = await ConnectAsync(binaryServer);
        await AssertFailureAsync(ObsFailure.ProtocolError, () => binaryClient.GetCurrentProgramSceneAsync(), "binary");
    }

    private static async Task Request_TimeoutClosesConnectionAndDropsLateAnswer()
    {
        await using var server = new MockObsServer();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnRequest = async (socket, request) =>
        {
            await release.Task;
            await MockObsServer.SendTextAsync(socket, server.Answer(request));
        };
        await using ObsWebSocketClient client = await ConnectAsync(server, Short);
        await AssertFailureAsync(ObsFailure.TimedOut, () => client.SetCurrentProgramSceneAsync("Privacy"));
        AssertTrue(!client.IsConnected, "outcome unknown, connection closed");
        release.SetResult();
        await AssertFailureAsync(ObsFailure.Disconnected, () => client.GetCurrentProgramSceneAsync());
    }

    private static async Task Request_CallerCancellationIsNotReportedAsObsFailure()
    {
        await using var server = new MockObsServer();
        server.OnRequest = (_, _) => Task.CompletedTask;
        await using ObsWebSocketClient client = await ConnectAsync(server);
        using var cts = new CancellationTokenSource(100);
        await AssertCanceledAsync(() => client.GetCurrentProgramSceneAsync(cts.Token));
        AssertTrue(!client.IsConnected, "connection closed after an abandoned request");
    }

    private static async Task Request_DisconnectIsReportedAndReconnectWorks()
    {
        await using var server = new MockObsServer();
        server.OnRequest = (_, _) =>
        {
            server.KillConnection();
            return Task.CompletedTask;
        };
        await using (ObsWebSocketClient client = await ConnectAsync(server))
        {
            await AssertFailureAsync(ObsFailure.Disconnected, () => client.GetCurrentProgramSceneAsync());
            AssertTrue(!client.IsConnected, "disconnected");
        }

        server.OnRequest = (socket, _) => socket.CloseAsync((WebSocketCloseStatus)4011, null, default);
        await using (ObsWebSocketClient client = await ConnectAsync(server))
        {
            await AssertFailureAsync(ObsFailure.Disconnected, () => client.GetCurrentProgramSceneAsync());
        }

        server.OnRequest = null;
        await using ObsWebSocketClient next = await ConnectAsync(server);
        AssertEqual("Camera", await next.GetCurrentProgramSceneAsync(), "new connection works");
    }

    private static async Task Request_EventsAndFragmentsAreHandled()
    {
        await using var server = new MockObsServer();
        for (int i = 0; i < 500; i++)
        {
            server.Scenes.Add($"Scene {i}");
        }

        server.OnRequest = async (socket, request) =>
        {
            await MockObsServer.SendTextAsync(
                socket, """{"op":5,"d":{"eventType":"CurrentProgramSceneChanged","eventIntent":4}}""");
            byte[] answer = System.Text.Encoding.UTF8.GetBytes(server.Answer(request));
            await socket.SendAsync(answer.AsMemory(0, 10), WebSocketMessageType.Text, false, default);
            await socket.SendAsync(answer.AsMemory(10), WebSocketMessageType.Text, true, default);
        };
        await using ObsWebSocketClient client = await ConnectAsync(server);
        AssertEqual(502, (await client.GetSceneNamesAsync()).Count, "all scenes read");
    }

    private static async Task Events_ReportSceneChangeAndConnectionLoss()
    {
        await using var server = new MockObsServer();
        TimeSpan limit = TimeSpan.FromSeconds(3);
        var changes = System.Threading.Channels.Channel.CreateUnbounded<string?>();
        ObsWebSocketClient client = await ObsWebSocketClient.ConnectAsync(
            server.Port, MockObsServer.Password, limit, limit, default, scene => changes.Writer.TryWrite(scene));
        async Task<string?> NextAsync() => await changes.Reader.ReadAsync().AsTask().WaitAsync(limit);

        // No request is running, so only the reading loop can notice these.
        await server.SwitchSceneAsync("Privacy");
        AssertEqual(null, await NextAsync(), "transition start reported");
        AssertEqual("Privacy", await NextAsync(), "scene change reported");
        AssertEqual("Privacy", await client.GetCurrentProgramSceneAsync(), "requests still work");
        server.KillConnection();
        AssertEqual(null, await NextAsync(), "connection loss reported");
        AssertTrue(!client.IsConnected, "loss noticed without a request");
        await client.DisposeAsync();

        client = await ObsWebSocketClient.ConnectAsync(
            server.Port, MockObsServer.Password, limit, limit, default, scene => changes.Writer.TryWrite(scene));
        await client.DisposeAsync();
        AssertTrue(!changes.Reader.TryRead(out _), "own disconnect is not a loss");
    }

    private static async Task Request_ConcurrentCallsAreSerialized()
    {
        await using var server = new MockObsServer();
        await using ObsWebSocketClient client = await ConnectAsync(server);
        Task[] calls = Enumerable.Range(0, 50)
            .Select(i => i % 2 == 0
                ? (Task)client.GetSceneNamesAsync()
                : client.GetCurrentProgramSceneAsync())
            .ToArray();
        await Task.WhenAll(calls);
        AssertEqual(51, server.Received.Count, "every request answered once");
    }

    private static async Task Dispose_EndsRequestInProgress()
    {
        await using var server = new MockObsServer();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnRequest = (_, _) =>
        {
            started.SetResult();
            return Task.CompletedTask;
        };
        ObsWebSocketClient client = await ConnectAsync(server, TimeSpan.FromSeconds(20));
        Task<string> request = client.GetCurrentProgramSceneAsync();
        await started.Task;
        await client.DisposeAsync();
        await AssertFailureAsync(ObsFailure.Disconnected, () => request.WaitAsync(Normal));
        await client.DisposeAsync();
    }

    private static async Task Dispose_WhileRequestsAreQueuedNeverHangs()
    {
        await using var server = new MockObsServer();
        for (int round = 0; round < 100; round++)
        {
            ObsWebSocketClient client = await ConnectAsync(server);
            Task[] requests = Enumerable.Range(0, 4)
                .Select(_ => Task.Run(async () =>
                {
                    try
                    {
                        await client.GetCurrentProgramSceneAsync();
                    }
                    catch (Exception ex) when (
                        ex is ObjectDisposedException or ObsClientException { Failure: ObsFailure.Disconnected })
                    {
                        // Expected when the client is disposed first.
                    }
                }))
                .ToArray();
            await client.DisposeAsync();
            await Task.WhenAll(requests).WaitAsync(Normal);
        }
    }

    /// <summary>Unlike WebProxy, does not bypass loopback addresses by itself.</summary>
    private sealed class RecordingProxy : IWebProxy
    {
        public int Calls { get; private set; }

        public ICredentials? Credentials { get; set; }

        public Uri? GetProxy(Uri destination)
        {
            Calls++;
            return new Uri("http://127.0.0.1:1");
        }

        public bool IsBypassed(Uri host)
        {
            Calls++;
            return false;
        }
    }

    private static Task<ObsWebSocketClient> ConnectAsync(MockObsServer server, TimeSpan? timeout = null)
    {
        return ObsWebSocketClient.ConnectAsync(
            server.Port, MockObsServer.Password, timeout ?? Normal, timeout ?? Normal);
    }

    private static async Task<ObsClientException> AssertFailureAsync(
        ObsFailure expected,
        Func<Task> action,
        string context = "")
    {
        try
        {
            await action();
        }
        catch (ObsClientException ex)
        {
            AssertEqual(expected, ex.Failure, $"{context} failure category");
            return ex;
        }

        throw new InvalidDataException($"{context}: expected {expected}, but the call succeeded");
    }

    private static async Task AssertCanceledAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            return;
        }

        throw new InvalidDataException("expected cancellation, but the call succeeded");
    }

    internal static void AssertTrue(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidDataException(message);
        }
    }

    internal static void AssertEqual<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidDataException($"{message}: expected '{expected}', got '{actual}'");
        }
    }
}
