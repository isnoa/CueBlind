namespace KeyShield.Contracts.Ipc;

public static class ProtocolConstants
{
    public const int CurrentSchemaVersion = 1;

    public const int MaxMessageSizeBytes = 16 * 1024;

    public const int MaxRequestIdLength = 64;

    public const int MaxTargetIdLength = 64;

    public const int MaxDetailCount = 32;

    public const int MaxDetailLength = 64;

    public const int MaxErrorMessageLength = 256;
}

public static class MessageTypes
{
    public const string SensitiveContextDetected = "sensitive_context.detected";
    public const string ProtectionSet = "protection.set";
    public const string ProtectionQuery = "protection.query";
    public const string ProtectionStatus = "protection.status";
    public const string ProtocolError = "protocol.error";

    public static IReadOnlyList<string> All { get; } = Array.AsReadOnly(
    [
        SensitiveContextDetected,
        ProtectionSet,
        ProtectionQuery,
        ProtectionStatus,
        ProtocolError,
    ]);

    public static bool IsAllowed(string? type)
    {
        return type is not null && All.Contains(type, StringComparer.Ordinal);
    }
}

public static class ProtocolValidation
{
    public static bool IsValidRequestId(string? requestId)
    {
        return ContractGuard.IsValidRequestId(requestId);
    }
}

public enum ProtocolErrorCode
{
    InvalidJson,
    InvalidSchema,
    UnsupportedProtocolVersion,
    UnknownMessageType,
    MessageTooLarge,
    InvalidRequestId,
    ForbiddenContent,
}
