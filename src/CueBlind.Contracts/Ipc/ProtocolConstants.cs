namespace CueBlind.Contracts.Ipc;

/// <summary>
/// The version of the protocol has nothing to do with the version of CueBlind. The extension of a store is approved
/// days after the program, or updated before it, so either side has to understand the other one:
/// <list type="bullet">
/// <item>Something new goes into the object "optional", which every request and status may carry. The receiver ignores
/// the entries that it does not know. Everything else stays strict. The program answers with "optional" only when the
/// request had it, because extensions up to 0.11.2 refuse it.</item>
/// <item>When an extension must be newer to work correctly, raise <see cref="MinExtensionVersion"/>.</item>
/// <item>Only a change that neither covers raises <see cref="CurrentSchemaVersion"/>. Old extensions then stop.</item>
/// </list>
/// Before a release with one of the last two, scripts\check-firefox-store.ps1 tells whether the store has the version.
/// </summary>
public static class ProtocolConstants
{
    public const int CurrentSchemaVersion = 2;

    /// <summary>Older extensions are answered, but told that they wait for an update.</summary>
    public const string MinExtensionVersion = "0.11.2";

    /// <summary>The last version that does not tell its version.</summary>
    public const string LastSilentExtensionVersion = "0.11.2";

    public const int MaxOptionalCount = 16;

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
