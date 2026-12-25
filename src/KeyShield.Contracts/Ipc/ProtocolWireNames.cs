using KeyShield.Contracts.Policy;
using KeyShield.Contracts.Protection;

namespace KeyShield.Contracts.Ipc;

internal static class ProtocolWireNames
{
    public static string ToWire(ProtectionState state)
    {
        return state switch
        {
            ProtectionState.Protected => "protected",
            ProtectionState.AttentionRequired => "attention_required",
            ProtectionState.PartiallyProtected => "partially_protected",
            ProtectionState.Unavailable => "unavailable",
            ProtectionState.Unknown => "unknown",
            _ => throw new ContractValidationException("Undefined protection state."),
        };
    }

    public static bool TryParseProtectionState(string? value, out ProtectionState state)
    {
        switch (value)
        {
            case "protected":
                state = ProtectionState.Protected;
                return true;
            case "attention_required":
                state = ProtectionState.AttentionRequired;
                return true;
            case "partially_protected":
                state = ProtectionState.PartiallyProtected;
                return true;
            case "unavailable":
                state = ProtectionState.Unavailable;
                return true;
            case "unknown":
                state = ProtectionState.Unknown;
                return true;
            default:
                state = default;
                return false;
        }
    }

    public static string ToWire(DetectionConfidence confidence)
    {
        return confidence switch
        {
            DetectionConfidence.None => "none",
            DetectionConfidence.Low => "low",
            DetectionConfidence.Medium => "medium",
            DetectionConfidence.High => "high",
            _ => throw new ContractValidationException("Undefined detection confidence."),
        };
    }

    public static bool TryParseDetectionConfidence(string? value, out DetectionConfidence confidence)
    {
        switch (value)
        {
            case "none":
                confidence = DetectionConfidence.None;
                return true;
            case "low":
                confidence = DetectionConfidence.Low;
                return true;
            case "medium":
                confidence = DetectionConfidence.Medium;
                return true;
            case "high":
                confidence = DetectionConfidence.High;
                return true;
            default:
                confidence = default;
                return false;
        }
    }

    public static string ToWire(ProtectionSetSource source)
    {
        return source switch
        {
            ProtectionSetSource.UserAction => "user_action",
            ProtectionSetSource.AutomaticMode => "automatic_mode",
            _ => throw new ContractValidationException("Undefined protection set source."),
        };
    }

    public static bool TryParseProtectionSetSource(string? value, out ProtectionSetSource source)
    {
        switch (value)
        {
            case "user_action":
                source = ProtectionSetSource.UserAction;
                return true;
            case "automatic_mode":
                source = ProtectionSetSource.AutomaticMode;
                return true;
            default:
                source = default;
                return false;
        }
    }

    public static string ToWire(ProtocolErrorCode code)
    {
        return code switch
        {
            ProtocolErrorCode.InvalidJson => "invalid_json",
            ProtocolErrorCode.InvalidSchema => "invalid_schema",
            ProtocolErrorCode.UnsupportedProtocolVersion => "unsupported_protocol_version",
            ProtocolErrorCode.UnknownMessageType => "unknown_message_type",
            ProtocolErrorCode.MessageTooLarge => "message_too_large",
            ProtocolErrorCode.InvalidRequestId => "invalid_request_id",
            ProtocolErrorCode.ForbiddenContent => "forbidden_content",
            _ => throw new ContractValidationException("Undefined protocol error code."),
        };
    }

    public static bool TryParseErrorCode(string? value, out ProtocolErrorCode code)
    {
        switch (value)
        {
            case "invalid_json":
                code = ProtocolErrorCode.InvalidJson;
                return true;
            case "invalid_schema":
                code = ProtocolErrorCode.InvalidSchema;
                return true;
            case "unsupported_protocol_version":
                code = ProtocolErrorCode.UnsupportedProtocolVersion;
                return true;
            case "unknown_message_type":
                code = ProtocolErrorCode.UnknownMessageType;
                return true;
            case "message_too_large":
                code = ProtocolErrorCode.MessageTooLarge;
                return true;
            case "invalid_request_id":
                code = ProtocolErrorCode.InvalidRequestId;
                return true;
            case "forbidden_content":
                code = ProtocolErrorCode.ForbiddenContent;
                return true;
            default:
                code = default;
                return false;
        }
    }
}
