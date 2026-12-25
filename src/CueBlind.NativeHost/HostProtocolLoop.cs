using System.Text;
using CueBlind.Contracts.Ipc;
using CueBlind.Contracts.Policy;
using CueBlind.Contracts.Protection;

namespace CueBlind.NativeHost;

/// <summary>Why the protocol loop stopped.</summary>
public enum HostLoopExit
{
    /// <summary>stdin reached a clean EOF: Chrome closed the connection.</summary>
    CleanEof,

    /// <summary>A length prefix or payload was cut short; nothing can be written back usefully.</summary>
    TruncatedFrame,

    /// <summary>A frame declared more than <see cref="NativeMessageFraming.MaxMessageSizeBytes"/>.</summary>
    FrameTooLarge,

    /// <summary>A response could not be written completely; the stream is no longer trustworthy.</summary>
    WriteFailed,

    /// <summary>
    /// Not returned any more. Since the Agent Named Pipe integration a dispatch timeout answers with an
    /// unavailable <c>protection.status</c> and the loop continues.
    /// </summary>
    DispatchTimeout,

    /// <summary>
    /// Not returned any more. Since the Agent Named Pipe integration a missing Agent answers with an
    /// unavailable <c>protection.status</c> and the loop continues.
    /// </summary>
    AgentUnavailable,
}

public sealed record HostProtocolLoopOptions
{
    /// <summary>Upper bound for <see cref="DispatchTimeout"/>.</summary>
    public static readonly TimeSpan MaxDispatchTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Maximum time to wait for the Agent to answer one valid message.</summary>
    public TimeSpan DispatchTimeout { get; init; } = MaxDispatchTimeout;

    public static HostProtocolLoopOptions Default { get; } = new();
}

/// <summary>
/// Reads Native Messaging frames from <c>input</c>, validates each with the contract codec, hands
/// valid requests to <see cref="IMessageDispatcher"/> and writes exactly one response frame per handled
/// frame to <c>output</c>. Nothing else is ever written to <c>output</c>.
///
/// Rejected frames (invalid UTF-8 or JSON, schema, version, type or request ID errors, and messages that
/// only the host or the Agent may send) answer with the contract's fixed <c>protocol.error</c> message and
/// the loop continues, because the frame boundary is still intact. When the Agent cannot be reached or does
/// not answer within the dispatch budget, the loop answers with an unavailable <c>protection.status</c> for
/// the original request ID and continues; it never repeats an earlier protection state.
///
/// Malformed framing (truncation, oversize) and write failures end the loop. So does cancellation by the
/// caller, which propagates without writing a response.
///
/// When the connection ends while a sensitive page is open, because Chrome was closed or the extension was
/// reloaded, the host tells the Agent that the page was left. Nobody else could.
/// </summary>
public static class HostProtocolLoop
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static async Task<HostLoopExit> RunAsync(
        Stream input,
        Stream output,
        IMessageDispatcher dispatcher,
        HostProtocolLoopOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(options);
        if (options.DispatchTimeout <= TimeSpan.Zero || options.DispatchTimeout > HostProtocolLoopOptions.MaxDispatchTimeout)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.DispatchTimeout,
                "The dispatch timeout must be positive and must not exceed the dispatch budget.");
        }

        var openPages = new OpenPages();
        HostLoopExit exit = await RunLoopAsync(input, output, dispatcher, options, openPages, cancellationToken);
        await Task.WhenAll(openPages.Origins.Select(origin => DispatchAsync(
            SensitiveContextDetectedMessage.Create(
                Guid.NewGuid().ToString("N"),
                new SensitiveContextSignals(false, false, false),
                origin.Length == 0 ? null : origin) with { Extension = openPages.Extension },
            dispatcher,
            options.DispatchTimeout,
            cancellationToken)));
        return exit;
    }

    /// <summary>What the Extension reported as open and not as left, and what it told about itself.</summary>
    private sealed class OpenPages
    {
        public HashSet<string> Origins { get; } = new(StringComparer.Ordinal);

        public ExtensionInfo? Extension { get; set; }
    }

    /// <param name="openPages">Is filled in.</param>
    private static async Task<HostLoopExit> RunLoopAsync(
        Stream input,
        Stream output,
        IMessageDispatcher dispatcher,
        HostProtocolLoopOptions options,
        OpenPages openPages,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            byte[]? payload;
            try
            {
                payload = await NativeMessageFraming.ReadFrameAsync(input, cancellationToken);
            }
            catch (EndOfStreamException)
            {
                return HostLoopExit.TruncatedFrame;
            }
            catch (InvalidDataException)
            {
                // The declared length exceeds the limit. Report it, then terminate: the frame is rejected,
                // not skipped, so nothing after it is trusted.
                await TryWriteErrorAsync(output, ProtocolErrorCode.MessageTooLarge, cancellationToken);
                return HostLoopExit.FrameTooLarge;
            }

            if (payload is null)
            {
                return HostLoopExit.CleanEof;
            }

            ProtocolMessage response = ParseFrame(payload, out ProtocolMessage? validRequest);
            if (validRequest is SensitiveContextDetectedMessage detected)
            {
                _ = detected.Confidence == DetectionConfidence.None
                    ? openPages.Origins.Remove(detected.Origin ?? "")
                    : openPages.Origins.Add(detected.Origin ?? "");
            }

            if (validRequest is not null)
            {
                openPages.Extension = validRequest.Extension;
                response = await DispatchAsync(validRequest, dispatcher, options.DispatchTimeout, cancellationToken);
            }

            if (!await TryWriteAsync(output, response, cancellationToken))
            {
                return HostLoopExit.WriteFailed;
            }
        }
    }

    /// <summary>
    /// The message types the Extension may send. They are the only messages forwarded to the Agent;
    /// <c>protection.status</c> and <c>protocol.error</c> are answers that the host or the Agent create.
    /// </summary>
    internal static bool IsAllowedExtensionRequest(ProtocolMessage message)
    {
        return message is SensitiveContextDetectedMessage or ProtectionSetMessage or ProtectionQueryMessage;
    }

    /// <summary>
    /// Returns <paramref name="response"/> when it is an answer the Agent may give to the request
    /// <paramref name="expectedRequestId"/>: a <c>protection.status</c> or <c>protocol.error</c> whose
    /// request ID equals the request's. Any other answer is discarded and replaced by a local
    /// <c>protocol.error</c> that keeps the request ID.
    /// </summary>
    internal static ProtocolMessage ValidateAgentResponse(ProtocolMessage response, string expectedRequestId)
    {
        if (response is not (ProtectionStatusMessage or ProtocolErrorMessage))
        {
            return ProtocolErrorMessage.Create(expectedRequestId, ProtocolErrorCode.UnknownMessageType);
        }

        if (!string.Equals(response.RequestId, expectedRequestId, StringComparison.Ordinal))
        {
            return ProtocolErrorMessage.Create(expectedRequestId, ProtocolErrorCode.InvalidRequestId);
        }

        return response;
    }

    /// <summary>
    /// The status answered when the Agent is unreachable, unverified, timed out or otherwise did not answer.
    /// Every channel is reported as unavailable because the host has no way to confirm any protection
    /// state on its own, and a state learned earlier is never repeated.
    /// </summary>
    internal static ProtectionStatusMessage CreateAgentUnavailableResponse(string requestId)
    {
        return ProtectionStatusMessage.Create(
            requestId,
            ProtectionStatus.CreateUnconfirmed(ProtectionState.Unavailable, "agent_unavailable"));
    }

    /// <summary>
    /// Dispatches one valid request within the dispatch budget and returns the response for the Extension.
    /// The dispatcher's work is cancelled through the token when the budget runs out, and this method waits
    /// for the dispatcher to stop before answering, so no pipe work is left running. An unanswered request
    /// gets an unavailable status. Cancellation requested by the caller propagates without a response.
    /// </summary>
    private static async Task<ProtocolMessage> DispatchAsync(
        ProtocolMessage request,
        IMessageDispatcher dispatcher,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        string requestId = request.RequestId!;
        DispatchResult dispatch;
        using (CancellationTokenSource timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeoutSource.CancelAfter(timeout);
            try
            {
                dispatch = await dispatcher.DispatchAsync(request, timeoutSource.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                // The dispatch timeout stopped the dispatcher's work; this is not caller cancellation.
                dispatch = DispatchResult.AgentUnavailable();
            }
            catch (Exception ex) when (!IsFatalDispatcherException(ex))
            {
                // Unexpected dispatcher failures fail closed. Only the exception type is logged; the
                // exception message and any payload are never exposed. Fatal runtime exceptions are
                // allowed to propagate instead of being reported as AgentUnavailable.
                Console.Error.WriteLine($"CueBlind.NativeHost: dispatch failed: {ex.GetType().Name}");
                dispatch = DispatchResult.AgentUnavailable();
            }
        }

        return dispatch.Status == DispatchStatus.Delivered
            ? ValidateAgentResponse(dispatch.Response!, requestId)
            : CreateAgentUnavailableResponse(requestId);
    }

    private static bool IsFatalDispatcherException(Exception exception)
    {
        return exception is OutOfMemoryException
            or StackOverflowException
            or AccessViolationException
            or AppDomainUnloadedException;
    }

    /// <summary>Returns the response to send, or the parsed request itself when it is a valid message.</summary>
    private static ProtocolMessage ParseFrame(byte[] payload, out ProtocolMessage? validRequest)
    {
        string json;
        try
        {
            json = StrictUtf8.GetString(payload);
        }
        catch (DecoderFallbackException)
        {
            validRequest = null;
            return ProtocolErrorMessage.Create(null, ProtocolErrorCode.InvalidJson);
        }

        ProtocolParseResult result = ProtocolCodec.Parse(json);
        if (!result.IsSuccess)
        {
            validRequest = null;
            return result.Error!.ToMessage();
        }

        ProtocolMessage message = result.Message!;
        if (!IsAllowedExtensionRequest(message))
        {
            // A response-only type is rejected here and never reaches the Agent. The frame is well formed,
            // so the request ID that passed contract validation is kept for the reply.
            validRequest = null;
            return ProtocolErrorMessage.Create(message.RequestId, ProtocolErrorCode.UnknownMessageType);
        }

        validRequest = message;
        return message;
    }

    private static async Task<bool> TryWriteErrorAsync(Stream output, ProtocolErrorCode code, CancellationToken cancellationToken)
    {
        return await TryWriteAsync(output, ProtocolErrorMessage.Create(null, code), cancellationToken);
    }

    /// <summary>
    /// Writes one response frame. Returns false when the write failed; in that case the stream may hold a
    /// partial frame and must not be used again.
    /// </summary>
    private static async Task<bool> TryWriteAsync(Stream output, ProtocolMessage message, CancellationToken cancellationToken)
    {
        try
        {
            byte[] bytes = ProtocolCodec.Serialize(message);
            await NativeMessageFraming.WriteFrameAsync(output, bytes, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or NotSupportedException)
        {
            return false;
        }
    }
}
