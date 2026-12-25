namespace CueBlind.Contracts.Protection;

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

/// <summary>What is protected on its own, in the order in which it is shown.</summary>
public enum MediaChannel
{
    Camera,
    Screen,
    Audio,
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
    public ProtectionObservation Camera { get; }

    public ProtectionObservation Screen { get; }

    public ProtectionObservation Audio { get; }

    public ProtectionState Overall { get; }

    public IReadOnlyList<string> Details { get; }

    private ProtectionStatus(
        ProtectionObservation camera,
        ProtectionObservation screen,
        ProtectionObservation audio,
        ProtectionState overall,
        IReadOnlyList<string> details)
    {
        Camera = camera;
        Screen = screen;
        Audio = audio;
        Overall = overall;
        Details = details;
    }

    public ProtectionObservation this[MediaChannel channel] => channel switch
    {
        MediaChannel.Camera => Camera,
        MediaChannel.Screen => Screen,
        MediaChannel.Audio => Audio,
        _ => throw new ArgumentOutOfRangeException(nameof(channel)),
    };

    /// <summary>The same unconfirmed state for every channel.</summary>
    public static ProtectionStatus CreateUnconfirmed(ProtectionState state, string detail)
    {
        ProtectionObservation observation = ProtectionObservation.Unconfirmed(state);
        return Create(observation, observation, observation, [detail]);
    }

    public static ProtectionStatus Create(
        ProtectionObservation camera,
        ProtectionObservation screen,
        ProtectionObservation audio,
        IEnumerable<string>? details = null)
    {
        ArgumentNullException.ThrowIfNull(camera);
        ArgumentNullException.ThrowIfNull(screen);
        ArgumentNullException.ThrowIfNull(audio);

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
            camera,
            screen,
            audio,
            Aggregate(camera.State, screen.State, audio.State),
            Array.AsReadOnly(copiedDetails));
    }

    public static ProtectionState Aggregate(params ReadOnlySpan<ProtectionState> channels)
    {
        bool allProtected = !channels.IsEmpty;
        bool anyProtected = false;
        bool anyUnavailable = false;
        bool anyAttention = false;
        foreach (ProtectionState state in channels)
        {
            ContractGuard.ValidateDefinedEnum(state, nameof(channels));
            allProtected &= state == ProtectionState.Protected;
            anyProtected |= state is ProtectionState.Protected or ProtectionState.PartiallyProtected;
            anyUnavailable |= state == ProtectionState.Unavailable;
            anyAttention |= state == ProtectionState.AttentionRequired;
        }

        return allProtected ? ProtectionState.Protected
            : anyProtected ? ProtectionState.PartiallyProtected
            : anyUnavailable ? ProtectionState.Unavailable
            : anyAttention ? ProtectionState.AttentionRequired
            : ProtectionState.Unknown;
    }
}
