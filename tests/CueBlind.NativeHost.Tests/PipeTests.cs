using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using CueBlind.Contracts.Ipc;
using CueBlind.Contracts.Policy;
using CueBlind.Contracts.Protection;
using CueBlind.NativeHost.Pipe;
using CueBlind.Transport;

namespace CueBlind.NativeHost.Tests;

/// <summary>
/// Named Pipe tests. The Agent side is a real Windows Named Pipe server run by
/// the test process, which stands in for the Agent: the dispatcher is pointed at the test process image as
/// the expected Agent, or at another path to make the server check fail.
/// </summary>
internal static partial class Program
{
    /// <summary>Upper bound for every wait in the pipe tests, so a regression fails instead of hanging.</summary>
    private static readonly TimeSpan PipeTestTimeout = TimeSpan.FromSeconds(10);

    private static readonly byte[] PipeReadBuffer = new byte[256];

    // Pipe name and Agent server verification

    private static Task PipeNameResolver_BuildsNameFromUserSessionAndVersion()
    {
        const string sid = "S-1-5-21-1002003004-500600700-900100200";
        AssertTrue(
            PipeNameResolver.TryGetPipeName(sid, 3, 1, out string pipeName, out string fullPath),
            "a valid scope builds a name");
        AssertEqual($"CueBlind.Agent.{sid}.s3.v1", pipeName, "pipe name");
        AssertEqual($@"\\.\pipe\CueBlind.Agent.{sid}.s3.v1", fullPath, "full pipe path");

        AssertTrue(
            PipeNameResolver.TryGetPipeName(sid, 0, ProtocolConstants.CurrentSchemaVersion, out pipeName, out _),
            "session 0 is a valid Windows session");
        AssertEqual($"CueBlind.Agent.{sid}.s0.v{ProtocolConstants.CurrentSchemaVersion}", pipeName, "current contract version in the name");
        return Task.CompletedTask;
    }

    private static Task PipeNameResolver_RejectsInvalidScopeFailClosed()
    {
        const string sid = "S-1-5-21-1002003004-500600700-900100200";
        string?[] invalidSids =
        [
            null,
            "",
            "noa",
            "S-1-",
            "S-1-5-21-x",
            "S-1-5-21-1-2-3-4-5-6-7-8-9-10-11-12-13-14-15-16",
        ];

        foreach (string? invalidSid in invalidSids)
        {
            AssertTrue(
                !PipeNameResolver.TryGetPipeName(invalidSid, 1, 1, out string name, out string full),
                $"SID rejected without a substitute name: [{invalidSid}]");
            AssertEqual(string.Empty, name, "no pipe name for an invalid SID");
            AssertEqual(string.Empty, full, "no full path for an invalid SID");
        }

        AssertTrue(!PipeNameResolver.TryGetPipeName(sid, -1, 1, out _, out _), "negative session ID rejected");
        AssertTrue(!PipeNameResolver.TryGetPipeName(sid, 1, 0, out _, out _), "schema version 0 rejected");
        return Task.CompletedTask;
    }

    private static Task PipeNameResolver_CurrentNameMatchesThisUserAndSession()
    {
        AssertTrue(PipeNameResolver.TryGetCurrentPipeName(out string pipeName, out string fullPath), "the current pipe name is resolved");

        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        using Process process = Process.GetCurrentProcess();
        string expected = $"CueBlind.Agent.{identity.User!.Value}.s{process.SessionId}.v{ProtocolConstants.CurrentSchemaVersion}";

        AssertEqual(expected, pipeName, "current pipe name uses this user's SID, this session and the contract version");
        AssertEqual(@"\\.\pipe\" + pipeName, fullPath, "current full pipe path");
        AssertTrue(!pipeName.Contains(@"\", StringComparison.Ordinal), "the .NET pipe name excludes the pipe root");
        return Task.CompletedTask;
    }

    private static async Task ServerProcessVerifier_ChecksOwnerSessionAndImagePath()
    {
        (string userSid, int sessionId) = CurrentUserScope;
        string pipeName = CreateTestPipeName();
        using NamedPipeServerStream server = CreateAgentServer(pipeName);
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        Task connectTask = client.ConnectAsync((int)PipeTestTimeout.TotalMilliseconds);
        await WithinPipeTestTimeout(server.WaitForConnectionAsync());
        await WithinPipeTestTimeout(connectTask);

        AssertEqual(
            ServerVerificationFailure.None,
            new ServerProcessVerifier(ThisProcessImagePath, userSid, sessionId).Verify(client),
            "this process as the server passes every check");

        AssertEqual(
            ServerVerificationFailure.ImagePathMismatch,
            new ServerProcessVerifier(Path.Combine(AppContext.BaseDirectory, "NotTheAgent.exe"), userSid, sessionId).Verify(client),
            "another image path is rejected");

        AssertEqual(
            ServerVerificationFailure.OwnerMismatch,
            new ServerProcessVerifier(ThisProcessImagePath, userSid + "-1001", sessionId).Verify(client),
            "another owner SID is rejected");

        AssertEqual(
            ServerVerificationFailure.SessionMismatch,
            new ServerProcessVerifier(ThisProcessImagePath, userSid, sessionId + 1).Verify(client),
            "another session is rejected");
    }

    private static Task ServerProcessVerifier_RejectsInvalidScopeArguments()
    {
        (string userSid, int sessionId) = CurrentUserScope;
        string path = ThisProcessImagePath;

        AssertThrows<ArgumentNullException>(
            () => _ = new ServerProcessVerifier(null!, userSid, sessionId),
            "null image path rejected");
        AssertThrows<ArgumentException>(
            () => _ = new ServerProcessVerifier(path, "not-a-sid", sessionId),
            "invalid owner SID rejected");
        AssertThrows<ArgumentOutOfRangeException>(
            () => _ = new ServerProcessVerifier(path, userSid, -1),
            "negative session ID rejected");
        return Task.CompletedTask;
    }

    // NamedPipeDispatcher against a real pipe

    private static async Task NamedPipeDispatcher_DeliversAgentStatusForMatchingRequestId()
    {
        string pipeName = CreateTestPipeName();
        using NamedPipeServerStream server = CreateAgentServer(pipeName);
        NamedPipeDispatcher dispatcher = CreateDispatcher(pipeName, TimeSpan.FromSeconds(2));
        var request = ProtectionSetMessage.Create("req-set-1", "obs_profile", false, false, true, ProtectionSetSource.UserAction);

        Task<DispatchResult> dispatch = dispatcher.DispatchAsync(request, CancellationToken.None);
        await WithinPipeTestTimeout(server.WaitForConnectionAsync());
        ProtocolMessage received = await WithinPipeTestTimeout(ReadRequestAsync(server));
        AssertTrue(received is ProtectionSetMessage, "the request type reaches the Agent");
        var set = (ProtectionSetMessage)received;
        AssertEqual("req-set-1", set.RequestId, "request ID on the pipe");
        AssertEqual("obs_profile", set.Target, "target on the pipe");
        AssertTrue(set.AudioProtection && !set.CameraProtection, "channel selection on the pipe");
        AssertEqual(ProtectionSetSource.UserAction, set.Source, "source on the pipe");

        await WriteAgentResponseAsync(server, CreateStatusResponse("req-set-1"));

        DispatchResult result = await WithinPipeTestTimeout(dispatch);
        AssertEqual(DispatchStatus.Delivered, result.Status, "delivered status");
        AssertTrue(result.Response is ProtectionStatusMessage, "the Agent status is delivered");
        var status = (ProtectionStatusMessage)result.Response!;
        AssertEqual("req-set-1", status.RequestId, "the response keeps the request ID");
        AssertEqual(ProtectionState.PartiallyProtected, status.Overall, "response overall");
        AssertEqual(ProtectionState.Protected, status.Audio, "response audio");
        AssertEqual(ProtectionState.AttentionRequired, status.Camera, "response video");

        AssertEqual(
            0,
            await WithinPipeTestTimeout(server.ReadAsync(PipeReadBuffer).AsTask()),
            "the dispatcher closes the pipe after one exchange");
    }

    private static async Task NamedPipeDispatcher_ForwardsMatchingAgentProtocolError()
    {
        string pipeName = CreateTestPipeName();
        NamedPipeDispatcher dispatcher = CreateDispatcher(pipeName, TimeSpan.FromSeconds(2));
        ProtocolMessage agentError = ProtocolErrorMessage.Create("req-err-1", ProtocolErrorCode.ForbiddenContent);

        DispatchResult result = await ExchangeAsync(
            pipeName,
            dispatcher,
            CreateSensitiveMessage("req-err-1"),
            agent => WriteAgentResponseAsync(agent, agentError));

        AssertEqual(DispatchStatus.Delivered, result.Status, "delivered status");
        AssertErrorResponse(result.Response!, ProtocolErrorCode.ForbiddenContent, "req-err-1", "matching Agent protocol.error");
    }

    private static async Task NamedPipeDispatcher_NoPipeServerIsAgentUnavailable()
    {
        // No server exists for this name, as when the Agent is not running.
        var log = new List<string>();
        NamedPipeDispatcher dispatcher = CreateDispatcher(CreateTestPipeName(), TimeSpan.FromMilliseconds(200), log: log.Add);

        Stopwatch stopwatch = Stopwatch.StartNew();
        DispatchResult result = await WithinPipeTestTimeout(
            dispatcher.DispatchAsync(CreateSensitiveMessage("req-no-server"), CancellationToken.None));
        stopwatch.Stop();

        AssertEqual(DispatchStatus.AgentUnavailable, result.Status, "missing pipe status");
        AssertTrue(result.Response is null, "missing pipe has no response");
        AssertTrue(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(150), "the connection attempt waited for its own timeout");
        AssertTrue(
            log.Contains("agent unavailable: TimeoutException", StringComparer.Ordinal),
            "the failure is reported as a fixed text with the exception type only");
    }

    private static async Task NamedPipeDispatcher_ConnectTimeoutIsAgentUnavailable()
    {
        string pipeName = CreateTestPipeName();

        // The only server instance is taken, so a second client finds the pipe busy until it gives up.
        using NamedPipeServerStream server = CreateAgentServer(pipeName);
        using var occupant = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        Task acceptOccupant = server.WaitForConnectionAsync();
        occupant.Connect((int)PipeTestTimeout.TotalMilliseconds);
        await WithinPipeTestTimeout(acceptOccupant);

        NamedPipeDispatcher dispatcher = CreateDispatcher(pipeName, TimeSpan.FromMilliseconds(300));
        Stopwatch stopwatch = Stopwatch.StartNew();
        DispatchResult result = await WithinPipeTestTimeout(
            dispatcher.DispatchAsync(CreateSensitiveMessage("req-busy"), CancellationToken.None));
        stopwatch.Stop();

        AssertEqual(DispatchStatus.AgentUnavailable, result.Status, "busy pipe status");
        AssertTrue(result.Response is null, "busy pipe has no response");
        AssertTrue(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(250), "the connection attempt lasted up to its timeout");
        AssertTrue(stopwatch.Elapsed < TimeSpan.FromSeconds(5), "the connection attempt stopped at its own timeout, inside the dispatch budget");
    }

    private static async Task NamedPipeDispatcher_RejectsRequestTypedMessagesWithoutConnecting()
    {
        // No server exists for this name: a rejected message must return before any connection attempt.
        NamedPipeDispatcher dispatcher = CreateDispatcher(CreateTestPipeName(), TimeSpan.FromMilliseconds(200));

        Stopwatch stopwatch = Stopwatch.StartNew();
        DispatchResult statusResult = await WithinPipeTestTimeout(
            dispatcher.DispatchAsync(CreateStatusResponse("req-input-status"), CancellationToken.None));
        DispatchResult errorResult = await WithinPipeTestTimeout(
            dispatcher.DispatchAsync(ProtocolErrorMessage.Create(null, ProtocolErrorCode.InvalidJson), CancellationToken.None));
        stopwatch.Stop();

        AssertEqual(DispatchStatus.Delivered, statusResult.Status, "rejected status is answered locally");
        AssertErrorResponse(statusResult.Response!, ProtocolErrorCode.UnknownMessageType, "req-input-status", "status sent as a request");
        AssertErrorResponse(errorResult.Response!, ProtocolErrorCode.UnknownMessageType, null, "protocol.error sent as a request");
        AssertTrue(stopwatch.Elapsed < TimeSpan.FromMilliseconds(150), "no connection attempt was made");
    }

    private static async Task NamedPipeDispatcher_ReplacesMismatchedResponseRequestIdWithLocalError()
    {
        string pipeName = CreateTestPipeName();
        NamedPipeDispatcher dispatcher = CreateDispatcher(pipeName, TimeSpan.FromSeconds(2));

        DispatchResult otherId = await ExchangeAsync(
            pipeName,
            dispatcher,
            CreateSensitiveMessage("req-1"),
            agent => WriteAgentResponseAsync(agent, CreateStatusResponse("req-other")));
        AssertEqual(DispatchStatus.Delivered, otherId.Status, "a mismatched answer is answered with a local error");
        AssertErrorResponse(otherId.Response!, ProtocolErrorCode.InvalidRequestId, "req-1", "answer for another request");

        DispatchResult nullId = await ExchangeAsync(
            pipeName,
            dispatcher,
            CreateSensitiveMessage("req-2"),
            agent => WriteAgentResponseAsync(agent, ProtocolErrorMessage.Create(null, ProtocolErrorCode.InvalidSchema)));
        AssertErrorResponse(nullId.Response!, ProtocolErrorCode.InvalidRequestId, "req-2", "answer without a request ID");
    }

    private static async Task NamedPipeDispatcher_ReplacesRequestTypedAgentAnswerWithUnknownMessageType()
    {
        string pipeName = CreateTestPipeName();
        NamedPipeDispatcher dispatcher = CreateDispatcher(pipeName, TimeSpan.FromSeconds(2));
        ProtocolMessage request = CreateSensitiveMessage("req-1");

        // The Agent may only answer; echoing a request type is a direction violation even with a matching ID.
        DispatchResult echo = await ExchangeAsync(pipeName, dispatcher, request, agent => WriteAgentResponseAsync(agent, request));
        AssertErrorResponse(echo.Response!, ProtocolErrorCode.UnknownMessageType, "req-1", "request type echoed as an answer");

        var set = ProtectionSetMessage.Create("req-2", "obs_profile", true, false, true, ProtectionSetSource.AutomaticMode);
        DispatchResult setEcho = await ExchangeAsync(pipeName, dispatcher, request, agent => WriteAgentResponseAsync(agent, set));
        AssertErrorResponse(setEcho.Response!, ProtocolErrorCode.UnknownMessageType, "req-1", "protection.set sent as an answer");
    }

    private static async Task NamedPipeDispatcher_ReplacesUnreadableAgentAnswerWithLocalError()
    {
        ProtocolMessage request = CreateSensitiveMessage("req-1");

        (byte[] Payload, ProtocolErrorCode Code, string Label)[] cases =
        [
            (Encoding.UTF8.GetBytes("{"), ProtocolErrorCode.InvalidJson, "invalid JSON"),
            ([0xFF, 0xFE, 0xFD], ProtocolErrorCode.InvalidJson, "invalid UTF-8"),
            (Encoding.UTF8.GetBytes(
                """{"schemaVersion":1,"type":"protection.status","requestId":"req-1","overall":"unavailable","camera":"unavailable","screen":"unavailable","audio":"unavailable","details":[]}"""),
                ProtocolErrorCode.UnsupportedProtocolVersion,
                "unsupported schema version"),
            (Encoding.UTF8.GetBytes(
                """{"schemaVersion":2,"type":"protection.status","requestId":"req-1","overall":"protected","camera":"unavailable","screen":"unavailable","audio":"protected","details":[]}"""),
                ProtocolErrorCode.InvalidSchema,
                "status that contradicts its own channels"),
            (Encoding.UTF8.GetBytes(
                """{"schemaVersion":2,"type":"protocol.error","requestId":"req-1","code":"invalid_schema","message":"Text from the Agent"}"""),
                ProtocolErrorCode.InvalidSchema,
                "protocol.error with a message outside the catalog"),
            (Encoding.UTF8.GetBytes(
                """{"schemaVersion":2,"type":"protection.status","requestId":"req-1","frame":1}"""),
                ProtocolErrorCode.ForbiddenContent,
                "forbidden media field"),
            (Encoding.UTF8.GetBytes(
                """{"schemaVersion":2,"type":"execute_shell","requestId":"req-1"}"""),
                ProtocolErrorCode.UnknownMessageType,
                "type outside the contract"),
        ];

        foreach ((byte[] payload, ProtocolErrorCode code, string label) in cases)
        {
            string pipeName = CreateTestPipeName();
            NamedPipeDispatcher caseDispatcher = CreateDispatcher(pipeName, TimeSpan.FromSeconds(2));
            DispatchResult result = await ExchangeAsync(
                pipeName,
                caseDispatcher,
                request,
                agent => TransportFraming.WriteFrameAsync(agent, payload));

            AssertEqual(DispatchStatus.Delivered, result.Status, $"{label}: answered locally");
            AssertErrorResponse(result.Response!, code, "req-1", label);
        }
    }

    private static async Task NamedPipeDispatcher_DiscardsPartialFrameAsAgentUnavailable()
    {
        ProtocolMessage request = CreateSensitiveMessage("req-1");

        byte[] oversized = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(oversized, (uint)ProtocolConstants.MaxMessageSizeBytes + 1);

        (byte[] Frame, string Label)[] cases =
        [
            ([5, 0], "truncated length prefix"),
            ([10, 0, 0, 0, 1, 2, 3, 4], "truncated payload"),
            (oversized, "declared length above the contract limit"),
        ];

        foreach ((byte[] frame, string label) in cases)
        {
            // The server sends the bytes and then closes, because the exchange handler ends.
            string pipeName = CreateTestPipeName();
            NamedPipeDispatcher dispatcher = CreateDispatcher(pipeName, TimeSpan.FromSeconds(2));
            DispatchResult result = await ExchangeAsync(
                pipeName,
                dispatcher,
                request,
                async agent =>
                {
                    await agent.WriteAsync(frame, 0, frame.Length, CancellationToken.None);
                    await agent.FlushAsync(CancellationToken.None);
                });

            AssertEqual(DispatchStatus.AgentUnavailable, result.Status, $"{label}: status");
            AssertTrue(result.Response is null, $"{label}: a partial or invalid frame yields no answer");
        }
    }

    private static async Task NamedPipeDispatcher_DoesNotWriteToUnverifiedServer()
    {
        string pipeName = CreateTestPipeName();
        using NamedPipeServerStream server = CreateAgentServer(pipeName);
        var log = new List<string>();
        NamedPipeDispatcher dispatcher = CreateDispatcher(
            pipeName,
            TimeSpan.FromSeconds(2),
            Path.Combine(AppContext.BaseDirectory, "NotTheAgent.exe"),
            log.Add);

        Task<DispatchResult> dispatch = dispatcher.DispatchAsync(CreateSensitiveMessage("req-1"), CancellationToken.None);
        await WithinPipeTestTimeout(server.WaitForConnectionAsync());

        // The server reads first: a client that had trusted it would have sent the request by now.
        AssertEqual(
            0,
            await WithinPipeTestTimeout(server.ReadAsync(PipeReadBuffer).AsTask()),
            "nothing is written to a server that is not the expected Agent; the client only closes");

        DispatchResult result = await WithinPipeTestTimeout(dispatch);
        AssertEqual(DispatchStatus.AgentUnavailable, result.Status, "unverified server status");
        AssertTrue(result.Response is null, "unverified server has no response");
        AssertTrue(
            log.Contains("agent server rejected: ImagePathMismatch", StringComparer.Ordinal),
            "the rejection is reported by its reason code");
    }

    private static async Task NamedPipeDispatcher_CallerCancellationPropagatesAndClosesPipe()
    {
        string pipeName = CreateTestPipeName();
        using NamedPipeServerStream server = CreateAgentServer(pipeName);
        NamedPipeDispatcher dispatcher = CreateDispatcher(pipeName, TimeSpan.FromSeconds(2));
        using var cancellation = new CancellationTokenSource();

        Task<DispatchResult> dispatch = dispatcher.DispatchAsync(CreateSensitiveMessage("req-cancel"), cancellation.Token);
        await WithinPipeTestTimeout(server.WaitForConnectionAsync());
        await WithinPipeTestTimeout(ReadRequestAsync(server)); // The Agent has the request and does not answer.

        cancellation.Cancel();
        await AssertThrowsAsync<OperationCanceledException>(() => dispatch, "caller cancellation propagates");
        AssertEqual(
            0,
            await WithinPipeTestTimeout(server.ReadAsync(PipeReadBuffer).AsTask()),
            "the pending pipe work was cancelled and the pipe closed");
    }

    private static Task NamedPipeDispatcher_RejectsConnectTimeoutOutsideBudget()
    {
        (string userSid, int sessionId) = CurrentUserScope;
        var verifier = new ServerProcessVerifier(ThisProcessImagePath, userSid, sessionId);
        string pipeName = CreateTestPipeName();

        AssertThrows<ArgumentOutOfRangeException>(
            () => _ = new NamedPipeDispatcher(pipeName, verifier, TimeSpan.FromSeconds(3)),
            "connection timeout above 2 s rejected");
        AssertThrows<ArgumentOutOfRangeException>(
            () => _ = new NamedPipeDispatcher(pipeName, verifier, TimeSpan.Zero),
            "zero connection timeout rejected");
        AssertThrows<ArgumentNullException>(
            () => _ = new NamedPipeDispatcher(pipeName, null!),
            "null verifier rejected");
        AssertThrows<ArgumentException>(
            () => _ = new NamedPipeDispatcher(string.Empty, verifier),
            "empty pipe name rejected");
        return Task.CompletedTask;
    }

    // HostProtocolLoop over the Named Pipe

    private static async Task HostProtocolLoop_RejectsResponseTypedInputWithoutDispatching()
    {
        var input = new MemoryStream();
        await WriteMessageFrameAsync(input, CreateStatusResponse("req-status-input"));
        await WriteMessageFrameAsync(input, ProtocolErrorMessage.Create("req-error-input", ProtocolErrorCode.InvalidJson));
        await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-ok"));
        input.Position = 0;

        var output = new MemoryStream();
        var dispatcher = new RecordingDispatcher(
            (message, _) => Task.FromResult(DispatchResult.Delivered(CreateStatusResponse(message.RequestId!))));

        HostLoopExit exit = await HostProtocolLoop.RunAsync(
            input,
            output,
            dispatcher,
            HostProtocolLoopOptions.Default,
            CancellationToken.None);

        AssertEqual(HostLoopExit.CleanEof, exit, "the loop continues after response-typed input");
        AssertEqual(2, dispatcher.Messages.Count, "only the request reaches the dispatcher, then the page is left");
        AssertEqual("req-ok", dispatcher.Messages[0].RequestId, "the request is forwarded");

        List<ProtocolMessage> responses = await ReadAllMessagesAsync(output);
        AssertEqual(3, responses.Count, "one response per input frame");
        AssertErrorResponse(responses[0], ProtocolErrorCode.UnknownMessageType, "req-status-input", "status sent as input");
        AssertErrorResponse(responses[1], ProtocolErrorCode.UnknownMessageType, "req-error-input", "protocol.error sent as input");
        AssertTrue(responses[2] is ProtectionStatusMessage, "the valid request gets its status");
        AssertEqual("req-ok", responses[2].RequestId, "the valid response request ID");
    }

    private static async Task HostProtocolLoop_DoesNotRepeatEarlierProtectedState()
    {
        var input = new MemoryStream();
        await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-first"));
        await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-second"));
        input.Position = 0;

        var dispatcher = new RecordingDispatcher((message, _) => Task.FromResult(
            message.RequestId == "req-first"
                ? DispatchResult.Delivered(CreateStatusResponse("req-first"))
                : DispatchResult.AgentUnavailable()));
        var output = new MemoryStream();

        HostLoopExit exit = await HostProtocolLoop.RunAsync(
            input,
            output,
            dispatcher,
            HostProtocolLoopOptions.Default,
            CancellationToken.None);

        AssertEqual(HostLoopExit.CleanEof, exit, "the loop continues after the Agent goes away");
        List<ProtocolMessage> responses = await ReadAllMessagesAsync(output);
        AssertEqual(2, responses.Count, "one response per request");
        AssertTrue(responses[0] is ProtectionStatusMessage, "first response is a status");
        AssertEqual(ProtectionState.PartiallyProtected, ((ProtectionStatusMessage)responses[0]).Overall, "first response from the Agent");
        AssertAgentUnavailableResponse(responses[1], "req-second", "second response without an Agent");
    }

    private static async Task HostProtocolLoop_ReplacesInvalidAgentAnswerWithLocalError()
    {
        var input = new MemoryStream();
        await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-1"));
        await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-2"));
        await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-3"));
        input.Position = 0;

        // A dispatcher that hands over answers which are not valid responses to their request.
        var dispatcher = new RecordingDispatcher((message, _) => Task.FromResult<DispatchResult>(message.RequestId switch
        {
            "req-1" => DispatchResult.Delivered(CreateStatusResponse("another-request")),
            "req-2" => DispatchResult.Delivered(message),
            _ => DispatchResult.Delivered(ProtocolErrorMessage.Create(null, ProtocolErrorCode.InvalidJson)),
        }));
        var output = new MemoryStream();

        HostLoopExit exit = await HostProtocolLoop.RunAsync(
            input,
            output,
            dispatcher,
            HostProtocolLoopOptions.Default,
            CancellationToken.None);

        AssertEqual(HostLoopExit.CleanEof, exit, "the loop continues after invalid Agent answers");
        List<ProtocolMessage> responses = await ReadAllMessagesAsync(output);
        AssertEqual(3, responses.Count, "one response per request");
        AssertErrorResponse(responses[0], ProtocolErrorCode.InvalidRequestId, "req-1", "answer for another request ID");
        AssertErrorResponse(responses[1], ProtocolErrorCode.UnknownMessageType, "req-2", "request type given as an answer");
        AssertErrorResponse(responses[2], ProtocolErrorCode.InvalidRequestId, "req-3", "answer without a request ID");
    }

    private static async Task HostProtocolLoop_RejectsDispatchTimeoutOutsideBudget()
    {
        await AssertThrowsAsync<ArgumentOutOfRangeException>(
            () => HostProtocolLoop.RunAsync(
                new MemoryStream(),
                new MemoryStream(),
                new RecordingDispatcher(),
                new HostProtocolLoopOptions { DispatchTimeout = HostProtocolLoopOptions.MaxDispatchTimeout + TimeSpan.FromSeconds(1) },
                CancellationToken.None),
            "dispatch timeout above 5 s rejected");
        await AssertThrowsAsync<ArgumentOutOfRangeException>(
            () => HostProtocolLoop.RunAsync(
                new MemoryStream(),
                new MemoryStream(),
                new RecordingDispatcher(),
                new HostProtocolLoopOptions { DispatchTimeout = TimeSpan.Zero },
                CancellationToken.None),
            "zero dispatch timeout rejected");
    }

    private static async Task HostProtocolLoop_DispatchTimeoutCancelsPipeWorkAndAnswersUnavailable()
    {
        string pipeName = CreateTestPipeName();
        using NamedPipeServerStream server = CreateAgentServer(pipeName);
        NamedPipeDispatcher dispatcher = CreateDispatcher(pipeName, TimeSpan.FromSeconds(2));

        var input = new MemoryStream();
        await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-pipe-timeout"));
        input.Position = 0;
        var output = new MemoryStream();
        var options = new HostProtocolLoopOptions { DispatchTimeout = TimeSpan.FromMilliseconds(300) };
        Stopwatch stopwatch = Stopwatch.StartNew();

        Task<HostLoopExit> loop = HostProtocolLoop.RunAsync(input, output, dispatcher, options, CancellationToken.None);
        await WithinPipeTestTimeout(server.WaitForConnectionAsync());
        ProtocolMessage received = await WithinPipeTestTimeout(ReadRequestAsync(server));
        AssertEqual("req-pipe-timeout", received.RequestId, "the request reaches the Agent");

        // The Agent never answers. The loop must cancel the pending read and close the pipe.
        AssertEqual(
            0,
            await WithinPipeTestTimeout(server.ReadAsync(PipeReadBuffer).AsTask()),
            "the pending pipe read was cancelled and the pipe closed");

        HostLoopExit exit = await WithinPipeTestTimeout(loop);
        stopwatch.Stop();

        AssertEqual(HostLoopExit.CleanEof, exit, "the loop continues after a dispatch timeout");
        AssertTrue(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(250), "the dispatch waited for its budget");
        List<ProtocolMessage> responses = await ReadAllMessagesAsync(output);
        AssertEqual(1, responses.Count, "one response for the timed-out request");
        AssertAgentUnavailableResponse(responses[0], "req-pipe-timeout", "dispatch timeout response");
    }

    private static async Task HostProtocolLoop_CallerCancellationCancelsPipeWorkAndWritesNothing()
    {
        string pipeName = CreateTestPipeName();
        using NamedPipeServerStream server = CreateAgentServer(pipeName);
        NamedPipeDispatcher dispatcher = CreateDispatcher(pipeName, TimeSpan.FromSeconds(2));

        var input = new MemoryStream();
        await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-caller-cancel"));
        input.Position = 0;
        var output = new MemoryStream();
        using var cancellation = new CancellationTokenSource();

        Task<HostLoopExit> loop = HostProtocolLoop.RunAsync(input, output, dispatcher, HostProtocolLoopOptions.Default, cancellation.Token);
        await WithinPipeTestTimeout(server.WaitForConnectionAsync());
        await WithinPipeTestTimeout(ReadRequestAsync(server)); // The Agent has the request and does not answer.

        // The caller cancels while the loop waits for the Agent. This is not a timeout: no status is written.
        cancellation.Cancel();
        await AssertThrowsAsync<OperationCanceledException>(() => loop, "caller cancellation propagates");
        AssertEqual(0L, output.Length, "caller cancellation writes no response");
        AssertEqual(
            0,
            await WithinPipeTestTimeout(server.ReadAsync(PipeReadBuffer).AsTask()),
            "the pipe work was cancelled and the pipe closed");
    }

    private static Task NativeMessageFraming_SizeLimitMatchesContractsAndTransport()
    {
        AssertEqual(16 * 1024, NativeMessageFraming.MaxMessageSizeBytes, "Native Messaging payload limit");
        AssertEqual(ProtocolConstants.MaxMessageSizeBytes, NativeMessageFraming.MaxMessageSizeBytes, "limit equals the contract limit");
        AssertEqual(TransportFraming.MaxMessageSizeBytes, NativeMessageFraming.MaxMessageSizeBytes, "limit equals the shared framing limit");
        return Task.CompletedTask;
    }

    // Pipe test helpers

    /// <summary>A pipe name unique to one test, so tests never share a pipe or meet a real Agent pipe.</summary>
    private static string CreateTestPipeName()
    {
        return $"CueBlind.Test.{Guid.NewGuid():N}";
    }

    private static string ThisProcessImagePath
    {
        get
        {
            string? path = Environment.ProcessPath;
            AssertTrue(path is not null, "the test process image path is available");
            return path!;
        }
    }

    private static (string UserSid, int SessionId) CurrentUserScope
    {
        get
        {
            AssertTrue(
                PipeNameResolver.TryGetCurrentUserScope(out string userSid, out int sessionId),
                "the current user SID and session ID are available");
            return (userSid, sessionId);
        }
    }

    /// <summary>
    /// A dispatcher that accepts the test process as the Agent, unless another expected image path is given.
    /// </summary>
    private static NamedPipeDispatcher CreateDispatcher(
        string pipeName,
        TimeSpan connectTimeout,
        string? expectedImagePath = null,
        Action<string>? log = null)
    {
        (string userSid, int sessionId) = CurrentUserScope;
        return new NamedPipeDispatcher(
            pipeName,
            new ServerProcessVerifier(expectedImagePath ?? ThisProcessImagePath, userSid, sessionId),
            connectTimeout,
            log);
    }

    /// <summary>The only instance of a test pipe, with the options the Agent server uses.</summary>
    private static NamedPipeServerStream CreateAgentServer(string pipeName)
    {
        return new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096);
    }

    /// <summary>
    /// Runs one exchange: the dispatcher connects to a fresh test server, <paramref name="agent"/> handles the
    /// request, and the server is closed afterwards.
    /// </summary>
    private static async Task<DispatchResult> ExchangeAsync(
        string pipeName,
        NamedPipeDispatcher dispatcher,
        ProtocolMessage request,
        Func<NamedPipeServerStream, Task> agent)
    {
        using NamedPipeServerStream server = CreateAgentServer(pipeName);
        Task<DispatchResult> dispatch = dispatcher.DispatchAsync(request, CancellationToken.None);
        await WithinPipeTestTimeout(server.WaitForConnectionAsync());
        await WithinPipeTestTimeout(ReadRequestAsync(server));
        await WithinPipeTestTimeout(agent(server));
        // The handler ending closes the server connection, as a real Agent closes a finished exchange.
        server.Dispose();
        DispatchResult result = await WithinPipeTestTimeout(dispatch);
        return result;
    }

    private static async Task<T> WithinPipeTestTimeout<T>(Task<T> task)
    {
        return await task.WaitAsync(PipeTestTimeout);
    }

    private static async Task WithinPipeTestTimeout(Task task)
    {
        await task.WaitAsync(PipeTestTimeout);
    }

    private static async Task<ProtocolMessage> ReadRequestAsync(Stream agent)
    {
        byte[]? payload = await TransportFraming.ReadFrameAsync(agent);
        AssertTrue(payload is not null, "the Agent received a request frame");
        ProtocolParseResult result = ProtocolCodec.Parse(payload!);
        AssertTrue(result.IsSuccess, "the request frame parses with the contract codec");
        return result.Message!;
    }

    private static async Task WriteAgentResponseAsync(Stream agent, ProtocolMessage message)
    {
        byte[] payload = ProtocolCodec.Serialize(message);
        byte[] frame = new byte[TransportFraming.LengthPrefixBytes + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)payload.Length);
        payload.CopyTo(frame, TransportFraming.LengthPrefixBytes);

        await agent.WriteAsync(frame, 0, frame.Length, CancellationToken.None);
        await agent.FlushAsync(CancellationToken.None);
    }
}
