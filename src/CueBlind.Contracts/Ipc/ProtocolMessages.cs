using CueBlind.Contracts.Policy;
using CueBlind.Contracts.Protection;

namespace CueBlind.Contracts.Ipc;

/// <param name="Version">Of the extension.</param>
/// <param name="MinProgramVersion">The oldest CueBlind that this extension works with.</param>
/// <param name="PageAccess">Whether the user turned on automatic protection in the popup.</param>
public sealed record ExtensionInfo(string? Version = null, string? MinProgramVersion = null, bool? PageAccess = null);

public abstract record ProtocolMessage
{
    public int SchemaVersion { get; }

    public string Type { get; }

    public string? RequestId { get; }

    /// <summary>What the extension that sent a request told about itself, or null.</summary>
    public ExtensionInfo? Extension { get; init; }

    protected ProtocolMessage(int schemaVersion, string type, string? requestId)
    {
        if (schemaVersion != ProtocolConstants.CurrentSchemaVersion)
        {
            throw new ContractValidationException(
                $"Unsupported schema version. Current version is {ProtocolConstants.CurrentSchemaVersion}.");
        }

        if (!MessageTypes.IsAllowed(type))
        {
            throw new ContractValidationException("Message type is not allowlisted.");
        }

        SchemaVersion = schemaVersion;
        Type = type;
        RequestId = requestId;
    }
}

public sealed record SensitiveContextDetectedMessage : ProtocolMessage
{
    public string? Origin { get; }

    public SensitiveContextSignals Signals { get; }

    public DetectionConfidence Confidence { get; }

    private SensitiveContextDetectedMessage(string requestId, SensitiveContextDetection detection)
        : base(ProtocolConstants.CurrentSchemaVersion, MessageTypes.SensitiveContextDetected, requestId)
    {
        Origin = detection.Origin;
        Signals = detection.Signals;
        Confidence = detection.Confidence;
    }

    public static SensitiveContextDetectedMessage Create(
        string requestId,
        SensitiveContextDetection detection)
    {
        ContractGuard.ValidateRequestId(requestId);
        ArgumentNullException.ThrowIfNull(detection);

        return new SensitiveContextDetectedMessage(requestId, detection);
    }

    public static SensitiveContextDetectedMessage Create(
        string requestId,
        SensitiveContextSignals signals,
        string? origin = null)
    {
        ContractGuard.ValidateRequestId(requestId);
        return new SensitiveContextDetectedMessage(
            requestId,
            SensitiveContextDetection.Create(origin, signals));
    }
}

public sealed record ProtectionSetMessage : ProtocolMessage
{
    public string Target { get; }

    public bool CameraProtection { get; }

    public bool ScreenProtection { get; }

    public bool AudioProtection { get; }

    public ProtectionSetSource Source { get; }

    private ProtectionSetMessage(
        string requestId,
        string target,
        bool cameraProtection,
        bool screenProtection,
        bool audioProtection,
        ProtectionSetSource source)
        : base(ProtocolConstants.CurrentSchemaVersion, MessageTypes.ProtectionSet, requestId)
    {
        Target = target;
        CameraProtection = cameraProtection;
        ScreenProtection = screenProtection;
        AudioProtection = audioProtection;
        Source = source;
    }

    public static ProtectionSetMessage Create(
        string requestId,
        string target,
        bool cameraProtection,
        bool screenProtection,
        bool audioProtection,
        ProtectionSetSource source)
    {
        ContractGuard.ValidateRequestId(requestId);
        ContractGuard.ValidateIdentifier(target, nameof(target), ProtocolConstants.MaxTargetIdLength);
        ContractGuard.ValidateDefinedEnum(source, nameof(source));

        return new ProtectionSetMessage(
            requestId,
            target,
            cameraProtection,
            screenProtection,
            audioProtection,
            source);
    }

    public bool IsRequested(MediaChannel channel) => channel switch
    {
        MediaChannel.Camera => CameraProtection,
        MediaChannel.Screen => ScreenProtection,
        MediaChannel.Audio => AudioProtection,
        _ => throw new ArgumentOutOfRangeException(nameof(channel)),
    };
}

/// <summary>Asks for the current status. It carries no payload and never changes policy or protection.</summary>
public sealed record ProtectionQueryMessage : ProtocolMessage
{
    private ProtectionQueryMessage(string requestId)
        : base(ProtocolConstants.CurrentSchemaVersion, MessageTypes.ProtectionQuery, requestId)
    {
    }

    public static ProtectionQueryMessage Create(string requestId)
    {
        ContractGuard.ValidateRequestId(requestId);
        return new ProtectionQueryMessage(requestId);
    }
}

public sealed record ProtectionStatusMessage : ProtocolMessage
{
    public ProtectionState Overall { get; }

    public ProtectionState Camera { get; }

    public ProtectionState Screen { get; }

    public ProtectionState Audio { get; }

    public IReadOnlyList<string> Details { get; }

    private ProtectionStatusMessage(string requestId, ProtectionStatus status)
        : base(ProtocolConstants.CurrentSchemaVersion, MessageTypes.ProtectionStatus, requestId)
    {
        Overall = status.Overall;
        Camera = status.Camera.State;
        Screen = status.Screen.State;
        Audio = status.Audio.State;
        Details = status.Details;
    }

    public static ProtectionStatusMessage Create(string requestId, ProtectionStatus status)
    {
        ContractGuard.ValidateRequestId(requestId);
        ArgumentNullException.ThrowIfNull(status);

        return new ProtectionStatusMessage(requestId, status);
    }

    // Wire states are assertions from the Agent. Parsers use this internal boundary;
    // product code must use the ProtectionStatus overload so confirmation evidence is preserved.
    internal static ProtectionStatusMessage FromWireStates(
        string requestId,
        ProtectionState overall,
        ProtectionState camera,
        ProtectionState screen,
        ProtectionState audio,
        IEnumerable<string>? details = null)
    {
        ContractGuard.ValidateRequestId(requestId);
        ProtectionStatus status = ProtectionStatus.Create(
            ToObservation(camera),
            ToObservation(screen),
            ToObservation(audio),
            details);

        if (status.Overall != overall)
        {
            throw new ContractValidationException(
                "Overall protection state does not match the states of the channels.");
        }

        return new ProtectionStatusMessage(requestId, status);
    }

    private static ProtectionObservation ToObservation(ProtectionState state)
    {
        return state switch
        {
            ProtectionState.Protected or ProtectionState.PartiallyProtected =>
                ProtectionObservation.Confirmed(state),
            _ => ProtectionObservation.Unconfirmed(state),
        };
    }
}

public sealed record ProtocolErrorMessage : ProtocolMessage
{
    public ProtocolErrorCode Code { get; }

    public string Message { get; }

    private ProtocolErrorMessage(string? requestId, ProtocolErrorCode code)
        : base(ProtocolConstants.CurrentSchemaVersion, MessageTypes.ProtocolError, requestId)
    {
        Code = code;
        Message = ProtocolErrorMessages.For(code);
    }

    public static ProtocolErrorMessage Create(string? requestId, ProtocolErrorCode code)
    {
        if (requestId is not null)
        {
            ContractGuard.ValidateRequestId(requestId);
        }

        ContractGuard.ValidateDefinedEnum(code, nameof(code));
        return new ProtocolErrorMessage(requestId, code);
    }
}
