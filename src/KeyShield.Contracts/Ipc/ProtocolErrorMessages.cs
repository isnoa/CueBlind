namespace KeyShield.Contracts.Ipc;

public static class ProtocolErrorMessages
{
    public static string For(ProtocolErrorCode code)
    {
        ContractGuard.ValidateDefinedEnum(code, nameof(code));
        return code switch
        {
            ProtocolErrorCode.InvalidJson => "Message is not valid JSON.",
            ProtocolErrorCode.InvalidSchema => "Message contains an unknown or invalid field.",
            ProtocolErrorCode.UnsupportedProtocolVersion => "Unsupported schema version. Current version is 1.",
            ProtocolErrorCode.UnknownMessageType => "Message type is not allowed.",
            ProtocolErrorCode.MessageTooLarge => "Message exceeds the 16384-byte limit.",
            ProtocolErrorCode.InvalidRequestId => "Request ID is missing or invalid.",
            ProtocolErrorCode.ForbiddenContent => "Media or secret content is not allowed in control messages.",
            _ => throw new ContractValidationException("Undefined protocol error code."),
        };
    }
}
