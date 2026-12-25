namespace KeyShield.Contracts.Ipc;

public sealed record ProtocolError
{
    public ProtocolErrorCode Code { get; }

    public string Message => ProtocolErrorMessages.For(Code);

    public string? RequestId { get; }

    internal ProtocolError(ProtocolErrorCode code, string? requestId)
    {
        ContractGuard.ValidateDefinedEnum(code, nameof(code));
        if (requestId is not null)
        {
            ContractGuard.ValidateRequestId(requestId);
        }

        Code = code;
        RequestId = requestId;
    }

    public ProtocolErrorMessage ToMessage()
    {
        return ProtocolErrorMessage.Create(RequestId, Code);
    }
}

public sealed class ProtocolParseResult
{
    public ProtocolMessage? Message { get; }

    public ProtocolError? Error { get; }

    public bool IsSuccess => Message is not null;

    private ProtocolParseResult(ProtocolMessage? message, ProtocolError? error)
    {
        Message = message;
        Error = error;
    }

    public static ProtocolParseResult Success(ProtocolMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return new ProtocolParseResult(message, null);
    }

    public static ProtocolParseResult Failure(
        ProtocolErrorCode code,
        string? requestId = null)
    {
        return new ProtocolParseResult(null, new ProtocolError(code, requestId));
    }
}
