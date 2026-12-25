using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using CueBlind.Contracts.Ipc;
using CueBlind.Contracts.Policy;
using CueBlind.Contracts.Protection;
using CueBlind.NativeHost;

namespace CueBlind.NativeHost.Tests;

[SupportedOSPlatform("windows")]
internal static partial class Program
{
    private static async Task<int> Main(string[] filters)
    {
        var tests = new (string Name, Func<Task> Run)[]
        {
            (nameof(RoundTrip_KoreanUtf8ByteLength), RoundTrip_KoreanUtf8ByteLength),
            (nameof(RoundTrip_PayloadAtSizeLimit), RoundTrip_PayloadAtSizeLimit),
            (nameof(Read_ConsecutiveFrames), Read_ConsecutiveFrames),
            (nameof(Read_ShortChunks), Read_ShortChunks),
            (nameof(Read_CleanEofReturnsNull), Read_CleanEofReturnsNull),
            (nameof(Read_TruncatedPrefixThrows), Read_TruncatedPrefixThrows),
            (nameof(Read_TruncatedBodyThrows), Read_TruncatedBodyThrows),
            (nameof(Read_OversizedLengthPrefixRejectedBeforeBodyRead), Read_OversizedLengthPrefixRejectedBeforeBodyRead),
            (nameof(Write_OversizedPayloadRejectedBeforeWrite), Write_OversizedPayloadRejectedBeforeWrite),
            (nameof(Write_FlushesAfterFrame), Write_FlushesAfterFrame),
            (nameof(Write_EmptyPayloadWritesZeroPrefixAndFlushes), Write_EmptyPayloadWritesZeroPrefixAndFlushes),
            (nameof(Read_ZeroLengthPrefixReturnsEmptyPayload), Read_ZeroLengthPrefixReturnsEmptyPayload),
            (nameof(NativeMessageFraming_SizeLimitMatchesContractsAndTransport), NativeMessageFraming_SizeLimitMatchesContractsAndTransport),
            (nameof(CallerOrigin_AllowsExactOriginWithOptionalParentWindow), CallerOrigin_AllowsExactOriginWithOptionalParentWindow),
            (nameof(CallerOrigin_RejectsInvalidOriginsAndArguments), CallerOrigin_RejectsInvalidOriginsAndArguments),
            (nameof(CallerOrigin_AllowsFirefoxOnlyWithTheInstalledManifestAndAddonId), CallerOrigin_AllowsFirefoxOnlyWithTheInstalledManifestAndAddonId),
            (nameof(HostProtocolLoop_ForwardsValidRequestAndWritesResponseFrame), HostProtocolLoop_ForwardsValidRequestAndWritesResponseFrame),
            (nameof(HostProtocolLoop_ReportsOpenPagesAsLeftWhenTheConnectionEnds), HostProtocolLoop_ReportsOpenPagesAsLeftWhenTheConnectionEnds),
            (nameof(HostProtocolLoop_RejectsInvalidMessagesAndContinues), HostProtocolLoop_RejectsInvalidMessagesAndContinues),
            (nameof(HostProtocolLoop_RejectsResponseTypedInputWithoutDispatching), HostProtocolLoop_RejectsResponseTypedInputWithoutDispatching),
            (nameof(HostProtocolLoop_HandlesCleanEofAndTruncatedFrame), HostProtocolLoop_HandlesCleanEofAndTruncatedFrame),
            (nameof(HostProtocolLoop_RejectsOversizedFrameWithErrorResponse), HostProtocolLoop_RejectsOversizedFrameWithErrorResponse),
            (nameof(HostProtocolLoop_DispatchTimeoutAnswersUnavailableAndContinues), HostProtocolLoop_DispatchTimeoutAnswersUnavailableAndContinues),
            (nameof(HostProtocolLoop_DispatchTimeoutCancelsPipeWorkAndAnswersUnavailable), HostProtocolLoop_DispatchTimeoutCancelsPipeWorkAndAnswersUnavailable),
            (nameof(HostProtocolLoop_AgentUnavailableAnswersUnavailableAndContinues), HostProtocolLoop_AgentUnavailableAnswersUnavailableAndContinues),
            (nameof(HostProtocolLoop_DoesNotRepeatEarlierProtectedState), HostProtocolLoop_DoesNotRepeatEarlierProtectedState),
            (nameof(HostProtocolLoop_ReplacesInvalidAgentAnswerWithLocalError), HostProtocolLoop_ReplacesInvalidAgentAnswerWithLocalError),
            (nameof(HostProtocolLoop_RejectsDispatchTimeoutOutsideBudget), HostProtocolLoop_RejectsDispatchTimeoutOutsideBudget),
            (nameof(HostProtocolLoop_CancellationPropagates), HostProtocolLoop_CancellationPropagates),
            (nameof(HostProtocolLoop_CallerCancellationCancelsPipeWorkAndWritesNothing), HostProtocolLoop_CallerCancellationCancelsPipeWorkAndWritesNothing),
            (nameof(HostProtocolLoop_DispatcherIOExceptionAnswersUnavailableAndContinues), HostProtocolLoop_DispatcherIOExceptionAnswersUnavailableAndContinues),
            (nameof(HostProtocolLoop_UnexpectedDispatcherExceptionAnswersUnavailableAndContinues), HostProtocolLoop_UnexpectedDispatcherExceptionAnswersUnavailableAndContinues),
            (nameof(HostProtocolLoop_FatalDispatcherExceptionIsNotHiddenAsUnavailable), HostProtocolLoop_FatalDispatcherExceptionIsNotHiddenAsUnavailable),
            (nameof(HostProtocolLoop_WriteFailureReturnsWriteFailed), HostProtocolLoop_WriteFailureReturnsWriteFailed),
            (nameof(NotConnectedDispatcher_ReturnsAgentUnavailableAndHonorsCancellation), NotConnectedDispatcher_ReturnsAgentUnavailableAndHonorsCancellation),
            (nameof(NativeMessageFraming_PreCancelledTokenDoesNotReadOrWrite), NativeMessageFraming_PreCancelledTokenDoesNotReadOrWrite),
            (nameof(NativeMessageFraming_ReadAndWriteCancellation), NativeMessageFraming_ReadAndWriteCancellation),
            (nameof(FirefoxManifests_HaveExactAddonIdAndNoWildcard), FirefoxManifests_HaveExactAddonIdAndNoWildcard),
            (nameof(ManifestTemplate_HasExactAllowedOriginAndNoWildcard), ManifestTemplate_HasExactAllowedOriginAndNoWildcard),
            (nameof(PipeNameResolver_BuildsNameFromUserSessionAndVersion), PipeNameResolver_BuildsNameFromUserSessionAndVersion),
            (nameof(PipeNameResolver_RejectsInvalidScopeFailClosed), PipeNameResolver_RejectsInvalidScopeFailClosed),
            (nameof(PipeNameResolver_CurrentNameMatchesThisUserAndSession), PipeNameResolver_CurrentNameMatchesThisUserAndSession),
            (nameof(ServerProcessVerifier_ChecksOwnerSessionAndImagePath), ServerProcessVerifier_ChecksOwnerSessionAndImagePath),
            (nameof(ServerProcessVerifier_RejectsInvalidScopeArguments), ServerProcessVerifier_RejectsInvalidScopeArguments),
            (nameof(NamedPipeDispatcher_DeliversAgentStatusForMatchingRequestId), NamedPipeDispatcher_DeliversAgentStatusForMatchingRequestId),
            (nameof(NamedPipeDispatcher_ForwardsMatchingAgentProtocolError), NamedPipeDispatcher_ForwardsMatchingAgentProtocolError),
            (nameof(NamedPipeDispatcher_NoPipeServerIsAgentUnavailable), NamedPipeDispatcher_NoPipeServerIsAgentUnavailable),
            (nameof(NamedPipeDispatcher_ConnectTimeoutIsAgentUnavailable), NamedPipeDispatcher_ConnectTimeoutIsAgentUnavailable),
            (nameof(NamedPipeDispatcher_RejectsRequestTypedMessagesWithoutConnecting), NamedPipeDispatcher_RejectsRequestTypedMessagesWithoutConnecting),
            (nameof(NamedPipeDispatcher_ReplacesMismatchedResponseRequestIdWithLocalError), NamedPipeDispatcher_ReplacesMismatchedResponseRequestIdWithLocalError),
            (nameof(NamedPipeDispatcher_ReplacesRequestTypedAgentAnswerWithUnknownMessageType), NamedPipeDispatcher_ReplacesRequestTypedAgentAnswerWithUnknownMessageType),
            (nameof(NamedPipeDispatcher_ReplacesUnreadableAgentAnswerWithLocalError), NamedPipeDispatcher_ReplacesUnreadableAgentAnswerWithLocalError),
            (nameof(NamedPipeDispatcher_DiscardsPartialFrameAsAgentUnavailable), NamedPipeDispatcher_DiscardsPartialFrameAsAgentUnavailable),
            (nameof(NamedPipeDispatcher_DoesNotWriteToUnverifiedServer), NamedPipeDispatcher_DoesNotWriteToUnverifiedServer),
            (nameof(NamedPipeDispatcher_CallerCancellationPropagatesAndClosesPipe), NamedPipeDispatcher_CallerCancellationPropagatesAndClosesPipe),
            (nameof(NamedPipeDispatcher_RejectsConnectTimeoutOutsideBudget), NamedPipeDispatcher_RejectsConnectTimeoutOutsideBudget),
        };

        // Optional name fragments narrow the run, e.g. "dotnet run -- PipeName".
        var selected = tests
            .Where(test => filters.Length == 0 || filters.Any(filter => test.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        int failed = 0;
        foreach (var (name, run) in selected)
        {
            try
            {
                await run();
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        Console.WriteLine($"{selected.Length - failed} passed, {failed} failed, {selected.Length} total");
        return failed == 0 ? 0 : 1;
    }

    private static async Task RoundTrip_KoreanUtf8ByteLength()
    {
        const string text = "로그인 폼이 감지되었습니다";
        byte[] payload = Encoding.UTF8.GetBytes(text);
        AssertTrue(payload.Length > text.Length, "test premise: UTF-8 bytes must outnumber characters");

        var wire = new MemoryStream();
        await NativeMessageFraming.WriteFrameAsync(wire, payload);
        byte[] frame = wire.ToArray();

        AssertTrue(frame.Length == 4 + payload.Length, $"frame length {frame.Length} != {4 + payload.Length}");
        AssertTrue(BinaryPrimitives.ReadUInt32LittleEndian(frame) == (uint)payload.Length, "length prefix is not the UTF-8 byte count");

        using var input = new MemoryStream(frame);
        byte[]? read = await NativeMessageFraming.ReadFrameAsync(input);
        AssertTrue(read is not null && read.AsSpan().SequenceEqual(payload), "payload changed in round trip");
    }

    private static async Task RoundTrip_PayloadAtSizeLimit()
    {
        byte[] payload = new byte[NativeMessageFraming.MaxMessageSizeBytes];
        Random.Shared.NextBytes(payload);

        var wire = new MemoryStream();
        await NativeMessageFraming.WriteFrameAsync(wire, payload);
        using var input = new MemoryStream(wire.ToArray());
        byte[]? read = await NativeMessageFraming.ReadFrameAsync(input);

        AssertTrue(read is not null && read.AsSpan().SequenceEqual(payload), "payload at the size limit was not preserved");
    }

    private static async Task Read_ConsecutiveFrames()
    {
        var wire = new MemoryStream();
        await NativeMessageFraming.WriteFrameAsync(wire, Encoding.UTF8.GetBytes("first"));
        await NativeMessageFraming.WriteFrameAsync(wire, Encoding.UTF8.GetBytes("두 번째"));
        using var input = new MemoryStream(wire.ToArray());

        AssertTrue(await ReadTextAsync(input) == "first", "first frame mismatch");
        AssertTrue(await ReadTextAsync(input) == "두 번째", "second frame mismatch");
        AssertTrue(await NativeMessageFraming.ReadFrameAsync(input) is null, "expected clean EOF after the last frame");
    }

    private static async Task Read_ShortChunks()
    {
        byte[] payload = Encoding.UTF8.GetBytes("짧은 청크");
        var wire = new MemoryStream();
        await NativeMessageFraming.WriteFrameAsync(wire, payload);

        foreach (int maxChunk in new[] { 1, 2, 3 })
        {
            using var input = new ChunkedReadStream(wire.ToArray(), maxChunk);
            byte[]? read = await NativeMessageFraming.ReadFrameAsync(input);
            AssertTrue(read is not null && read.AsSpan().SequenceEqual(payload), $"frame corrupted with {maxChunk}-byte reads");
        }
    }

    private static async Task Read_CleanEofReturnsNull()
    {
        using var input = new MemoryStream();
        AssertTrue(await NativeMessageFraming.ReadFrameAsync(input) is null, "empty stream must be clean EOF");
    }

    private static async Task Read_TruncatedPrefixThrows()
    {
        foreach (int prefixBytes in new[] { 1, 2, 3 })
        {
            using var input = new MemoryStream(new byte[prefixBytes]);
            await AssertThrowsAsync<EndOfStreamException>(() => NativeMessageFraming.ReadFrameAsync(input));
        }
    }

    private static async Task Read_TruncatedBodyThrows()
    {
        var wire = new MemoryStream();
        await NativeMessageFraming.WriteFrameAsync(wire, new byte[10]);

        // 4 prefix bytes + 5 of the 10 declared payload bytes.
        using var input = new MemoryStream(wire.ToArray()[..9]);
        await AssertThrowsAsync<EndOfStreamException>(() => NativeMessageFraming.ReadFrameAsync(input));
    }

    private static async Task Read_OversizedLengthPrefixRejectedBeforeBodyRead()
    {
        foreach (uint declaredLength in new uint[] { NativeMessageFraming.MaxMessageSizeBytes + 1, uint.MaxValue })
        {
            byte[] prefix = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(prefix, declaredLength);
            using var input = new MemoryStream(prefix); // No payload follows.

            // An EndOfStreamException here would mean the payload was read before the length was rejected.
            await AssertThrowsAsync<InvalidDataException>(() => NativeMessageFraming.ReadFrameAsync(input));
        }
    }

    private static async Task Write_OversizedPayloadRejectedBeforeWrite()
    {
        var wire = new MemoryStream();
        await AssertThrowsAsync<ArgumentOutOfRangeException>(
            () => NativeMessageFraming.WriteFrameAsync(wire, new byte[NativeMessageFraming.MaxMessageSizeBytes + 1]));

        AssertTrue(wire.Length == 0, "oversized payload must not write anything, not even the length prefix");
    }

    private static async Task Write_FlushesAfterFrame()
    {
        var wire = new FlushCountingStream();
        await NativeMessageFraming.WriteFrameAsync(wire, Encoding.UTF8.GetBytes("flush"));

        AssertTrue(wire.FlushCalls > 0, "frame was not flushed");
    }

    private static async Task Write_EmptyPayloadWritesZeroPrefixAndFlushes()
    {
        var wire = new FlushCountingStream();
        await NativeMessageFraming.WriteFrameAsync(wire, Array.Empty<byte>());
        byte[] frame = wire.ToArray();

        AssertTrue(frame.Length == 4, $"empty payload frame length {frame.Length} != 4");
        AssertTrue(frame.AsSpan().SequenceEqual(new byte[4]), "empty payload prefix must be 00 00 00 00");
        AssertTrue(wire.FlushCalls > 0, "empty payload frame was not flushed");
    }

    private static async Task Read_ZeroLengthPrefixReturnsEmptyPayload()
    {
        using var input = new MemoryStream(new byte[] { 0, 0, 0, 0 });
        byte[]? read = await NativeMessageFraming.ReadFrameAsync(input);

        AssertTrue(read is not null, "zero-length frame must not be reported as clean EOF");
        AssertTrue(read!.Length == 0, "zero-length frame must return an empty payload");
        AssertTrue(await NativeMessageFraming.ReadFrameAsync(input) is null, "expected clean EOF after the zero-length frame");
    }

    private static async Task<string> ReadTextAsync(Stream stream)
    {
        byte[]? payload = await NativeMessageFraming.ReadFrameAsync(stream);
        AssertTrue(payload is not null, "expected a frame but got clean EOF");
        return Encoding.UTF8.GetString(payload!);
    }

    private static Task CallerOrigin_AllowsExactOriginWithOptionalParentWindow()
    {
        string origin = CallerOriginValidator.AllowedOrigin;
        AssertTrue(CallerOriginValidator.IsAllowed([origin]), "exact origin accepted");
        AssertTrue(CallerOriginValidator.IsAllowed([origin, "--parent-window=0"]), "origin + parent-window 0 accepted");
        AssertTrue(
            CallerOriginValidator.IsAllowed([origin, "--parent-window=1234567890123456789"]),
            "origin + decimal handle accepted");
        return Task.CompletedTask;
    }

    private static Task CallerOrigin_RejectsInvalidOriginsAndArguments()
    {
        string origin = CallerOriginValidator.AllowedOrigin;
        string[][] rejectedArguments =
        [
            [],
            ["chrome-extension://abcdefghijklmnopabcdefghijklmnop/"],
            ["chrome-extension://" + new string('a', 32) + "/"],
            ["chrome-extension://*/"],
            ["chrome-extension://geademnohkliapiojhbpflfchfbnnjpl"],
            ["--parent-window=0", origin],
            [origin, origin],
            [origin, "--parent-window=1", "--parent-window=2"],
            [origin, "--parent-window="],
            [origin, "--parent-window=abc"],
            [origin, "--parent-window=-1"],
            [origin, "--parent-window=+1"],
            [origin, "--parent-window=0x10"],
            [origin, "--parent-window= 1"],
            [origin, "--parent-window=1 "],
            [origin, "--other=1"],
            [origin, "extra"],
            [origin, null!],
        ];

        foreach (string[] arguments in rejectedArguments)
        {
            AssertTrue(
                !CallerOriginValidator.IsAllowed(arguments),
                $"arguments should be rejected: [{string.Join(", ", arguments.Select(a => a ?? "<null>"))}]");
        }

        AssertThrows<ArgumentNullException>(
            () => CallerOriginValidator.IsAllowed(null!),
            "null argument list rejected");
        return Task.CompletedTask;
    }

    private static Task CallerOrigin_AllowsFirefoxOnlyWithTheInstalledManifestAndAddonId()
    {
        const string Folder = @"C:\Users\someone\AppData\Local\Programs\CueBlind";
        const string Id = CallerOriginValidator.AllowedFirefoxAddonId;
        const string File = CallerOriginValidator.FirefoxManifestFileName;
        const string Manifest = Folder + @"\" + File;
        const string Origin = CallerOriginValidator.AllowedOrigin;

        AssertTrue(CallerOriginValidator.IsAllowed([Manifest, Id], Manifest), "installed manifest and add-on ID");
        AssertTrue(CallerOriginValidator.IsAllowed([Manifest.ToUpperInvariant(), Id], Manifest), "Windows ignores the case of a path");
        AssertTrue(
            CallerOriginValidator.IsAllowed([Path.Combine(AppContext.BaseDirectory, File), Id]),
            "by default the manifest next to the NativeHost");
        AssertTrue(CallerOriginValidator.IsAllowed([Origin, "--parent-window=0"], Manifest), "Chrome as before");

        string[][] rejectedArguments =
        [
            // Another add-on.
            [Manifest, "other@example.com"],
            [Manifest, Id.ToUpperInvariant()],
            [Manifest, "*"],
            [Manifest, "*@isnoa.github.io"],
            [Manifest, Id + " "],
            [Manifest, ""],
            [Manifest, null!],
            // Another manifest.
            [Folder + @"\com.cueblind.native_host.json", Id],
            [@"C:\Temp\" + File, Id],
            [@"D" + Manifest[1..], Id],
            [Folder, Id],
            ["*", Id],
            ["", Id],
            [null!, Id],
            // Not the path as it was registered, although some of these lead to the same file.
            [File, Id],
            [@".\" + File, Id],
            [@"C:" + File, Id],
            [Manifest[2..], Id],
            [Folder + @"\extension\..\" + File, Id],
            [Folder + @"\.\" + File, Id],
            [Folder + @"\\" + File, Id],
            [Manifest.Replace('\\', '/'), Id],
            [@"\\?\" + Manifest, Id],
            [@"\\localhost\C$" + Manifest[2..], Id],
            [Manifest + ".", Id],
            [Manifest + " ", Id],
            [Manifest + "::$DATA", Id],
            [Manifest + "\0", Id],
            [Manifest + @"\", Id],
            ["\"" + Manifest + "\"", Id],
            ["file:///" + Manifest.Replace('\\', '/'), Id],
            // Order and number.
            [Id, Manifest],
            [Manifest],
            [Id],
            [Manifest, Id, "extra"],
            [Manifest, Id, "--parent-window=0"],
            [Manifest, Id, Id],
            // Parts of both browsers.
            [Origin, Id],
            [Manifest, Origin],
            [Manifest, "--parent-window=0"],
        ];
        foreach (string[] arguments in rejectedArguments)
        {
            AssertTrue(
                !CallerOriginValidator.IsAllowed(arguments, Manifest),
                $"arguments should be rejected: [{string.Join(", ", arguments.Select(a => a ?? "<null>"))}]");
        }

        AssertTrue(!CallerOriginValidator.IsAllowed([Manifest, Id]), "a manifest that is not next to the NativeHost");
        return Task.CompletedTask;
    }

    private static Task FirefoxManifests_HaveExactAddonIdAndNoWildcard()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        foreach ((string file, string host) in new[]
        {
            (Path.Combine("installer", CallerOriginValidator.FirefoxManifestFileName), "CueBlind.NativeHost.exe"),
            (Path.Combine("src", "CueBlind.NativeHost", "native-messaging", "com.cueblind.native_host.firefox.manifest.template.json"), "__NATIVE_HOST_EXE__"),
        })
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, file)));
            JsonElement root = document.RootElement;
            AssertEqual("com.cueblind.native_host", root.GetProperty("name").GetString(), "host name");
            AssertEqual("stdio", root.GetProperty("type").GetString(), "type");
            AssertEqual(host, root.GetProperty("path").GetString(), "path");
            AssertTrue(!root.TryGetProperty("allowed_origins", out _), "nothing for Chrome");
            AssertTrue(
                root.GetProperty("allowed_extensions").EnumerateArray().Select(element => element.GetString())
                    .SequenceEqual([CallerOriginValidator.AllowedFirefoxAddonId]),
                "exact add-on ID only");
        }

        return Task.CompletedTask;
    }

    private static async Task HostProtocolLoop_ForwardsValidRequestAndWritesResponseFrame()
    {
        var input = new MemoryStream();
        await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-valid"));
        input.Position = 0;
        var output = new MemoryStream();
        var dispatcher = new RecordingDispatcher(
            (_, _) => Task.FromResult(DispatchResult.Delivered(CreateStatusResponse("req-valid"))));

        HostLoopExit exit = await HostProtocolLoop.RunAsync(
            input,
            output,
            dispatcher,
            HostProtocolLoopOptions.Default,
            CancellationToken.None);

        AssertEqual(HostLoopExit.CleanEof, exit, "loop exit");
        AssertEqual(2, dispatcher.Messages.Count, "the message, and that the page was left");
        AssertTrue(dispatcher.Messages[0] is SensitiveContextDetectedMessage, "request message forwarded");

        List<ProtocolMessage> responses = await ReadAllMessagesAsync(output);
        AssertEqual(1, responses.Count, "one response frame written");
        AssertTrue(responses[0] is ProtectionStatusMessage, "response frame type");
        var status = (ProtectionStatusMessage)responses[0];
        AssertEqual("req-valid", status.RequestId, "response request ID");
        AssertEqual(ProtectionState.PartiallyProtected, status.Overall, "response overall");
        AssertEqual(ProtectionState.Protected, status.Audio, "response audio");
        AssertEqual(ProtectionState.AttentionRequired, status.Camera, "response video");
        AssertTrue(status.Details.SequenceEqual(["video_output_not_configured"]), "response details");
    }

    private static async Task HostProtocolLoop_ReportsOpenPagesAsLeftWhenTheConnectionEnds()
    {
        var shown = new SensitiveContextSignals(false, true, false);
        var none = new SensitiveContextSignals(false, false, false);
        foreach (bool truncated in new[] { false, true })
        {
            var input = new MemoryStream();
            await WriteMessageFrameAsync(input, SensitiveContextDetectedMessage.Create("r1", shown, "https://a.example"));
            await WriteMessageFrameAsync(input, SensitiveContextDetectedMessage.Create("r2", shown, "https://b.example"));
            await WriteMessageFrameAsync(input, SensitiveContextDetectedMessage.Create("r3", none, "https://a.example") with { Extension = new("1.2.3") });
            if (truncated)
            {
                input.WriteByte(1);
            }

            input.Position = 0;
            var output = new MemoryStream();
            var dispatcher = new RecordingDispatcher();
            await HostProtocolLoop.RunAsync(
                input, output, dispatcher, HostProtocolLoopOptions.Default, CancellationToken.None);

            AssertEqual(4, dispatcher.Messages.Count, "one more message for the page that was still open");
            var left = (SensitiveContextDetectedMessage)dispatcher.Messages[3];
            AssertEqual("https://b.example", left.Origin, "origin");
            AssertEqual(DetectionConfidence.None, left.Confidence, "left");
            AssertEqual(new ExtensionInfo("1.2.3"), left.Extension, "still the same extension");
            AssertEqual(3, (await ReadAllMessagesAsync(output)).Count, "nothing extra is written to Chrome");
        }
    }

    private static async Task HostProtocolLoop_RejectsInvalidMessagesAndContinues()
    {
        var input = new MemoryStream();
        await WriteRawFrameAsync(input, Encoding.UTF8.GetBytes("{"));
        await WriteRawFrameAsync(
            input,
            Encoding.UTF8.GetBytes(
                """{"schemaVersion":2,"type":"sensitive_context.detected","requestId":"req-schema","signals":{"urlKeywordMatched":false,"passwordInputPresent":false,"authFormHintPresent":false},"confidence":"none","extra":true}"""));
        await WriteRawFrameAsync(
            input,
            Encoding.UTF8.GetBytes(
                """{"schemaVersion":1,"type":"sensitive_context.detected","requestId":"req-version","signals":{"urlKeywordMatched":false,"passwordInputPresent":false,"authFormHintPresent":false},"confidence":"none"}"""));
        await WriteRawFrameAsync(
            input,
            Encoding.UTF8.GetBytes(
                """{"schemaVersion":2,"type":"execute_shell","requestId":"req-type"}"""));
        await WriteRawFrameAsync(
            input,
            Encoding.UTF8.GetBytes(
                """{"schemaVersion":2,"type":"sensitive_context.detected","requestId":"bad id","signals":{"urlKeywordMatched":false,"passwordInputPresent":false,"authFormHintPresent":false},"confidence":"none"}"""));
        await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-good"));
        await WriteMessageFrameAsync(input, ProtectionQueryMessage.Create("req-query"));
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

        AssertEqual(HostLoopExit.CleanEof, exit, "loop continues after invalid messages");
        AssertEqual(3, dispatcher.Messages.Count, "only valid requests reach dispatcher, then the page is left");
        AssertEqual("req-good", dispatcher.Messages[0].RequestId, "valid request forwarded");
        AssertTrue(dispatcher.Messages[1] is ProtectionQueryMessage, "status query forwarded");

        List<ProtocolMessage> responses = await ReadAllMessagesAsync(output);
        AssertEqual(7, responses.Count, "all error responses plus valid responses written");

        AssertErrorResponse(responses[0], ProtocolErrorCode.InvalidJson, null, "invalid JSON");
        AssertErrorResponse(responses[1], ProtocolErrorCode.InvalidSchema, "req-schema", "invalid schema");
        AssertErrorResponse(responses[2], ProtocolErrorCode.UnsupportedProtocolVersion, "req-version", "version mismatch");
        AssertErrorResponse(responses[3], ProtocolErrorCode.UnknownMessageType, "req-type", "unknown message type");
        AssertErrorResponse(responses[4], ProtocolErrorCode.InvalidRequestId, null, "invalid request ID");
        AssertTrue(responses[5] is ProtectionStatusMessage, "valid response follows errors");
        AssertEqual("req-good", responses[5].RequestId, "valid response request ID");
    }

    private static async Task HostProtocolLoop_HandlesCleanEofAndTruncatedFrame()
    {
        var emptyOutput = new MemoryStream();
        HostLoopExit eofExit = await HostProtocolLoop.RunAsync(
            new MemoryStream(),
            emptyOutput,
            new RecordingDispatcher(),
            HostProtocolLoopOptions.Default,
            CancellationToken.None);
        AssertEqual(HostLoopExit.CleanEof, eofExit, "empty input is clean EOF");
        AssertEqual(0L, emptyOutput.Length, "clean EOF writes nothing");

        byte[][] truncatedFrames =
        [
            [1],
            [1, 0, 0, 0],
            [0, 0],
        ];
        foreach (byte[] truncated in truncatedFrames)
        {
            var output = new MemoryStream();
            HostLoopExit exit = await HostProtocolLoop.RunAsync(
                new MemoryStream(truncated),
                output,
                new RecordingDispatcher(),
                HostProtocolLoopOptions.Default,
                CancellationToken.None);
            AssertEqual(HostLoopExit.TruncatedFrame, exit, "truncated frame exit");
            AssertEqual(0L, output.Length, "truncated frame writes nothing");
        }
    }

    private static async Task HostProtocolLoop_RejectsOversizedFrameWithErrorResponse()
    {
        byte[] prefix = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(prefix, (uint)NativeMessageFraming.MaxMessageSizeBytes + 1);
        var output = new MemoryStream();

        HostLoopExit exit = await HostProtocolLoop.RunAsync(
            new MemoryStream(prefix),
            output,
            new RecordingDispatcher(),
            HostProtocolLoopOptions.Default,
            CancellationToken.None);

        AssertEqual(HostLoopExit.FrameTooLarge, exit, "oversized frame exit");
        List<ProtocolMessage> responses = await ReadAllMessagesAsync(output);
        AssertEqual(1, responses.Count, "oversized frame error response");
        AssertErrorResponse(responses[0], ProtocolErrorCode.MessageTooLarge, null, "oversized frame error code");
    }

    private static async Task HostProtocolLoop_DispatchTimeoutAnswersUnavailableAndContinues()
    {
        var input = new MemoryStream();
        await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-timeout"));
        await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-after-timeout"));
        input.Position = 0;

        // Stalls until its token is cancelled, the way a pipe read waiting for the Agent does.
        int dispatches = 0;
        int cancelledDispatches = 0;
        var dispatcher = new RecordingDispatcher(async (_, token) =>
        {
            dispatches++;
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException)
            {
                cancelledDispatches++;
                throw;
            }

            return DispatchResult.AgentUnavailable();
        });
        var options = new HostProtocolLoopOptions { DispatchTimeout = TimeSpan.FromMilliseconds(50) };
        var output = new MemoryStream();

        HostLoopExit exit = await HostProtocolLoop.RunAsync(
            input,
            output,
            dispatcher,
            options,
            CancellationToken.None);

        AssertEqual(HostLoopExit.CleanEof, exit, "the loop continues after a dispatch timeout");
        AssertEqual(3, dispatches, "both requests were dispatched, then the page is left");
        AssertEqual(3, cancelledDispatches, "each timed-out dispatch was cancelled through its token");
        List<ProtocolMessage> responses = await ReadAllMessagesAsync(output);
        AssertEqual(2, responses.Count, "one unavailable response per request");
        AssertAgentUnavailableResponse(responses[0], "req-timeout", "timed-out request response");
        AssertAgentUnavailableResponse(responses[1], "req-after-timeout", "request after the timeout");
    }

    private static async Task HostProtocolLoop_CancellationPropagates()
    {
        using (var preCancelled = new CancellationTokenSource())
        {
            preCancelled.Cancel();
            var input = new MemoryStream();
            await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-pre-cancel"));
            input.Position = 0;

            await AssertThrowsAsync<OperationCanceledException>(
                () => HostProtocolLoop.RunAsync(
                    input,
                    new MemoryStream(),
                    new RecordingDispatcher(),
                    HostProtocolLoopOptions.Default,
                    preCancelled.Token),
                "pre-cancelled loop");
        }

        using (var readCancellation = new CancellationTokenSource())
        {
            Task<HostLoopExit> readTask = HostProtocolLoop.RunAsync(
                new BlockingReadStream(),
                new MemoryStream(),
                new RecordingDispatcher(),
                HostProtocolLoopOptions.Default,
                readCancellation.Token);
            readCancellation.Cancel();
            await AssertThrowsAsync<OperationCanceledException>(() => readTask, "read cancellation");
        }

        using (var dispatchCancellation = new CancellationTokenSource())
        {
            var input = new MemoryStream();
            await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-dispatch-cancel"));
            input.Position = 0;

            var dispatchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var dispatcher = new RecordingDispatcher(async (_, token) =>
            {
                dispatchStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return DispatchResult.AgentUnavailable();
            });

            Task<HostLoopExit> loopTask = HostProtocolLoop.RunAsync(
                input,
                new MemoryStream(),
                dispatcher,
                HostProtocolLoopOptions.Default,
                dispatchCancellation.Token);
            await dispatchStarted.Task;
            dispatchCancellation.Cancel();
            await AssertThrowsAsync<OperationCanceledException>(() => loopTask, "dispatch cancellation");
        }
    }

    private static async Task HostProtocolLoop_DispatcherIOExceptionAnswersUnavailableAndContinues()
    {
        var input = new MemoryStream();
        await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-io-error"));
        await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-after-io-error"));
        input.Position = 0;
        var output = new MemoryStream();

        var dispatcher = new RecordingDispatcher((message, _) =>
            message.RequestId == "req-io-error"
                ? Task.FromException<DispatchResult>(new IOException("io failure secret path"))
                : Task.FromResult(DispatchResult.Delivered(CreateStatusResponse("req-after-io-error"))));

        TextWriter originalError = Console.Error;
        using var errorWriter = new StringWriter();
        Console.SetError(errorWriter);
        HostLoopExit exit;
        try
        {
            exit = await HostProtocolLoop.RunAsync(
                input,
                output,
                dispatcher,
                HostProtocolLoopOptions.Default,
                CancellationToken.None);
        }
        finally
        {
            Console.SetError(originalError);
        }

        AssertEqual(HostLoopExit.CleanEof, exit, "the loop continues after a dispatcher IOException");
        List<ProtocolMessage> responses = await ReadAllMessagesAsync(output);
        AssertEqual(2, responses.Count, "one response per request after dispatcher IOException");
        AssertAgentUnavailableResponse(responses[0], "req-io-error", "dispatcher IOException response");
        AssertTrue(responses[1] is ProtectionStatusMessage, "the following request is still processed");
        AssertEqual("req-after-io-error", responses[1].RequestId, "following request ID preserved");
        AssertTrue(
            !Encoding.UTF8.GetString(output.ToArray()).Contains("io failure secret path", StringComparison.Ordinal),
            "dispatcher exception message is not exposed");
        string errorText = errorWriter.ToString();
        AssertTrue(errorText.Contains("IOException", StringComparison.Ordinal), "safe diagnostic records the exception type");
        AssertTrue(
            !errorText.Contains("io failure secret path", StringComparison.Ordinal),
            "stderr diagnostic does not contain the exception message");
    }

    private static async Task HostProtocolLoop_FatalDispatcherExceptionIsNotHiddenAsUnavailable()
    {
        var input = new MemoryStream();
        await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-fatal"));
        input.Position = 0;
        var output = new MemoryStream();
        var dispatcher = new RecordingDispatcher(
            (_, _) => Task.FromException<DispatchResult>(new OutOfMemoryException("fatal secret message")));

        await AssertThrowsAsync<OutOfMemoryException>(
            () => HostProtocolLoop.RunAsync(
                input,
                output,
                dispatcher,
                HostProtocolLoopOptions.Default,
                CancellationToken.None),
            "fatal dispatcher exception propagates instead of becoming AgentUnavailable");
        AssertEqual(0L, output.Length, "fatal exception writes no unavailable response");
    }

    private static async Task HostProtocolLoop_UnexpectedDispatcherExceptionAnswersUnavailableAndContinues()
    {
        var input = new MemoryStream();
        await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-exception"));
        await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-after-exception"));
        input.Position = 0;
        var output = new MemoryStream();

        var dispatcher = new RecordingDispatcher((message, _) =>
            message.RequestId == "req-exception"
                ? Task.FromException<DispatchResult>(new InvalidOperationException("dispatcher failure secret details"))
                : Task.FromResult(DispatchResult.Delivered(CreateStatusResponse("req-after-exception"))));

        HostLoopExit exit = await HostProtocolLoop.RunAsync(
            input,
            output,
            dispatcher,
            HostProtocolLoopOptions.Default,
            CancellationToken.None);

        AssertEqual(HostLoopExit.CleanEof, exit, "the loop continues after an unexpected dispatcher exception");
        List<ProtocolMessage> responses = await ReadAllMessagesAsync(output);
        AssertEqual(2, responses.Count, "one response per request after unexpected dispatcher exception");
        AssertAgentUnavailableResponse(responses[0], "req-exception", "unexpected dispatcher exception response");
        AssertTrue(responses[1] is ProtectionStatusMessage, "the following request is still processed");
        AssertEqual("req-after-exception", responses[1].RequestId, "following request ID preserved");
        AssertTrue(
            !Encoding.UTF8.GetString(output.ToArray()).Contains("dispatcher failure secret details", StringComparison.Ordinal),
            "unexpected exception message is not exposed");
    }

    private static async Task HostProtocolLoop_WriteFailureReturnsWriteFailed()
    {
        var input = new MemoryStream();
        await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-write-fail"));
        input.Position = 0;
        var dispatcher = new RecordingDispatcher(
            (_, _) => Task.FromResult(DispatchResult.Delivered(CreateStatusResponse("req-write-fail"))));

        var failingOutput = new FailingWriteStream();
        HostLoopExit failingExit = await HostProtocolLoop.RunAsync(
            input,
            failingOutput,
            dispatcher,
            HostProtocolLoopOptions.Default,
            CancellationToken.None);
        AssertEqual(HostLoopExit.WriteFailed, failingExit, "write failure exit");
        AssertEqual(0L, failingOutput.Length, "failed write produced no bytes");

        input = new MemoryStream();
        await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-partial-write-fail"));
        input.Position = 0;
        var partialOutput = new PartialFailingWriteStream();
        HostLoopExit partialExit = await HostProtocolLoop.RunAsync(
            input,
            partialOutput,
            dispatcher,
            HostProtocolLoopOptions.Default,
            CancellationToken.None);
        AssertEqual(HostLoopExit.WriteFailed, partialExit, "partial write failure exit");
        AssertEqual(2L, partialOutput.Length, "partial write stopped and loop returned");
    }

    private static async Task HostProtocolLoop_AgentUnavailableAnswersUnavailableAndContinues()
    {
        var input = new MemoryStream();
        await WriteMessageFrameAsync(input, CreateSensitiveMessage("req-no-agent"));
        input.Position = 0;
        var output = new MemoryStream();

        HostLoopExit exit = await HostProtocolLoop.RunAsync(
            input,
            output,
            NotConnectedDispatcher.Instance,
            HostProtocolLoopOptions.Default,
            CancellationToken.None);

        AssertEqual(HostLoopExit.CleanEof, exit, "a missing Agent does not end the host");
        List<ProtocolMessage> responses = await ReadAllMessagesAsync(output);
        AssertEqual(1, responses.Count, "a missing Agent answers with one status frame");
        AssertAgentUnavailableResponse(responses[0], "req-no-agent", "missing Agent response");
    }

    private static async Task NotConnectedDispatcher_ReturnsAgentUnavailableAndHonorsCancellation()
    {
        ProtocolMessage message = CreateSensitiveMessage("req-dispatcher");
        DispatchResult result = await NotConnectedDispatcher.Instance.DispatchAsync(message, CancellationToken.None);
        AssertEqual(DispatchStatus.AgentUnavailable, result.Status, "not connected status");
        AssertTrue(result.Response is null, "not connected has no response");

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await AssertThrowsAsync<OperationCanceledException>(
            () => NotConnectedDispatcher.Instance.DispatchAsync(message, cancellation.Token),
            "pre-cancelled dispatch");
    }

    private static async Task NativeMessageFraming_PreCancelledTokenDoesNotReadOrWrite()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await AssertThrowsAsync<OperationCanceledException>(
            () => NativeMessageFraming.ReadFrameAsync(new MemoryStream(), cancellation.Token),
            "pre-cancelled read");
        var wire = new MemoryStream();
        await AssertThrowsAsync<OperationCanceledException>(
            () => NativeMessageFraming.WriteFrameAsync(wire, Encoding.UTF8.GetBytes("cancelled"), cancellation.Token),
            "pre-cancelled write");
        AssertEqual(0L, wire.Length, "pre-cancelled write writes nothing");
    }

    private static async Task NativeMessageFraming_ReadAndWriteCancellation()
    {
        using var readCancellation = new CancellationTokenSource();
        Task<byte[]?> readTask = NativeMessageFraming.ReadFrameAsync(
            new BlockingReadStream(),
            readCancellation.Token);
        readCancellation.Cancel();
        await AssertThrowsAsync<OperationCanceledException>(() => readTask, "read cancelled while waiting");

        using var writeCancellation = new CancellationTokenSource();
        var writeStream = new BlockingWriteStream();
        Task writeTask = NativeMessageFraming.WriteFrameAsync(
            writeStream,
            Encoding.UTF8.GetBytes("cancel"),
            writeCancellation.Token);
        writeCancellation.Cancel();
        await AssertThrowsAsync<OperationCanceledException>(() => writeTask, "write cancelled while waiting");
    }

    private static Task ManifestTemplate_HasExactAllowedOriginAndNoWildcard()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string manifestPath = Path.Combine(
            repoRoot,
            "src",
            "CueBlind.NativeHost",
            "native-messaging",
            "com.cueblind.native_host.manifest.template.json");
        AssertTrue(File.Exists(manifestPath), "manifest template exists");

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        JsonElement root = document.RootElement;
        AssertEqual(JsonValueKind.Object, root.ValueKind, "manifest root object");
        AssertEqual("stdio", root.GetProperty("type").GetString(), "manifest type");
        AssertTrue(root.GetProperty("path").GetString() is { Length: > 0 }, "manifest path present");

        JsonElement origins = root.GetProperty("allowed_origins");
        AssertEqual(JsonValueKind.Array, origins.ValueKind, "manifest allowed_origins array");
        string[] originValues = origins.EnumerateArray()
            .Select(element => element.GetString() ?? string.Empty)
            .ToArray();
        AssertEqual(1, originValues.Length, "exactly one allowed origin");
        AssertEqual(CallerOriginValidator.AllowedOrigin, originValues[0], "manifest origin matches validator");
        AssertEqual(
            "chrome-extension://" + CallerOriginValidator.AllowedExtensionId + "/",
            originValues[0],
            "manifest origin uses exact extension ID");
        AssertTrue(originValues.All(value => !value.Contains('*')), "manifest allowed_origins has no wildcard");
        return Task.CompletedTask;
    }

    private static async Task WriteMessageFrameAsync(Stream stream, ProtocolMessage message)
    {
        await NativeMessageFraming.WriteFrameAsync(stream, ProtocolCodec.Serialize(message));
    }

    private static async Task WriteRawFrameAsync(Stream stream, byte[] payload)
    {
        await NativeMessageFraming.WriteFrameAsync(stream, payload);
    }

    private static async Task<List<ProtocolMessage>> ReadAllMessagesAsync(MemoryStream output)
    {
        using var reader = new MemoryStream(output.ToArray());
        var messages = new List<ProtocolMessage>();
        while (true)
        {
            byte[]? payload = await NativeMessageFraming.ReadFrameAsync(reader);
            if (payload is null)
            {
                break;
            }

            ProtocolParseResult result = ProtocolCodec.Parse(payload);
            AssertTrue(result.IsSuccess && result.Message is not null, "output frame parses with Contracts codec");
            messages.Add(result.Message!);
        }

        return messages;
    }

    private static SensitiveContextDetectedMessage CreateSensitiveMessage(string requestId)
    {
        SensitiveContextDetection detection = SensitiveContextDetection.Create(
            "https://example.test",
            new SensitiveContextSignals(true, true, false));
        return SensitiveContextDetectedMessage.Create(requestId, detection);
    }

    private static ProtectionStatusMessage CreateStatusResponse(string requestId)
    {
        ProtectionStatus status = ProtectionStatus.Create(
            ProtectionObservation.Unconfirmed(ProtectionState.AttentionRequired),
            ProtectionObservation.Unconfirmed(ProtectionState.AttentionRequired),
            ProtectionObservation.Confirmed(ProtectionState.Protected),
            ["video_output_not_configured"]);
        return ProtectionStatusMessage.Create(requestId, status);
    }

    private static void AssertErrorResponse(
        ProtocolMessage message,
        ProtocolErrorCode expectedCode,
        string? expectedRequestId,
        string context)
    {
        AssertTrue(message is ProtocolErrorMessage, $"{context}: expected protocol.error");
        var error = (ProtocolErrorMessage)message;
        AssertEqual(expectedCode, error.Code, $"{context}: error code");
        AssertEqual(expectedRequestId, error.RequestId, $"{context}: request ID");
        AssertEqual(ProtocolErrorMessages.For(expectedCode), error.Message, $"{context}: canonical message");
    }

    private static void AssertAgentUnavailableResponse(ProtocolMessage message, string expectedRequestId, string context)
    {
        AssertTrue(message is ProtectionStatusMessage, $"{context}: expected protection.status");
        var status = (ProtectionStatusMessage)message;
        AssertEqual(expectedRequestId, status.RequestId, $"{context}: request ID");
        AssertEqual(ProtectionState.Unavailable, status.Overall, $"{context}: overall");
        AssertEqual(ProtectionState.Unavailable, status.Audio, $"{context}: audio");
        AssertEqual(ProtectionState.Unavailable, status.Camera, $"{context}: video");
        AssertTrue(status.Details.SequenceEqual(["agent_unavailable"]), $"{context}: details");
    }

    private static void AssertTrue(bool condition, string message)
    {
        if (!condition)
        {
            throw new TestFailureException(message);
        }
    }

    private static void AssertEqual<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new TestFailureException($"{message}: expected '{expected}', got '{actual}'");
        }
    }

    private static void AssertThrows<TException>(Action action, string context) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new TestFailureException($"{context}: expected {typeof(TException).Name}, got {ex.GetType().Name}");
        }

        throw new TestFailureException($"{context}: expected {typeof(TException).Name}");
    }

    private static async Task AssertThrowsAsync<TException>(Func<Task> action, string context = "expected exception")
        where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new TestFailureException($"{context}: expected {typeof(TException).Name}, got {ex.GetType().Name}");
        }

        throw new TestFailureException($"{context}: expected {typeof(TException).Name}");
    }

    /// <summary>Hands out at most a fixed number of bytes per read, the way a pipe can.</summary>
    private sealed class ChunkedReadStream(byte[] buffer, int maxChunk) : MemoryStream(buffer, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(buffer.Length, maxChunk)], cancellationToken);
    }

    private sealed class FlushCountingStream : MemoryStream
    {
        public int FlushCalls { get; private set; }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            FlushCalls++;
            return base.FlushAsync(cancellationToken);
        }
    }

    private sealed class RecordingDispatcher : IMessageDispatcher
    {
        private readonly Func<ProtocolMessage, CancellationToken, Task<DispatchResult>> _handler;

        public RecordingDispatcher()
            : this((_, _) => Task.FromResult(DispatchResult.AgentUnavailable()))
        {
        }

        public RecordingDispatcher(Func<ProtocolMessage, CancellationToken, Task<DispatchResult>> handler)
        {
            _handler = handler;
        }

        public List<ProtocolMessage> Messages { get; } = new();

        public Task<DispatchResult> DispatchAsync(ProtocolMessage message, CancellationToken cancellationToken)
        {
            Messages.Add(message);
            return _handler(message, cancellationToken);
        }
    }

    private sealed class BlockingReadStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return new ValueTask<int>(WaitForCancellationAsync(cancellationToken));
        }

        private static async Task<int> WaitForCancellationAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class BlockingWriteStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return new ValueTask(WaitForCancellationAsync(cancellationToken));
        }

        private static async Task WaitForCancellationAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class FailingWriteStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromException(new IOException("Simulated write failure."));
        }
    }

    private sealed class PartialFailingWriteStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int bytesToWrite = Math.Min(2, buffer.Length);
            Write(buffer.Span[..bytesToWrite]);
            return ValueTask.FromException(new IOException("Simulated partial write failure."));
        }
    }

    private sealed class TestFailureException(string message) : Exception(message);
}
