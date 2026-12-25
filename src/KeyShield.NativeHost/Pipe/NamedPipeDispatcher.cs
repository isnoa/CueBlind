using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using KeyShield.Contracts.Ipc;
using KeyShield.Transport;

namespace KeyShield.NativeHost.Pipe;

/// <summary>
/// Sends validated Extension requests to the Local Agent over its Named Pipe and returns the Agent's answer
/// to the Native Messaging loop.
///
/// One call opens one pipe connection, verifies the server process, writes exactly one request frame and
/// reads exactly one response frame. Nothing is written before the server process has been verified. A
/// connection that cannot be established, verified or completed is closed and reported as
/// <see cref="DispatchStatus.AgentUnavailable"/>; it is never reused.
///
/// An answer that is not a valid response to the request is discarded and replaced by a local
/// <c>protocol.error</c> that keeps the original request ID.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class NamedPipeDispatcher : IMessageDispatcher
{
    /// <summary>Upper bound for one connection attempt. The overall dispatch budget also applies.</summary>
    public static readonly TimeSpan MaxConnectTimeout = TimeSpan.FromSeconds(2);

    private readonly string _pipeName;
    private readonly ServerProcessVerifier _verifier;
    private readonly TimeSpan _connectTimeout;
    private readonly Action<string>? _log;

    /// <summary>
    /// Creates a dispatcher for the pipe <paramref name="pipeName"/> (without the <c>\\.\pipe\</c> root).
    /// <paramref name="log"/>, when given, receives fixed diagnostic strings that never contain message
    /// content or request IDs.
    /// </summary>
    public NamedPipeDispatcher(
        string pipeName,
        ServerProcessVerifier verifier,
        TimeSpan? connectTimeout = null,
        Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(pipeName);
        ArgumentNullException.ThrowIfNull(verifier);

        TimeSpan timeout = connectTimeout ?? MaxConnectTimeout;
        if (timeout < TimeSpan.FromMilliseconds(1) || timeout > MaxConnectTimeout)
        {
            throw new ArgumentOutOfRangeException(nameof(connectTimeout), timeout, "The connection timeout must be between 1 ms and 2 s.");
        }

        _pipeName = pipeName;
        _verifier = verifier;
        _connectTimeout = timeout;
        _log = log;
    }

    /// <summary>
    /// Delivers one request and returns the Agent's validated answer. Returns
    /// <see cref="DispatchResult.AgentUnavailable"/> when the Agent could not be reached, verified or made
    /// to answer, including when the token is cancelled by the dispatch timeout. Cancellation requested by
    /// the caller propagates as <see cref="OperationCanceledException"/> instead.
    /// </summary>
    public async Task<DispatchResult> DispatchAsync(ProtocolMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (!HostProtocolLoop.IsAllowedExtensionRequest(message))
        {
            // Response-only types never travel to the Agent; answer locally with the request ID that passed
            // contract validation, if any.
            return DispatchResult.Delivered(ProtocolErrorMessage.Create(message.RequestId, ProtocolErrorCode.UnknownMessageType));
        }

        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            return await DispatchCoreAsync(message, message.RequestId!, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cancelled by the caller (Chrome closed the channel, Ctrl+C, host shutdown). This is not a
            // timeout and must not be turned into an unavailable status.
            throw;
        }
        catch (Exception ex)
        {
            // A missing pipe, a connection timeout, a broken connection, a failed read, write or flush and
            // any unexpected error all mean the same thing: the Agent did not answer this request.
            Log($"agent unavailable: {ex.GetType().Name}");
            return DispatchResult.AgentUnavailable();
        }
    }

    private async Task<DispatchResult> DispatchCoreAsync(ProtocolMessage request, string requestId, CancellationToken cancellationToken)
    {
        // One connection per exchange; it is closed on every exit path, including timeouts and cancellation.
        using NamedPipeClientStream pipe = new(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        // The remaining dispatch budget reaches this method through the token, so the connection also stops
        // when the overall budget runs out.
        await pipe.ConnectAsync((int)_connectTimeout.TotalMilliseconds, cancellationToken);

        ServerVerificationFailure failure = _verifier.Verify(pipe);
        if (failure != ServerVerificationFailure.None)
        {
            Log($"agent server rejected: {failure}");
            return DispatchResult.AgentUnavailable();
        }

        await TransportFraming.WriteFrameAsync(pipe, ProtocolCodec.Serialize(request), cancellationToken);

        // A truncated or oversized frame throws and discards the connection: a partial answer is not trusted.
        byte[]? payload = await TransportFraming.ReadFrameAsync(pipe, cancellationToken);
        if (payload is null)
        {
            Log("agent closed the connection without a response");
            return DispatchResult.AgentUnavailable();
        }

        return DispatchResult.Delivered(ValidateAgentResponse(payload, requestId));
    }

    private ProtocolMessage ValidateAgentResponse(byte[] payload, string requestId)
    {
        ProtocolParseResult result;
        try
        {
            result = ProtocolCodec.Parse(TransportFraming.DecodeStrictUtf8(payload));
        }
        catch (DecoderFallbackException)
        {
            return ReplaceAgentAnswer(ProtocolErrorCode.InvalidJson, requestId);
        }

        if (!result.IsSuccess)
        {
            return ReplaceAgentAnswer(result.Error!.Code, requestId);
        }

        ProtocolMessage validated = HostProtocolLoop.ValidateAgentResponse(result.Message!, requestId);
        if (!ReferenceEquals(validated, result.Message))
        {
            // The loop's rule replaced the answer with a local protocol.error for the original request ID.
            Log($"agent answer replaced: {((ProtocolErrorMessage)validated).Code}");
        }

        return validated;
    }

    private ProtocolMessage ReplaceAgentAnswer(ProtocolErrorCode code, string requestId)
    {
        Log($"agent answer replaced: {code}");
        return ProtocolErrorMessage.Create(requestId, code);
    }

    private void Log(string message)
    {
        _log?.Invoke(message);
    }
}
