using KeyShield.Contracts.Ipc;

namespace KeyShield.NativeHost;

public enum DispatchStatus
{
    /// <summary>
    /// The Agent answered and the answer is the response for the Extension. An answer that is not a valid
    /// response to the request (unreadable, wrong direction, other request ID) is already replaced by a
    /// local <c>protocol.error</c> that keeps the original request ID.
    /// </summary>
    Delivered,

    /// <summary>The Agent could not be reached, verified or made to answer, so it gave no response.</summary>
    AgentUnavailable,
}

public sealed record DispatchResult
{
    public DispatchStatus Status { get; }

    /// <summary>The Agent's response. Only present when <see cref="Status"/> is <see cref="DispatchStatus.Delivered"/>.</summary>
    public ProtocolMessage? Response { get; }

    private DispatchResult(DispatchStatus status, ProtocolMessage? response)
    {
        Status = status;
        Response = response;
    }

    public static DispatchResult Delivered(ProtocolMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return new DispatchResult(DispatchStatus.Delivered, response);
    }

    public static DispatchResult AgentUnavailable()
    {
        return new DispatchResult(DispatchStatus.AgentUnavailable, null);
    }
}

/// <summary>
/// Boundary between the Native Messaging protocol loop and the Local Agent. The loop hands over only
/// messages that passed contract and direction validation; it never talks to the Agent itself.
///
/// Implementations must honor <paramref name="cancellationToken"/>: the loop cancels it when the dispatch
/// budget runs out or the caller cancels, and waits for the dispatcher to stop its work before continuing.
/// </summary>
public interface IMessageDispatcher
{
    Task<DispatchResult> DispatchAsync(ProtocolMessage message, CancellationToken cancellationToken);
}

/// <summary>
/// Answers every request with <see cref="DispatchResult.AgentUnavailable"/> without contacting the Agent.
/// Used by tests, and by the host when the Agent pipe's user or session scope cannot be determined, so that
/// a valid request is never answered with an invented status.
/// </summary>
public sealed class NotConnectedDispatcher : IMessageDispatcher
{
    public static readonly NotConnectedDispatcher Instance = new();

    private NotConnectedDispatcher()
    {
    }

    public Task<DispatchResult> DispatchAsync(ProtocolMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        return cancellationToken.IsCancellationRequested
            ? Task.FromCanceled<DispatchResult>(cancellationToken)
            : Task.FromResult(DispatchResult.AgentUnavailable());
    }
}
