using System.Buffers;
using System.Text;
using System.Text.Json;
using CueBlind.Contracts.Policy;
using CueBlind.Contracts.Protection;

namespace CueBlind.Contracts.Ipc;

public static class ProtocolCodec
{
    private const string OptionalField = "optional";
    private const string ExtensionVersionField = "extensionVersion";
    private const string MinProgramVersionField = "minProgramVersion";
    private const string PageAccessField = "pageAccess";

    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 16,
    };

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = false,
        SkipValidation = false,
    };

    private static readonly HashSet<string> ForbiddenFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "audioData",
        "videoData",
        "rawAudio",
        "rawVideo",
        "frame",
        "frameData",
        "frames",
        "screenshot",
        "screenshots",
        "password",
        "formValue",
        "keyEvents",
        "mediaData",
    };

    public static ProtocolParseResult Parse(string json)
    {
        if (json is null)
        {
            return Failure(ProtocolErrorCode.InvalidJson);
        }

        byte[] bytes;
        try
        {
            if (StrictUtf8.GetByteCount(json) > ProtocolConstants.MaxMessageSizeBytes)
            {
                return Failure(ProtocolErrorCode.MessageTooLarge);
            }

            bytes = StrictUtf8.GetBytes(json);
        }
        catch (EncoderFallbackException)
        {
            return Failure(ProtocolErrorCode.InvalidJson);
        }

        return Parse(bytes);
    }

    public static ProtocolParseResult Parse(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.Length > ProtocolConstants.MaxMessageSizeBytes)
        {
            return Failure(ProtocolErrorCode.MessageTooLarge);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8Json.ToArray(), DocumentOptions);
        }
        catch (JsonException)
        {
            return Failure(ProtocolErrorCode.InvalidJson);
        }

        using (document)
        {
            try
            {
                return ParseRoot(document.RootElement);
            }
            catch (ContractValidationException)
            {
                return Failure(ProtocolErrorCode.InvalidSchema);
            }
            catch (InvalidOperationException)
            {
                // An escape such as "\ud800" alone fits the JSON grammar but is no text.
                return Failure(ProtocolErrorCode.InvalidJson);
            }
        }
    }

    public static byte[] Serialize(ProtocolMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", message.SchemaVersion);
            writer.WriteString("type", message.Type);

            switch (message)
            {
                case SensitiveContextDetectedMessage detected:
                    WriteRequestId(writer, detected.RequestId);
                    if (detected.Origin is not null)
                    {
                        writer.WriteString("origin", detected.Origin);
                    }

                    writer.WritePropertyName("signals");
                    writer.WriteStartObject();
                    writer.WriteBoolean("urlKeywordMatched", detected.Signals.UrlKeywordMatched);
                    writer.WriteBoolean("passwordInputPresent", detected.Signals.PasswordInputPresent);
                    writer.WriteBoolean("authFormHintPresent", detected.Signals.AuthFormHintPresent);
                    writer.WriteEndObject();
                    writer.WriteString("confidence", ProtocolWireNames.ToWire(detected.Confidence));
                    break;

                case ProtectionSetMessage set:
                    WriteRequestId(writer, set.RequestId);
                    writer.WriteString("target", set.Target);
                    writer.WriteBoolean("cameraProtection", set.CameraProtection);
                    writer.WriteBoolean("screenProtection", set.ScreenProtection);
                    writer.WriteBoolean("audioProtection", set.AudioProtection);
                    writer.WriteString("source", ProtocolWireNames.ToWire(set.Source));
                    break;

                case ProtectionQueryMessage query:
                    WriteRequestId(writer, query.RequestId);
                    break;

                case ProtectionStatusMessage status:
                    WriteRequestId(writer, status.RequestId);
                    writer.WriteString("overall", ProtocolWireNames.ToWire(status.Overall));
                    writer.WriteString("camera", ProtocolWireNames.ToWire(status.Camera));
                    writer.WriteString("screen", ProtocolWireNames.ToWire(status.Screen));
                    writer.WriteString("audio", ProtocolWireNames.ToWire(status.Audio));
                    writer.WritePropertyName("details");
                    writer.WriteStartArray();
                    foreach (string detail in status.Details)
                    {
                        writer.WriteStringValue(detail);
                    }

                    writer.WriteEndArray();
                    break;

                case ProtocolErrorMessage error:
                    if (error.RequestId is null)
                    {
                        writer.WriteNull("requestId");
                    }
                    else
                    {
                        writer.WriteString("requestId", error.RequestId);
                    }

                    writer.WriteString("code", ProtocolWireNames.ToWire(error.Code));
                    writer.WriteString("message", error.Message);
                    break;

                default:
                    throw new ContractValidationException("Unsupported protocol message type.");
            }

            if (message.Extension is { } extension)
            {
                writer.WritePropertyName(OptionalField);
                writer.WriteStartObject();
                if (extension.Version is not null)
                {
                    writer.WriteString(ExtensionVersionField, extension.Version);
                }

                if (extension.MinProgramVersion is not null)
                {
                    writer.WriteString(MinProgramVersionField, extension.MinProgramVersion);
                }

                if (extension.PageAccess is { } access)
                {
                    writer.WriteBoolean(PageAccessField, access);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.Flush();
        }

        byte[] bytes = buffer.WrittenSpan.ToArray();
        if (bytes.Length > ProtocolConstants.MaxMessageSizeBytes)
        {
            throw new ContractValidationException(
                $"Serialized message exceeds the {ProtocolConstants.MaxMessageSizeBytes}-byte limit.");
        }

        return bytes;
    }

    private static ProtocolParseResult ParseRoot(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return Failure(ProtocolErrorCode.InvalidSchema);
        }

        if (!TryReadProperties(root, out Dictionary<string, JsonElement> properties))
        {
            return Failure(ProtocolErrorCode.InvalidSchema);
        }

        if (properties.Keys.Any(ForbiddenFields.Contains))
        {
            return Failure(ProtocolErrorCode.ForbiddenContent);
        }

        if (!properties.TryGetValue("schemaVersion", out JsonElement versionElement)
            || versionElement.ValueKind != JsonValueKind.Number
            || !versionElement.TryGetInt32(out int schemaVersion))
        {
            return Failure(ProtocolErrorCode.InvalidSchema);
        }

        string? looseRequestId = TryExtractValidRequestId(properties);
        if (schemaVersion != ProtocolConstants.CurrentSchemaVersion)
        {
            return Failure(ProtocolErrorCode.UnsupportedProtocolVersion, looseRequestId);
        }

        if (!properties.TryGetValue("type", out JsonElement typeElement)
            || typeElement.ValueKind != JsonValueKind.String)
        {
            return Failure(ProtocolErrorCode.InvalidSchema, looseRequestId);
        }

        string? type = typeElement.GetString();
        if (!MessageTypes.IsAllowed(type))
        {
            return Failure(ProtocolErrorCode.UnknownMessageType, looseRequestId);
        }

        if (type == MessageTypes.ProtocolError)
        {
            return ParseProtocolError(properties);
        }

        if (!properties.TryGetValue("requestId", out JsonElement requestIdElement)
            || requestIdElement.ValueKind != JsonValueKind.String)
        {
            return Failure(ProtocolErrorCode.InvalidRequestId);
        }

        string? requestId = requestIdElement.GetString();
        if (!ProtocolValidation.IsValidRequestId(requestId))
        {
            return Failure(ProtocolErrorCode.InvalidRequestId);
        }

        ExtensionInfo? extension = null;
        if (properties.Remove(OptionalField, out JsonElement optional)
            && !TryReadOptional(optional, out extension, out ProtocolErrorCode optionalError))
        {
            return Failure(optionalError, requestId);
        }

        ProtocolParseResult result = type switch
        {
            MessageTypes.SensitiveContextDetected => ParseSensitiveContext(properties, requestId!),
            MessageTypes.ProtectionSet => ParseProtectionSet(properties, requestId!),
            MessageTypes.ProtectionQuery => ParseProtectionQuery(properties, requestId!),
            MessageTypes.ProtectionStatus => ParseProtectionStatus(properties, requestId!),
            _ => Failure(ProtocolErrorCode.UnknownMessageType, requestId),
        };
        return result.IsSuccess && extension is not null
            ? ProtocolParseResult.Success(result.Message! with { Extension = extension })
            : result;
    }

    /// <summary>
    /// Reads what this version knows and drops the rest, so that a newer sender can add something. The entries stay
    /// short and simple, and what is forbidden elsewhere is forbidden here.
    /// </summary>
    private static bool TryReadOptional(JsonElement element, out ExtensionInfo? extension, out ProtocolErrorCode errorCode)
    {
        extension = null;
        errorCode = ProtocolErrorCode.InvalidSchema;
        if (element.ValueKind != JsonValueKind.Object
            || !TryReadProperties(element, out Dictionary<string, JsonElement> entries)
            || entries.Count > ProtocolConstants.MaxOptionalCount)
        {
            return false;
        }

        foreach ((string name, JsonElement value) in entries)
        {
            if (ForbiddenFields.Contains(name))
            {
                errorCode = ProtocolErrorCode.ForbiddenContent;
                return false;
            }

            if (!ContractGuard.IsValidIdentifier(name)
                || value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                || (value.ValueKind == JsonValueKind.String && !ContractGuard.IsValidIdentifier(value.GetString())))
            {
                return false;
            }
        }

        if (!TryReadVersion(entries, ExtensionVersionField, out string? version)
            || !TryReadVersion(entries, MinProgramVersionField, out string? program))
        {
            return false;
        }

        bool? access = null;
        if (entries.ContainsKey(PageAccessField))
        {
            if (!TryGetBool(entries, PageAccessField, out bool value))
            {
                return false;
            }

            access = value;
        }

        var info = new ExtensionInfo(version, program, access);
        extension = info == new ExtensionInfo() ? null : info;
        return true;
    }

    /// <summary>Returns false for an entry that is there but no version.</summary>
    private static bool TryReadVersion(Dictionary<string, JsonElement> entries, string name, out string? version)
    {
        version = null;
        return !entries.ContainsKey(name)
            || (TryGetString(entries, name, out version) && ExtensionCompatibility.IsValidVersion(version));
    }

    private static ProtocolParseResult ParseSensitiveContext(
        Dictionary<string, JsonElement> properties,
        string requestId)
    {
        string[] allowed = ["schemaVersion", "type", "requestId", "origin", "signals", "confidence"];
        if (!TryValidateAllowedFields(properties, allowed, out ProtocolErrorCode fieldError))
        {
            return Failure(fieldError, requestId);
        }

        string? origin = null;
        if (properties.TryGetValue("origin", out JsonElement originElement))
        {
            if (originElement.ValueKind != JsonValueKind.String)
            {
                return Failure(ProtocolErrorCode.InvalidSchema, requestId);
            }

            origin = originElement.GetString();
            if (origin is null || !SensitiveContextDetection.IsValidOrigin(origin))
            {
                return Failure(ProtocolErrorCode.InvalidSchema, requestId);
            }
        }

        if (!properties.TryGetValue("signals", out JsonElement signalsElement))
        {
            return Failure(ProtocolErrorCode.InvalidSchema, requestId);
        }

        if (!TryParseSignals(signalsElement, out SensitiveContextSignals? signals, out fieldError))
        {
            return Failure(fieldError, requestId);
        }

        if (!TryGetString(properties, "confidence", out string confidenceText)
            || !ProtocolWireNames.TryParseDetectionConfidence(confidenceText, out DetectionConfidence confidence))
        {
            return Failure(ProtocolErrorCode.InvalidSchema, requestId);
        }

        SensitiveContextDetection detection = SensitiveContextDetection.Create(origin, signals!);
        if (detection.Confidence != confidence)
        {
            return Failure(ProtocolErrorCode.InvalidSchema, requestId);
        }

        return ProtocolParseResult.Success(
            SensitiveContextDetectedMessage.Create(requestId, detection));
    }

    private static ProtocolParseResult ParseProtectionSet(
        Dictionary<string, JsonElement> properties,
        string requestId)
    {
        string[] allowed =
        [
            "schemaVersion", "type", "requestId", "target",
            "cameraProtection", "screenProtection", "audioProtection", "source",
        ];
        if (!TryValidateAllowedFields(properties, allowed, out ProtocolErrorCode fieldError))
        {
            return Failure(fieldError, requestId);
        }

        if (!TryGetString(properties, "target", out string target)
            || !ContractGuard.IsValidIdentifier(target, ProtocolConstants.MaxTargetIdLength))
        {
            return Failure(ProtocolErrorCode.InvalidSchema, requestId);
        }

        if (!TryGetBool(properties, "cameraProtection", out bool cameraProtection)
            || !TryGetBool(properties, "screenProtection", out bool screenProtection)
            || !TryGetBool(properties, "audioProtection", out bool audioProtection))
        {
            return Failure(ProtocolErrorCode.InvalidSchema, requestId);
        }

        if (!TryGetString(properties, "source", out string sourceText)
            || !ProtocolWireNames.TryParseProtectionSetSource(sourceText, out ProtectionSetSource source))
        {
            return Failure(ProtocolErrorCode.InvalidSchema, requestId);
        }

        return ProtocolParseResult.Success(
            ProtectionSetMessage.Create(
                requestId, target, cameraProtection, screenProtection, audioProtection, source));
    }

    private static ProtocolParseResult ParseProtectionQuery(
        Dictionary<string, JsonElement> properties,
        string requestId)
    {
        string[] allowed = ["schemaVersion", "type", "requestId"];
        return TryValidateAllowedFields(properties, allowed, out ProtocolErrorCode fieldError)
            ? ProtocolParseResult.Success(ProtectionQueryMessage.Create(requestId))
            : Failure(fieldError, requestId);
    }

    private static ProtocolParseResult ParseProtectionStatus(
        Dictionary<string, JsonElement> properties,
        string requestId)
    {
        string[] allowed = ["schemaVersion", "type", "requestId", "overall", "camera", "screen", "audio", "details"];
        if (!TryValidateAllowedFields(properties, allowed, out ProtocolErrorCode fieldError))
        {
            return Failure(fieldError, requestId);
        }

        if (!TryParseProtectionState(properties, "overall", out ProtectionState overall)
            || !TryParseProtectionState(properties, "camera", out ProtectionState camera)
            || !TryParseProtectionState(properties, "screen", out ProtectionState screen)
            || !TryParseProtectionState(properties, "audio", out ProtectionState audio))
        {
            return Failure(ProtocolErrorCode.InvalidSchema, requestId);
        }

        if (!properties.TryGetValue("details", out JsonElement detailsElement)
            || !TryReadDetails(detailsElement, out string[] details))
        {
            return Failure(ProtocolErrorCode.InvalidSchema, requestId);
        }

        return ProtocolParseResult.Success(
            ProtectionStatusMessage.FromWireStates(requestId, overall, camera, screen, audio, details));
    }

    private static ProtocolParseResult ParseProtocolError(Dictionary<string, JsonElement> properties)
    {
        string[] allowed = ["schemaVersion", "type", "requestId", "code", "message"];
        if (!TryValidateAllowedFields(properties, allowed, out ProtocolErrorCode fieldError))
        {
            return Failure(fieldError, TryExtractValidRequestId(properties));
        }

        if (!properties.TryGetValue("requestId", out JsonElement requestIdElement))
        {
            return Failure(ProtocolErrorCode.InvalidSchema);
        }

        string? requestId;
        if (requestIdElement.ValueKind == JsonValueKind.Null)
        {
            requestId = null;
        }
        else if (requestIdElement.ValueKind == JsonValueKind.String)
        {
            requestId = requestIdElement.GetString();
            if (!ProtocolValidation.IsValidRequestId(requestId))
            {
                return Failure(ProtocolErrorCode.InvalidRequestId);
            }
        }
        else
        {
            return Failure(ProtocolErrorCode.InvalidRequestId);
        }

        if (!TryGetString(properties, "code", out string codeText)
            || !ProtocolWireNames.TryParseErrorCode(codeText, out ProtocolErrorCode code))
        {
            return Failure(ProtocolErrorCode.InvalidSchema, requestId);
        }

        if (!TryGetString(properties, "message", out string message)
            || !string.Equals(message, ProtocolErrorMessages.For(code), StringComparison.Ordinal))
        {
            return Failure(ProtocolErrorCode.InvalidSchema, requestId);
        }

        return ProtocolParseResult.Success(ProtocolErrorMessage.Create(requestId, code));
    }

    private static bool TryParseSignals(
        JsonElement element,
        out SensitiveContextSignals? signals,
        out ProtocolErrorCode errorCode)
    {
        signals = null;
        if (element.ValueKind != JsonValueKind.Object)
        {
            errorCode = ProtocolErrorCode.InvalidSchema;
            return false;
        }

        if (!TryReadProperties(element, out Dictionary<string, JsonElement> properties))
        {
            errorCode = ProtocolErrorCode.InvalidSchema;
            return false;
        }

        string[] allowed = ["urlKeywordMatched", "passwordInputPresent", "authFormHintPresent"];
        if (!TryValidateAllowedFields(properties, allowed, out errorCode))
        {
            return false;
        }

        if (!TryGetBool(properties, "urlKeywordMatched", out bool urlKeywordMatched)
            || !TryGetBool(properties, "passwordInputPresent", out bool passwordInputPresent)
            || !TryGetBool(properties, "authFormHintPresent", out bool authFormHintPresent))
        {
            errorCode = ProtocolErrorCode.InvalidSchema;
            return false;
        }

        signals = new SensitiveContextSignals(
            urlKeywordMatched,
            passwordInputPresent,
            authFormHintPresent);
        errorCode = default;
        return true;
    }

    private static bool TryParseProtectionState(
        Dictionary<string, JsonElement> properties,
        string fieldName,
        out ProtectionState state)
    {
        if (!TryGetString(properties, fieldName, out string value)
            || !ProtocolWireNames.TryParseProtectionState(value, out state))
        {
            state = default;
            return false;
        }

        return true;
    }

    private static bool TryReadDetails(JsonElement element, out string[] details)
    {
        details = Array.Empty<string>();
        if (element.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var list = new List<string>();
        foreach (JsonElement item in element.EnumerateArray())
        {
            if (list.Count >= ProtocolConstants.MaxDetailCount
                || item.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            string? detail = item.GetString();
            if (!ContractGuard.IsValidDetailCode(detail))
            {
                return false;
            }

            list.Add(detail!);
        }

        details = list.ToArray();
        return true;
    }

    private static bool TryValidateAllowedFields(
        Dictionary<string, JsonElement> properties,
        string[] allowed,
        out ProtocolErrorCode errorCode)
    {
        foreach (string key in properties.Keys)
        {
            if (ForbiddenFields.Contains(key))
            {
                errorCode = ProtocolErrorCode.ForbiddenContent;
                return false;
            }

            if (!allowed.Contains(key, StringComparer.Ordinal))
            {
                errorCode = ProtocolErrorCode.InvalidSchema;
                return false;
            }
        }

        errorCode = default;
        return true;
    }

    private static bool TryReadProperties(
        JsonElement element,
        out Dictionary<string, JsonElement> properties)
    {
        properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!properties.TryAdd(property.Name, property.Value))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryGetString(
        Dictionary<string, JsonElement> properties,
        string name,
        out string value)
    {
        value = string.Empty;
        if (!properties.TryGetValue(name, out JsonElement element)
            || element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        string? text = element.GetString();
        if (text is null)
        {
            return false;
        }

        value = text;
        return true;
    }

    private static bool TryGetBool(
        Dictionary<string, JsonElement> properties,
        string name,
        out bool value)
    {
        value = false;
        if (!properties.TryGetValue(name, out JsonElement element))
        {
            return false;
        }

        if (element.ValueKind == JsonValueKind.True)
        {
            value = true;
            return true;
        }

        if (element.ValueKind == JsonValueKind.False)
        {
            value = false;
            return true;
        }

        return false;
    }

    private static string? TryExtractValidRequestId(Dictionary<string, JsonElement> properties)
    {
        if (properties.TryGetValue("requestId", out JsonElement element)
            && element.ValueKind == JsonValueKind.String)
        {
            string? requestId = element.GetString();
            if (ProtocolValidation.IsValidRequestId(requestId))
            {
                return requestId;
            }
        }

        return null;
    }

    private static void WriteRequestId(Utf8JsonWriter writer, string? requestId)
    {
        ContractGuard.ValidateRequestId(requestId);
        writer.WriteString("requestId", requestId);
    }

    private static ProtocolParseResult Failure(
        ProtocolErrorCode code,
        string? requestId = null)
    {
        return ProtocolParseResult.Failure(code, requestId);
    }
}
