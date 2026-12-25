using CueBlind.Contracts.Policy;
using CueBlind.Contracts.Protection;

namespace CueBlind.Agent.Providers;

/// <summary>
/// Internal single-channel protection provider contract. Implementations operate on one
/// media channel and must not receive or return raw media data or secrets in result types.
/// </summary>
public interface IProtectionChannelProvider : IAsyncDisposable
{
    MediaChannel Channel { get; }

    string ProviderId { get; }

    /// <summary>
    /// True after what the provider protects could not be reached, for example because the program is not
    /// running. The channel is then queried again although protection is off. Not true after an answer.
    /// </summary>
    bool IsReachabilityUnknown => false;

    ValueTask<ProtectionProviderInitResult> InitializeAsync(
        ProtectionProviderContext context,
        CancellationToken cancellationToken);

    ValueTask StartAsync(CancellationToken cancellationToken);

    ValueTask<ProtectionChannelObservation> QueryStatusAsync(CancellationToken cancellationToken);

    ValueTask<ProtectionApplyResult> ApplyAsync(
        ProtectionApplyRequest request,
        CancellationToken cancellationToken);

    ValueTask StopAsync(CancellationToken cancellationToken);
}

public sealed record ProtectionProviderOptions
{
    public static ProtectionProviderOptions Default { get; } = new();

    /// <summary>Initial internal target for the complete Apply + Verify operation.</summary>
    public TimeSpan TotalBudget { get; init; } = TimeSpan.FromMilliseconds(2500);

    public TimeSpan ApplyTimeout { get; init; } = TimeSpan.FromMilliseconds(1250);

    public TimeSpan VerifyTimeout { get; init; } = TimeSpan.FromMilliseconds(1000);

    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How often a channel that is protected or cannot be reached is queried again.</summary>
    public TimeSpan RecheckInterval { get; init; } = TimeSpan.FromSeconds(5);

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    internal void Validate()
    {
        if (TotalBudget <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(TotalBudget));
        }

        if (ApplyTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ApplyTimeout));
        }

        if (VerifyTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(VerifyTimeout));
        }

        if (ApplyTimeout + VerifyTimeout > TotalBudget)
        {
            throw new ArgumentOutOfRangeException(
                nameof(TotalBudget),
                "ApplyTimeout + VerifyTimeout must fit inside TotalBudget.");
        }

        if (StopTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(StopTimeout));
        }

        if (RecheckInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(RecheckInterval));
        }

        ArgumentNullException.ThrowIfNull(TimeProvider);
    }
}

/// <summary>Non-secret context supplied to a channel provider during initialization.</summary>
public sealed record ProtectionProviderContext
{
    private readonly Action? _requestRecheck;

    public MediaChannel Channel { get; }

    public string ProviderId { get; }

    public TimeSpan TotalBudget { get; }

    public TimeSpan ApplyTimeout { get; }

    public TimeSpan VerifyTimeout { get; }

    public ProtectionProviderContext(
        MediaChannel channel,
        string providerId,
        ProtectionProviderOptions options,
        Action? requestRecheck = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        ProtectionProviderIdentifiers.ValidateChannel(channel, nameof(channel));
        ProtectionProviderIdentifiers.ValidateIdentifier(providerId, nameof(providerId));

        Channel = channel;
        ProviderId = providerId;
        TotalBudget = options.TotalBudget;
        ApplyTimeout = options.ApplyTimeout;
        VerifyTimeout = options.VerifyTimeout;
        _requestRecheck = requestRecheck;
    }

    /// <summary>
    /// Asks for a prompt status query because the protected route may have been lost. Returns at once
    /// and is safe to call from any thread. It cannot change the status by itself.
    /// </summary>
    public void RequestRecheck() => _requestRecheck?.Invoke();
}

public sealed record ProtectionProviderError
{
    public string Code { get; }

    public ProtectionProviderError(string code)
    {
        ProtectionProviderIdentifiers.ValidateIdentifier(code, nameof(code));
        Code = code;
    }
}

public sealed record ProtectionProviderInitResult
{
    public bool Succeeded { get; }

    public ProtectionProviderError? Error { get; }

    private ProtectionProviderInitResult(bool succeeded, ProtectionProviderError? error)
    {
        Succeeded = succeeded;
        Error = error;
    }

    public static ProtectionProviderInitResult Success { get; } = new(true, null);

    public static ProtectionProviderInitResult Failed(ProtectionProviderError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new ProtectionProviderInitResult(false, error);
    }

    public static ProtectionProviderInitResult Failed(string errorCode)
    {
        return Failed(new ProtectionProviderError(errorCode));
    }
}

public enum ProtectionApplyOutcome
{
    Applied,
    Rejected,
    Failed,
    Unavailable,
}

/// <summary>
/// Result of attempting an apply or deactivate command. <see cref="ProtectionApplyOutcome.Applied"/>
/// only means the provider accepted the command; it is not proof of protection.
/// </summary>
public sealed record ProtectionApplyResult
{
    public ProtectionApplyOutcome Outcome { get; }

    public ProtectionProviderError? Error { get; }

    private ProtectionApplyResult(ProtectionApplyOutcome outcome, ProtectionProviderError? error)
    {
        ProtectionProviderIdentifiers.ValidateOutcome(outcome);
        Outcome = outcome;
        Error = error;
    }

    public bool IsApplied => Outcome == ProtectionApplyOutcome.Applied;

    public static ProtectionApplyResult Applied { get; } = new(ProtectionApplyOutcome.Applied, null);

    public static ProtectionApplyResult Rejected(ProtectionProviderError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new ProtectionApplyResult(ProtectionApplyOutcome.Rejected, error);
    }

    public static ProtectionApplyResult Rejected(string errorCode)
    {
        return Rejected(new ProtectionProviderError(errorCode));
    }

    public static ProtectionApplyResult Failed(ProtectionProviderError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new ProtectionApplyResult(ProtectionApplyOutcome.Failed, error);
    }

    public static ProtectionApplyResult Failed(string errorCode)
    {
        return Failed(new ProtectionProviderError(errorCode));
    }

    public static ProtectionApplyResult Unavailable(ProtectionProviderError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new ProtectionApplyResult(ProtectionApplyOutcome.Unavailable, error);
    }

    public static ProtectionApplyResult Unavailable(string errorCode)
    {
        return Unavailable(new ProtectionProviderError(errorCode));
    }
}

public sealed record ProtectionApplyRequest
{
    public MediaChannel Channel { get; }

    public ProtectionTarget Target { get; }

    public bool EnableProtection { get; }

    public long OperationId { get; }

    public ProtectionApplyRequest(
        MediaChannel channel,
        ProtectionTarget target,
        bool enableProtection,
        long operationId)
    {
        ProtectionProviderIdentifiers.ValidateChannel(channel, nameof(channel));
        ArgumentNullException.ThrowIfNull(target);

        if (target.Channel != channel)
        {
            throw new ArgumentException("Target channel must match the request channel.", nameof(target));
        }

        if (operationId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(operationId));
        }

        Channel = channel;
        Target = target;
        EnableProtection = enableProtection;
        OperationId = operationId;
    }
}

public sealed record ProtectionVerificationEvidence
{
    public bool TargetExists { get; }

    public bool RouteActive { get; }

    public bool PostApplyQueryMatched { get; }

    public string? EvidenceCode { get; }

    public bool IsComplete => TargetExists && RouteActive && PostApplyQueryMatched;

    /// <summary>The target was found and a post-command query matched an inactive route.</summary>
    public bool IsDeactivationConfirmed => TargetExists && !RouteActive && PostApplyQueryMatched;

    public bool IsSufficientForPartialConfirmation =>
        PostApplyQueryMatched && (TargetExists || RouteActive);

    public ProtectionVerificationEvidence(
        bool targetExists,
        bool routeActive,
        bool postApplyQueryMatched,
        string? evidenceCode = null)
    {
        if (evidenceCode is not null)
        {
            ProtectionProviderIdentifiers.ValidateIdentifier(evidenceCode, nameof(evidenceCode));
        }

        TargetExists = targetExists;
        RouteActive = routeActive;
        PostApplyQueryMatched = postApplyQueryMatched;
        EvidenceCode = evidenceCode;
    }

    public static ProtectionVerificationEvidence Complete(string? evidenceCode = null)
    {
        return new ProtectionVerificationEvidence(true, true, true, evidenceCode);
    }

    public static ProtectionVerificationEvidence None { get; } =
        new(false, false, false, null);
}

/// <summary>
/// Channel observation. Confirmed protection states are accepted only when the supplied
/// verification evidence satisfies the internal invariant; everything else is fail-closed.
/// </summary>
public sealed record ProtectionChannelObservation
{
    public const int MaxDetails = 16;

    public ProtectionState State { get; }

    public ProtectionConfirmation Confirmation { get; }

    public ProtectionVerificationEvidence Evidence { get; }

    public IReadOnlyList<string> Details { get; }

    private ProtectionChannelObservation(
        ProtectionState state,
        ProtectionConfirmation confirmation,
        ProtectionVerificationEvidence evidence,
        IReadOnlyList<string> details)
    {
        State = state;
        Confirmation = confirmation;
        Evidence = evidence;
        Details = details;
    }

    public static ProtectionChannelObservation Create(
        ProtectionState state,
        ProtectionConfirmation confirmation,
        ProtectionVerificationEvidence evidence,
        IEnumerable<string>? details = null)
    {
        ProtectionProviderIdentifiers.ValidateState(state, nameof(state));
        ProtectionProviderIdentifiers.ValidateConfirmation(confirmation, nameof(confirmation));
        ArgumentNullException.ThrowIfNull(evidence);

        string[] copiedDetails = details?.ToArray() ?? Array.Empty<string>();
        if (copiedDetails.Length > MaxDetails)
        {
            throw new ArgumentException(
                $"A channel observation may contain at most {MaxDetails} details.",
                nameof(details));
        }

        foreach (string detail in copiedDetails)
        {
            ProtectionProviderIdentifiers.ValidateIdentifier(detail, nameof(details));
        }

        if (state is ProtectionState.Protected or ProtectionState.PartiallyProtected)
        {
            if (confirmation != ProtectionConfirmation.Confirmed)
            {
                throw new ArgumentException(
                    "Protected and partially protected observations require confirmed evidence.",
                    nameof(confirmation));
            }

            if (state == ProtectionState.Protected && !evidence.IsComplete)
            {
                throw new ArgumentException(
                    "Protected requires complete verification evidence.",
                    nameof(evidence));
            }

            if (state == ProtectionState.PartiallyProtected
                && !evidence.IsSufficientForPartialConfirmation)
            {
                throw new ArgumentException(
                    "Partially protected requires matching post-query evidence.",
                    nameof(evidence));
            }
        }
        else if (confirmation != ProtectionConfirmation.Unconfirmed)
        {
            throw new ArgumentException(
                "Non-protection states must remain unconfirmed.",
                nameof(confirmation));
        }

        return new ProtectionChannelObservation(
            state,
            confirmation,
            evidence,
            Array.AsReadOnly(copiedDetails));
    }

    public static ProtectionChannelObservation Unavailable(string detail)
    {
        return Create(
            ProtectionState.Unavailable,
            ProtectionConfirmation.Unconfirmed,
            ProtectionVerificationEvidence.None,
            [detail]);
    }

    public static ProtectionChannelObservation Unknown(string detail)
    {
        return Create(
            ProtectionState.Unknown,
            ProtectionConfirmation.Unconfirmed,
            ProtectionVerificationEvidence.None,
            [detail]);
    }

    public static ProtectionChannelObservation AttentionRequired(string detail)
    {
        return Create(
            ProtectionState.AttentionRequired,
            ProtectionConfirmation.Unconfirmed,
            ProtectionVerificationEvidence.None,
            [detail]);
    }

    public static ProtectionChannelObservation VerifiedProtected(
        ProtectionVerificationEvidence evidence,
        IEnumerable<string>? details = null)
    {
        return Create(
            ProtectionState.Protected,
            ProtectionConfirmation.Confirmed,
            evidence,
            details);
    }

    public static ProtectionChannelObservation VerifiedPartiallyProtected(
        ProtectionVerificationEvidence evidence,
        IEnumerable<string>? details = null)
    {
        return Create(
            ProtectionState.PartiallyProtected,
            ProtectionConfirmation.Confirmed,
            evidence,
            details);
    }
}

public static class ProtectionProviderDetailCodes
{
    public const string NotInitialized = "provider_not_initialized";
    public const string InitializationFailed = "provider_initialization_failed";
    public const string StartFailed = "provider_start_failed";
    public const string StopFailed = "provider_stop_failed";
    public const string Stopped = "provider_stopped";
    public const string VerificationPending = "provider_verification_pending";
    public const string VerificationFailed = "provider_verification_failed";
    public const string QueryFailed = "provider_query_failed";
    public const string ApplyFailed = "provider_apply_failed";
    public const string ApplyRejected = "provider_apply_rejected";
    public const string Unavailable = "provider_unavailable";
    public const string CoordinatorUnavailable = "provider_coordinator_unavailable";
    public const string OperationTimedOut = "provider_operation_timed_out";
    public const string OperationCanceled = "provider_operation_canceled";
    public const string Quarantined = "provider_quarantined";
    public const string InitializationPending = "provider_initialization_pending";
    public const string DeactivationUnconfirmed = "provider_deactivation_unconfirmed";

    public static string NotConfigured(MediaChannel channel) => $"{GetName(channel)}_protection_not_configured";

    public static string DisabledByUser(MediaChannel channel) => $"{GetName(channel)}_protection_disabled_by_user";

    /// <summary>The name of a channel in detail codes and in messages.</summary>
    public static string GetName(MediaChannel channel) => channel switch
    {
        MediaChannel.Camera => "camera",
        MediaChannel.Screen => "screen",
        MediaChannel.Audio => "audio",
        _ => throw new ArgumentOutOfRangeException(nameof(channel)),
    };
}

internal static class ProtectionProviderIdentifiers
{
    public static void ValidateChannel(MediaChannel channel, string parameterName)
    {
        if (!Enum.IsDefined(channel))
        {
            throw new ArgumentOutOfRangeException(parameterName);
        }
    }

    public static void ValidateOutcome(ProtectionApplyOutcome outcome)
    {
        if (!Enum.IsDefined(outcome))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome));
        }
    }

    public static void ValidateState(ProtectionState state, string parameterName)
    {
        if (!Enum.IsDefined(state))
        {
            throw new ArgumentOutOfRangeException(parameterName);
        }
    }

    public static void ValidateConfirmation(ProtectionConfirmation confirmation, string parameterName)
    {
        if (!Enum.IsDefined(confirmation))
        {
            throw new ArgumentOutOfRangeException(parameterName);
        }
    }

    public static void ValidateIdentifier(string? value, string parameterName)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64)
        {
            throw new ArgumentException("Identifier must be 1-64 ASCII characters.", parameterName);
        }

        if (!char.IsAsciiLetterOrDigit(value[0]))
        {
            throw new ArgumentException(
                "Identifier must start with an ASCII letter or digit.",
                parameterName);
        }

        foreach (char c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '.' && c != '_' && c != ':' && c != '-')
            {
                throw new ArgumentException(
                    "Identifier contains an invalid character.",
                    parameterName);
            }
        }

        if (value.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("Identifier must not contain '..'.", parameterName);
        }
    }
}
