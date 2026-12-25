namespace KeyShield.Contracts.Protection;

public enum ProtectionState
{
    Unknown,
    Unavailable,
    AttentionRequired,
    PartiallyProtected,
    Protected,
}

public enum ProtectionConfirmation
{
    Unconfirmed,
    Confirmed,
}

public enum MediaChannel
{
    Audio,
    Video,
}

public enum PathProtectionStatus
{
    Unknown,
    Unprotected,
    Protected,
    NotApplicable,
}

public sealed record ProtectionObservation
{
    public ProtectionState State { get; }

    public ProtectionConfirmation Confirmation { get; }

    private ProtectionObservation(ProtectionState state, ProtectionConfirmation confirmation)
    {
        State = state;
        Confirmation = confirmation;
    }

    public static ProtectionObservation Create(ProtectionState state, ProtectionConfirmation confirmation)
    {
        ContractGuard.ValidateDefinedEnum(state, nameof(state));
        ContractGuard.ValidateDefinedEnum(confirmation, nameof(confirmation));

        if (state == ProtectionState.Unknown && confirmation == ProtectionConfirmation.Confirmed)
        {
            throw new ContractValidationException("Unknown protection state cannot be marked as confirmed.");
        }

        if (state is ProtectionState.Protected or ProtectionState.PartiallyProtected
            && confirmation != ProtectionConfirmation.Confirmed)
        {
            throw new ContractValidationException(
                "Protected and partially protected states require confirmed evidence.");
        }

        return new ProtectionObservation(state, confirmation);
    }

    public static ProtectionObservation Confirmed(ProtectionState state)
    {
        return Create(state, ProtectionConfirmation.Confirmed);
    }

    public static ProtectionObservation Unconfirmed(ProtectionState state)
    {
        return Create(state, ProtectionConfirmation.Unconfirmed);
    }

    public ProtectionObservation TransitionTo(ProtectionState nextState, ProtectionConfirmation confirmation)
    {
        return Create(nextState, confirmation);
    }

    public bool IsConfirmedProtected =>
        State == ProtectionState.Protected && Confirmation == ProtectionConfirmation.Confirmed;
}

public sealed record ProtectionStatus
{
    public ProtectionObservation Audio { get; }

    public ProtectionObservation Video { get; }

    public ProtectionState Overall { get; }

    public IReadOnlyList<string> Details { get; }

    private ProtectionStatus(
        ProtectionObservation audio,
        ProtectionObservation video,
        ProtectionState overall,
        IReadOnlyList<string> details)
    {
        Audio = audio;
        Video = video;
        Overall = overall;
        Details = details;
    }

    public static ProtectionStatus Create(
        ProtectionObservation audio,
        ProtectionObservation video,
        IEnumerable<string>? details = null)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(video);

        string[] copiedDetails = details?.ToArray() ?? Array.Empty<string>();
        if (copiedDetails.Length > 32)
        {
            throw new ContractValidationException("Protection status may contain at most 32 detail codes.");
        }

        foreach (string detail in copiedDetails)
        {
            ContractGuard.ValidateDetailCode(detail);
        }

        return new ProtectionStatus(
            audio,
            video,
            Aggregate(audio.State, video.State),
            Array.AsReadOnly(copiedDetails));
    }

    public static ProtectionState Aggregate(ProtectionState audio, ProtectionState video)
    {
        ContractGuard.ValidateDefinedEnum(audio, nameof(audio));
        ContractGuard.ValidateDefinedEnum(video, nameof(video));

        if (audio == ProtectionState.Protected && video == ProtectionState.Protected)
        {
            return ProtectionState.Protected;
        }

        if (audio is ProtectionState.Protected or ProtectionState.PartiallyProtected
            || video is ProtectionState.Protected or ProtectionState.PartiallyProtected)
        {
            return ProtectionState.PartiallyProtected;
        }

        if (audio == ProtectionState.Unavailable || video == ProtectionState.Unavailable)
        {
            return ProtectionState.Unavailable;
        }

        if (audio == ProtectionState.AttentionRequired || video == ProtectionState.AttentionRequired)
        {
            return ProtectionState.AttentionRequired;
        }

        return ProtectionState.Unknown;
    }
}
