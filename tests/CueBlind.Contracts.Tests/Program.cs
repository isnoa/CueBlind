using System.Text;
using CueBlind.Contracts;
using CueBlind.Contracts.Ipc;
using CueBlind.Contracts.Policy;
using CueBlind.Contracts.Protection;

namespace CueBlind.Contracts.Tests;

internal static class Program
{
    private static int Main()
    {
        var tests = new (string Name, Action Run)[]
        {
            (nameof(ProtectionObservation_ValidTransitions), ProtectionObservation_ValidTransitions),
            (nameof(ProtectionObservation_InvalidTransitionsRejected), ProtectionObservation_InvalidTransitionsRejected),
            (nameof(ProtectionStatus_AggregatesIndependentChannels), ProtectionStatus_AggregatesIndependentChannels),
            (nameof(ProtectionStatus_RejectsInvalidDetails), ProtectionStatus_RejectsInvalidDetails),
            (nameof(Policy_IndependentAudioVideoSelection), Policy_IndependentAudioVideoSelection),
            (nameof(Policy_ManualModeRequiresUserAttention), Policy_ManualModeRequiresUserAttention),
            (nameof(Policy_AutomaticModeRequestsOnlyEnabledChannels), Policy_AutomaticModeRequestsOnlyEnabledChannels),
            (nameof(Policy_DisallowedTargetIsDenied), Policy_DisallowedTargetIsDenied),
            (nameof(Allowlist_ValidatesEntriesAndRejectsDuplicates), Allowlist_ValidatesEntriesAndRejectsDuplicates),
            (nameof(SensitiveContext_ComputesConfidenceAndValidatesOrigin), SensitiveContext_ComputesConfidenceAndValidatesOrigin),
            (nameof(Ipc_NormalMessagesRoundTrip), Ipc_NormalMessagesRoundTrip),
            (nameof(ProtectionStatusMessage_PublicFactoryRequiresStatus), ProtectionStatusMessage_PublicFactoryRequiresStatus),
            (nameof(Ipc_ErrorResponseRoundTrip), Ipc_ErrorResponseRoundTrip),
            (nameof(Ipc_ErrorMessagesAreCanonicalOnly), Ipc_ErrorMessagesAreCanonicalOnly),
            (nameof(Ipc_InvalidJsonRejected), Ipc_InvalidJsonRejected),
            (nameof(Ipc_InvalidEscapedTextRejected), Ipc_InvalidEscapedTextRejected),
            (nameof(Ipc_StrictTextAndDepthValidation), Ipc_StrictTextAndDepthValidation),
            (nameof(Ipc_UnknownMessageTypeRejected), Ipc_UnknownMessageTypeRejected),
            (nameof(Ipc_ProtocolVersionMismatchRejected), Ipc_ProtocolVersionMismatchRejected),
            (nameof(Ipc_UnderstandsOtherVersionsOfTheExtension), Ipc_UnderstandsOtherVersionsOfTheExtension),
            (nameof(Ipc_MessageSizeLimitExceeded), Ipc_MessageSizeLimitExceeded),
            (nameof(Ipc_RequestIdValidation), Ipc_RequestIdValidation),
            (nameof(Ipc_RejectsUnknownAndForbiddenFields), Ipc_RejectsUnknownAndForbiddenFields),
            (nameof(Ipc_RejectsInvalidPayloads), Ipc_RejectsInvalidPayloads),
            (nameof(Ipc_ValidatesDetailsBoundaries), Ipc_ValidatesDetailsBoundaries),
        };

        int failed = 0;
        foreach (var (name, run) in tests)
        {
            try
            {
                run();
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        Console.WriteLine($"{tests.Length - failed} passed, {failed} failed, {tests.Length} total");
        return failed == 0 ? 0 : 1;
    }

    private static ProtectionAllowlist CreateAllowlist()
    {
        return ProtectionAllowlist.Create(
        [
            ProtectionTarget.Create(
                "obs_profile",
                "obs64.exe",
                "obs.scene.privacy",
                MediaChannel.Audio),
            ProtectionTarget.Create(
                "obs_video",
                "obs64.exe",
                "obs.filter.video_privacy",
                MediaChannel.Camera),
        ]);
    }

    private static SensitiveContextDetection CreateDetection()
    {
        return SensitiveContextDetection.Create(
            "https://example.test",
            new SensitiveContextSignals(
                UrlKeywordMatched: true,
                PasswordInputPresent: true,
                AuthFormHintPresent: false));
    }

    private static void ProtectionObservation_ValidTransitions()
    {
        ProtectionObservation observation = ProtectionObservation.Unconfirmed(ProtectionState.Unknown);
        AssertEqual(ProtectionState.Unknown, observation.State, "initial state");

        observation = observation.TransitionTo(ProtectionState.Unavailable, ProtectionConfirmation.Unconfirmed);
        AssertEqual(ProtectionState.Unavailable, observation.State, "disconnect state");

        observation = observation.TransitionTo(ProtectionState.AttentionRequired, ProtectionConfirmation.Unconfirmed);
        AssertEqual(ProtectionState.AttentionRequired, observation.State, "attention state");

        observation = observation.TransitionTo(ProtectionState.PartiallyProtected, ProtectionConfirmation.Confirmed);
        AssertEqual(ProtectionState.PartiallyProtected, observation.State, "partial state");
        AssertTrue(!observation.IsConfirmedProtected, "partial protection is not full protection");

        observation = observation.TransitionTo(ProtectionState.Protected, ProtectionConfirmation.Confirmed);
        AssertTrue(observation.IsConfirmedProtected, "confirmed protected state");

        observation = observation.TransitionTo(ProtectionState.PartiallyProtected, ProtectionConfirmation.Confirmed);
        AssertEqual(ProtectionState.PartiallyProtected, observation.State, "regression to partial state");

        observation = observation.TransitionTo(ProtectionState.Unknown, ProtectionConfirmation.Unconfirmed);
        AssertEqual(ProtectionState.Unknown, observation.State, "verification lost");
        AssertTrue(!observation.IsConfirmedProtected, "unknown is not protected");
    }

    private static void ProtectionObservation_InvalidTransitionsRejected()
    {
        AssertThrows<ContractValidationException>(
            () => ProtectionObservation.Unconfirmed(ProtectionState.Protected),
            "unconfirmed Protected");
        AssertThrows<ContractValidationException>(
            () => ProtectionObservation.Unconfirmed(ProtectionState.PartiallyProtected),
            "unconfirmed PartiallyProtected");
        AssertThrows<ContractValidationException>(
            () => ProtectionObservation.Confirmed(ProtectionState.Unknown),
            "confirmed Unknown");
        AssertThrows<ContractValidationException>(
            () => ProtectionObservation.Confirmed((ProtectionState)99),
            "undefined state");

        ProtectionObservation confirmedProtected = ProtectionObservation.Confirmed(ProtectionState.Protected);
        AssertThrows<ContractValidationException>(
            () => confirmedProtected.TransitionTo(ProtectionState.Protected, ProtectionConfirmation.Unconfirmed),
            "Protected to Protected without confirmation");
        AssertThrows<ContractValidationException>(
            () => confirmedProtected.TransitionTo(ProtectionState.PartiallyProtected, ProtectionConfirmation.Unconfirmed),
            "Protected to PartiallyProtected without confirmation");
    }

    private static void ProtectionStatus_AggregatesIndependentChannels()
    {
        ProtectionStatus status = ProtectionStatus.Create(
            ProtectionObservation.Unconfirmed(ProtectionState.Unavailable),
            ProtectionObservation.Unconfirmed(ProtectionState.Unavailable),
            ProtectionObservation.Confirmed(ProtectionState.Protected),
            ["video_output_not_configured"]);

        AssertEqual(ProtectionState.Protected, status.Audio.State, "audio state is independent");
        AssertEqual(ProtectionState.Unavailable, status.Camera.State, "video state is independent");
        AssertEqual(ProtectionState.PartiallyProtected, status.Overall, "protected audio + unavailable video");
        AssertEqual(ProtectionState.PartiallyProtected, ProtectionStatus.Aggregate(
            ProtectionState.Protected,
            ProtectionState.AttentionRequired), "protected + attention");
        AssertEqual(ProtectionState.Protected, ProtectionStatus.Aggregate(
            ProtectionState.Protected,
            ProtectionState.Protected), "both protected");
        AssertEqual(ProtectionState.Unavailable, ProtectionStatus.Aggregate(
            ProtectionState.Unavailable,
            ProtectionState.Unknown), "connection loss dominates unknown");
        AssertEqual(ProtectionState.AttentionRequired, ProtectionStatus.Aggregate(
            ProtectionState.AttentionRequired,
            ProtectionState.Unknown), "attention with unknown");
        AssertEqual(ProtectionState.Unknown, ProtectionStatus.Aggregate(
            ProtectionState.Unknown,
            ProtectionState.Unknown), "unknown aggregate");
    }

    private static void ProtectionStatus_RejectsInvalidDetails()
    {
        ProtectionObservation ok = ProtectionObservation.Unconfirmed(ProtectionState.Unknown);
        AssertThrows<ContractValidationException>(
            () => ProtectionStatus.Create(ok, ok, ok, ["invalid detail"]),
            "detail code with whitespace");
        AssertThrows<ContractValidationException>(
            () => ProtectionStatus.Create(ok, ok, ok, Enumerable.Repeat("ok_code", 33)),
            "too many details");
        AssertThrows<ArgumentNullException>(
            () => ProtectionStatus.Create(ok, ok, null!),
            "null audio observation");
    }

    private static void Policy_IndependentAudioVideoSelection()
    {
        ProtectionPolicy policy = ProtectionPolicy.Create(
            ProtectionMode.Automatic,
            cameraProtectionEnabled: false,
            screenProtectionEnabled: false,
            audioProtectionEnabled: false,
            CreateAllowlist());

        ProtectionPolicy audioOnly = policy.WithChannel(MediaChannel.Camera, false).WithChannel(MediaChannel.Audio, true);
        AssertTrue(audioOnly.AudioProtectionEnabled, "audio enabled");
        AssertTrue(!audioOnly.CameraProtectionEnabled, "video remains disabled");

        ProtectionPolicy videoOnly = policy.WithChannel(MediaChannel.Camera, true).WithChannel(MediaChannel.Audio, false);
        AssertTrue(!videoOnly.AudioProtectionEnabled, "audio remains disabled");
        AssertTrue(videoOnly.CameraProtectionEnabled, "video enabled");

        ProtectionPolicy both = policy.WithChannel(MediaChannel.Camera, true).WithChannel(MediaChannel.Audio, true);
        AssertTrue(both.AudioProtectionEnabled && both.CameraProtectionEnabled, "both enabled");
        AssertTrue(!both.ScreenProtectionEnabled && !both.IsEnabled(MediaChannel.Screen), "the screen is chosen on its own");
        ProtectionPolicy screenOnly = policy.WithChannel(MediaChannel.Screen, true);
        AssertTrue(
            screenOnly is { ScreenProtectionEnabled: true, CameraProtectionEnabled: false, AudioProtectionEnabled: false },
            "and nothing else with it");
        AssertTrue(screenOnly.IsAnyEnabled && !policy.IsAnyEnabled, "something is on");
    }

    private static void Policy_ManualModeRequiresUserAttention()
    {
        ProtectionPolicy policy = ProtectionPolicy.Create(
            ProtectionMode.Manual,
            cameraProtectionEnabled: true,
            screenProtectionEnabled: true,
            audioProtectionEnabled: true,
            CreateAllowlist());

        PolicyDecision decision = policy.EvaluateSensitiveContext(CreateDetection(), "obs_profile");
        AssertTrue(decision.TargetAllowed, "known target allowed");
        AssertTrue(!decision.AnyProtectionRequested, "manual mode never auto-requests protection");
        AssertTrue(decision.RequiresUserAttention, "manual mode requires user action");

        SensitiveContextDetection noSignals = SensitiveContextDetection.Create(
            null,
            new SensitiveContextSignals(false, false, false));
        PolicyDecision idle = policy.EvaluateSensitiveContext(noSignals, "obs_profile");
        AssertTrue(!idle.RequiresUserAttention, "no sensitive context requires no attention");
        AssertTrue(!idle.AnyProtectionRequested, "no sensitive context requests nothing");
    }

    private static void Policy_AutomaticModeRequestsOnlyEnabledChannels()
    {
        ProtectionAllowlist allowlist = CreateAllowlist();
        SensitiveContextDetection detection = CreateDetection();

        ProtectionPolicy audioOnly = ProtectionPolicy.Create(
            ProtectionMode.Automatic,
            cameraProtectionEnabled: false,
            screenProtectionEnabled: false,
            audioProtectionEnabled: true,
            allowlist);
        PolicyDecision audioDecision = audioOnly.EvaluateSensitiveContext(detection, "obs_profile");
        AssertTrue(audioDecision.TargetAllowed, "target allowed");
        AssertTrue(audioDecision.AudioProtectionRequested, "audio requested automatically");
        AssertTrue(!audioDecision.CameraProtectionRequested, "video not requested when disabled");
        AssertTrue(!audioDecision.RequiresUserAttention, "enabled automatic protection needs no prompt");

        ProtectionPolicy videoOnly = ProtectionPolicy.Create(
            ProtectionMode.Automatic,
            cameraProtectionEnabled: true,
            screenProtectionEnabled: true,
            audioProtectionEnabled: false,
            allowlist);
        PolicyDecision videoDecision = videoOnly.EvaluateSensitiveContext(detection, "obs_profile");
        AssertTrue(!videoDecision.AudioProtectionRequested, "audio not requested when disabled");
        AssertTrue(videoDecision.CameraProtectionRequested, "video requested automatically");

        ProtectionPolicy disabled = ProtectionPolicy.Create(
            ProtectionMode.Automatic,
            cameraProtectionEnabled: false,
            screenProtectionEnabled: false,
            audioProtectionEnabled: false,
            allowlist);
        PolicyDecision disabledDecision = disabled.EvaluateSensitiveContext(detection, "obs_profile");
        AssertTrue(!disabledDecision.AnyProtectionRequested, "disabled channels request nothing");
        AssertTrue(disabledDecision.RequiresUserAttention, "automatic mode without any channel requires attention");

        SensitiveContextDetection lowDetection = SensitiveContextDetection.Create(
            "https://example.test",
            new SensitiveContextSignals(true, false, false));
        PolicyDecision lowDecision = audioOnly.EvaluateSensitiveContext(lowDetection, "obs_profile");
        AssertEqual(DetectionConfidence.Low, lowDetection.Confidence, "low confidence detection");
        AssertTrue(lowDecision.AudioProtectionRequested, "low confidence still requests enabled automatic channel");

        SensitiveContextDetection mediumDetection = SensitiveContextDetection.Create(
            null,
            new SensitiveContextSignals(false, true, false));
        PolicyDecision mediumDecision = audioOnly.EvaluateSensitiveContext(mediumDetection, "obs_profile");
        AssertEqual(DetectionConfidence.Medium, mediumDetection.Confidence, "medium confidence detection");
        AssertTrue(mediumDecision.AudioProtectionRequested, "medium confidence still requests enabled automatic channel");
    }

    private static void Policy_DisallowedTargetIsDenied()
    {
        ProtectionPolicy policy = ProtectionPolicy.Create(
            ProtectionMode.Automatic,
            cameraProtectionEnabled: true,
            screenProtectionEnabled: true,
            audioProtectionEnabled: true,
            CreateAllowlist());

        PolicyDecision decision = policy.EvaluateSensitiveContext(CreateDetection(), "unregistered_target");
        AssertTrue(!decision.TargetAllowed, "unregistered target denied");
        AssertTrue(!decision.AnyProtectionRequested, "denied target requests nothing");
        AssertTrue(decision.RequiresUserAttention, "denied target requires attention");

        AssertThrows<ArgumentNullException>(
            () => ProtectionPolicy.Create(ProtectionMode.Automatic, false, false, true, null!),
            "null allowlist");
    }

    private static void Allowlist_ValidatesEntriesAndRejectsDuplicates()
    {
        AssertThrows<ContractValidationException>(
            () => ProtectionTarget.Create("", "obs64.exe", "obs.scene.privacy", MediaChannel.Audio),
            "empty target ID");
        AssertThrows<ContractValidationException>(
            () => ProtectionTarget.Create("obs_profile", "obs64.exe", "obs/scene", MediaChannel.Audio),
            "slash in media path");
        AssertThrows<ContractValidationException>(
            () => ProtectionTarget.Create("obs_profile", "obs64.exe", "obs..scene", MediaChannel.Audio),
            "path traversal-like media path");
        AssertThrows<ContractValidationException>(
            () => ProtectionTarget.Create(new string('a', 65), "obs64.exe", "obs.scene.privacy", MediaChannel.Audio),
            "oversized identifier");
        AssertThrows<ContractValidationException>(
            () => ProtectionTarget.Create("obs_profile", "obs64.exe", "obs.scene.privacy", (MediaChannel)99),
            "undefined channel");
        foreach (string invalidStart in new[] { "_obs", ".obs", "-obs" })
        {
            AssertThrows<ContractValidationException>(
                () => ProtectionTarget.Create(invalidStart, "obs64.exe", "obs.scene.privacy", MediaChannel.Audio),
                $"invalid leading character in identifier: {invalidStart}");
        }

        ProtectionTarget target = ProtectionTarget.Create(
            "obs_profile",
            "obs64.exe",
            "obs.scene.privacy",
            MediaChannel.Audio);
        ProtectionAllowlist allowlist = ProtectionAllowlist.Create([target]);

        AssertTrue(allowlist.Contains("obs_profile"), "registered target found");
        AssertTrue(!allowlist.Contains("unregistered"), "unregistered target absent");
        AssertTrue(!allowlist.Contains(null), "null target absent");
        AssertTrue(allowlist.TryGet("obs_profile", out ProtectionTarget? resolved) && resolved == target, "target resolves");
        AssertTrue(allowlist.IsAllowed(target), "exact target allowed");
        AssertTrue(
            !allowlist.IsAllowed(
                ProtectionTarget.Create("obs_profile", "other.exe", "obs.scene.privacy", MediaChannel.Audio)),
            "target ID with different application is not equal");
        AssertTrue(allowlist.IsAllowed("obs64.exe", "obs.scene.privacy", MediaChannel.Audio), "app/path allowed");
        AssertTrue(!allowlist.IsAllowed("obs64.exe", "obs.scene.other", MediaChannel.Audio), "unknown path denied");
        AssertTrue(!allowlist.IsAllowed("obs64.exe", "obs.scene.privacy", MediaChannel.Camera), "wrong channel denied");

        AssertThrows<ContractValidationException>(
            () => ProtectionAllowlist.Create([target, target]),
            "duplicate target ID");
        AssertThrows<ArgumentNullException>(
            () => ProtectionAllowlist.Create([target, null!]),
            "null allowlist entry");

        ProtectionTarget[] maxEntries = Enumerable.Range(0, ProtectionAllowlist.MaxTargets)
            .Select(index => ProtectionTarget.Create(
                $"target_{index}",
                "obs64.exe",
                $"obs.path.{index}",
                MediaChannel.Audio))
            .ToArray();
        AssertEqual(64, ProtectionAllowlist.Create(maxEntries).Targets.Count, "allowlist accepts 64 entries");
        AssertThrows<ContractValidationException>(
            () => ProtectionAllowlist.Create(maxEntries.Append(
                ProtectionTarget.Create("target_64", "obs64.exe", "obs.path.64", MediaChannel.Audio))),
            "allowlist rejects 65 entries");
    }

    private static void SensitiveContext_ComputesConfidenceAndValidatesOrigin()
    {
        AssertEqual(
            DetectionConfidence.Low,
            SensitiveContextDetection.EvaluateConfidence(new SensitiveContextSignals(true, false, false)),
            "URL keyword only");
        AssertEqual(
            DetectionConfidence.Medium,
            SensitiveContextDetection.EvaluateConfidence(new SensitiveContextSignals(false, true, false)),
            "password input only");
        AssertEqual(
            DetectionConfidence.Medium,
            SensitiveContextDetection.EvaluateConfidence(new SensitiveContextSignals(false, false, true)),
            "auth form hint only");
        AssertEqual(
            DetectionConfidence.High,
            SensitiveContextDetection.EvaluateConfidence(new SensitiveContextSignals(true, true, false)),
            "URL and password");
        AssertEqual(
            DetectionConfidence.None,
            SensitiveContextDetection.EvaluateConfidence(new SensitiveContextSignals(false, false, false)),
            "no signals");

        AssertTrue(SensitiveContextDetection.IsValidOrigin("https://example.test"), "https origin");
        AssertTrue(SensitiveContextDetection.IsValidOrigin("http://localhost:8080"), "http origin with port");
        AssertTrue(SensitiveContextDetection.IsValidOrigin("https://xn--bcher-kva.example"), "punycode origin");
        AssertTrue(SensitiveContextDetection.IsValidOrigin("http://[::1]:8080"), "IPv6 origin");
        AssertTrue(!SensitiveContextDetection.IsValidOrigin("HTTPS://EXAMPLE.TEST"), "uppercase origin rejected");
        AssertTrue(!SensitiveContextDetection.IsValidOrigin("https://example.test/"), "trailing slash rejected");
        AssertTrue(!SensitiveContextDetection.IsValidOrigin("https://example.test:443"), "default https port rejected");
        AssertTrue(!SensitiveContextDetection.IsValidOrigin("http://example.test:80"), "default http port rejected");
        AssertTrue(!SensitiveContextDetection.IsValidOrigin("https://bücher.example"), "Unicode IDN rejected");
        AssertTrue(!SensitiveContextDetection.IsValidOrigin("https://under_score.test"), "underscore host rejected");
        AssertTrue(!SensitiveContextDetection.IsValidOrigin("https://example.test."), "trailing dot rejected");
        AssertTrue(!SensitiveContextDetection.IsValidOrigin("https://example.test/login"), "path rejected");
        AssertTrue(!SensitiveContextDetection.IsValidOrigin("https://example.test/?q=1"), "query rejected");
        AssertTrue(!SensitiveContextDetection.IsValidOrigin("https://example.test/#section"), "fragment rejected");
        AssertTrue(!SensitiveContextDetection.IsValidOrigin("https://user@example.test"), "userinfo rejected");
        AssertTrue(!SensitiveContextDetection.IsValidOrigin("javascript:alert(1)"), "non-http scheme rejected");

        AssertThrows<ContractValidationException>(
            () => SensitiveContextDetection.Create("https://example.test/login", new SensitiveContextSignals(true, false, false)),
            "full URL rejected");
    }

    private static void Ipc_NormalMessagesRoundTrip()
    {
        SensitiveContextDetectedMessage detected = SensitiveContextDetectedMessage.Create("req-1", CreateDetection());
        ProtocolParseResult detectedResult = ProtocolCodec.Parse(ProtocolCodec.Serialize(detected));
        AssertTrue(detectedResult.IsSuccess && detectedResult.Message is SensitiveContextDetectedMessage, "detected parsed");
        var parsedDetected = (SensitiveContextDetectedMessage)detectedResult.Message!;
        AssertEqual(2, parsedDetected.SchemaVersion, "schema version");
        AssertEqual("sensitive_context.detected", parsedDetected.Type, "detected type");
        AssertEqual("req-1", parsedDetected.RequestId, "detected request ID");
        AssertEqual("https://example.test", parsedDetected.Origin, "detected origin");
        AssertEqual(DetectionConfidence.High, parsedDetected.Confidence, "detected confidence");
        AssertTrue(parsedDetected.Signals.UrlKeywordMatched && parsedDetected.Signals.PasswordInputPresent, "signals preserved");
        AssertTrue(!parsedDetected.Signals.AuthFormHintPresent, "false signal preserved");

        SensitiveContextDetectedMessage withoutOrigin = SensitiveContextDetectedMessage.Create(
            "req-1b",
            new SensitiveContextSignals(false, false, false));
        ProtocolParseResult withoutOriginResult = ProtocolCodec.Parse(ProtocolCodec.Serialize(withoutOrigin));
        AssertTrue(withoutOriginResult.IsSuccess && withoutOriginResult.Message is SensitiveContextDetectedMessage, "origin omitted parsed");
        var parsedWithoutOrigin = (SensitiveContextDetectedMessage)withoutOriginResult.Message!;
        AssertTrue(parsedWithoutOrigin.Origin is null, "omitted origin stays null");
        AssertEqual(DetectionConfidence.None, parsedWithoutOrigin.Confidence, "none confidence preserved");

        ProtectionSetMessage set = ProtectionSetMessage.Create(
            "req-2",
            "obs_profile",
            cameraProtection: false,
            screenProtection: false,
            audioProtection: true,
            ProtectionSetSource.UserAction);
        ProtocolParseResult setResult = ProtocolCodec.Parse(ProtocolCodec.Serialize(set));
        AssertTrue(setResult.IsSuccess && setResult.Message is ProtectionSetMessage, "set parsed");
        var parsedSet = (ProtectionSetMessage)setResult.Message!;
        AssertEqual("obs_profile", parsedSet.Target, "target preserved");
        AssertTrue(parsedSet.AudioProtection, "audio preserved");
        AssertTrue(!parsedSet.CameraProtection, "video preserved");
        AssertEqual(ProtectionSetSource.UserAction, parsedSet.Source, "source preserved");

        byte[] queryBytes = ProtocolCodec.Serialize(ProtectionQueryMessage.Create("req-query"));
        AssertEqual(
            """{"schemaVersion":2,"type":"protection.query","requestId":"req-query"}""",
            Encoding.UTF8.GetString(queryBytes),
            "query carries only the envelope");
        ProtocolParseResult queryResult = ProtocolCodec.Parse(queryBytes);
        AssertTrue(queryResult.IsSuccess && queryResult.Message is ProtectionQueryMessage, "query parsed");
        AssertEqual("req-query", queryResult.Message!.RequestId, "query request ID preserved");

        ProtectionStatus status = ProtectionStatus.Create(
            ProtectionObservation.Unconfirmed(ProtectionState.AttentionRequired),
            ProtectionObservation.Unconfirmed(ProtectionState.AttentionRequired),
            ProtectionObservation.Confirmed(ProtectionState.Protected),
            ["video_output_not_configured"]);
        ProtectionStatusMessage statusMessage = ProtectionStatusMessage.Create("req-3", status);
        ProtocolParseResult statusResult = ProtocolCodec.Parse(ProtocolCodec.Serialize(statusMessage));
        AssertTrue(statusResult.IsSuccess && statusResult.Message is ProtectionStatusMessage, "status parsed");
        var parsedStatus = (ProtectionStatusMessage)statusResult.Message!;
        AssertEqual(ProtectionState.PartiallyProtected, parsedStatus.Overall, "overall preserved");
        AssertEqual(ProtectionState.Protected, parsedStatus.Audio, "audio preserved");
        AssertEqual(ProtectionState.AttentionRequired, parsedStatus.Camera, "video preserved");
        AssertTrue(parsedStatus.Details.SequenceEqual(["video_output_not_configured"]), "details preserved");

        string serialized = Encoding.UTF8.GetString(ProtocolCodec.Serialize(statusMessage));
        AssertTrue(!serialized.Contains("audioData", StringComparison.OrdinalIgnoreCase), "no raw media in output");
        AssertTrue(serialized.Contains("\"overall\":\"partially_protected\"", StringComparison.Ordinal), "wire state name");
    }

    private static void ProtectionStatusMessage_PublicFactoryRequiresStatus()
    {
        ProtectionStatus status = ProtectionStatus.Create(
            ProtectionObservation.Unconfirmed(ProtectionState.AttentionRequired),
            ProtectionObservation.Unconfirmed(ProtectionState.AttentionRequired),
            ProtectionObservation.Confirmed(ProtectionState.Protected),
            ["video_needs_action"]);
        ProtectionStatusMessage message = ProtectionStatusMessage.Create("req-status", status);
        AssertEqual(ProtectionState.PartiallyProtected, message.Overall, "message uses status aggregate");

        AssertThrows<ContractValidationException>(
            () => ProtectionStatus.Create(
                ProtectionObservation.Unconfirmed(ProtectionState.Unknown),
                ProtectionObservation.Unconfirmed(ProtectionState.Unknown),
                ProtectionObservation.Unconfirmed(ProtectionState.Protected)),
            "unconfirmed protected status cannot be created for message");

        const string trustedWire =
            """{"schemaVersion":2,"type":"protection.status","requestId":"req-wire","overall":"partially_protected","camera":"attention_required","screen":"attention_required","audio":"protected","details":[]}""";
        ProtocolParseResult parsed = ProtocolCodec.Parse(trustedWire);
        AssertTrue(parsed.IsSuccess && parsed.Message is ProtectionStatusMessage, "wire protected status parses");
        AssertEqual(ProtectionState.PartiallyProtected, ((ProtectionStatusMessage)parsed.Message!).Overall, "wire aggregate preserved");
    }

    private static void Ipc_ErrorResponseRoundTrip()
    {
        ProtocolErrorMessage error = ProtocolErrorMessage.Create(
            "req-4",
            ProtocolErrorCode.InvalidSchema);
        ProtocolParseResult parsed = ProtocolCodec.Parse(ProtocolCodec.Serialize(error));
        AssertTrue(parsed.IsSuccess && parsed.Message is ProtocolErrorMessage, "error parsed");
        var parsedError = (ProtocolErrorMessage)parsed.Message!;
        AssertEqual("protocol.error", parsedError.Type, "error type");
        AssertEqual("req-4", parsedError.RequestId, "error request ID");
        AssertEqual(ProtocolErrorCode.InvalidSchema, parsedError.Code, "error code");
        AssertEqual(ProtocolErrorMessages.For(ProtocolErrorCode.InvalidSchema), parsedError.Message, "error message");

        ProtocolErrorMessage noRequestId = ProtocolErrorMessage.Create(
            null,
            ProtocolErrorCode.MessageTooLarge);
        ProtocolParseResult parsedNoRequestId = ProtocolCodec.Parse(ProtocolCodec.Serialize(noRequestId));
        AssertTrue(parsedNoRequestId.IsSuccess && parsedNoRequestId.Message is ProtocolErrorMessage, "null request ID error parsed");
        AssertTrue(parsedNoRequestId.Message!.RequestId is null, "null request ID preserved");

        ProtocolParseResult failure = ProtocolCodec.Parse("{");
        AssertTrue(!failure.IsSuccess && failure.Error is not null, "parse failure produced error");
        ProtocolParseResult responseRoundTrip = ProtocolCodec.Parse(
            ProtocolCodec.Serialize(failure.Error!.ToMessage()));
        AssertTrue(responseRoundTrip.IsSuccess && responseRoundTrip.Message is ProtocolErrorMessage, "failure to error message");
    }

    private static void Ipc_ErrorMessagesAreCanonicalOnly()
    {
        foreach (ProtocolErrorCode code in Enum.GetValues<ProtocolErrorCode>())
        {
            ProtocolErrorMessage message = ProtocolErrorMessage.Create("req-err", code);
            ProtocolParseResult parsed = ProtocolCodec.Parse(ProtocolCodec.Serialize(message));
            AssertTrue(parsed.IsSuccess && parsed.Message is ProtocolErrorMessage, $"catalog round trip for {code}");
            var parsedMessage = (ProtocolErrorMessage)parsed.Message!;
            AssertEqual(code, parsedMessage.Code, $"code preserved for {code}");
            AssertEqual(ProtocolErrorMessages.For(code), parsedMessage.Message, $"canonical message for {code}");
        }

        const string arbitraryMessage =
            """{"schemaVersion":2,"type":"protocol.error","requestId":"req-1","code":"invalid_json","message":"<script>alert(1)</script>"}""";
        AssertEqual(
            ProtocolErrorCode.InvalidSchema,
            ProtocolCodec.Parse(arbitraryMessage).Error!.Code,
            "non-catalog error message rejected");

        const string missingRequestId =
            """{"schemaVersion":2,"type":"protocol.error","code":"invalid_json","message":"Message is not valid JSON."}""";
        AssertEqual(
            ProtocolErrorCode.InvalidSchema,
            ProtocolCodec.Parse(missingRequestId).Error!.Code,
            "missing error requestId rejected");

        const string numericRequestId =
            """{"schemaVersion":2,"type":"protocol.error","requestId":123,"code":"invalid_json","message":"Message is not valid JSON."}""";
        AssertEqual(
            ProtocolErrorCode.InvalidRequestId,
            ProtocolCodec.Parse(numericRequestId).Error!.Code,
            "numeric error requestId rejected");

        const string unknownCode =
            """{"schemaVersion":2,"type":"protocol.error","requestId":"req-1","code":"executed","message":"Message is not valid JSON."}""";
        AssertEqual(
            ProtocolErrorCode.InvalidSchema,
            ProtocolCodec.Parse(unknownCode).Error!.Code,
            "unknown error code rejected");

        const string invalidFieldWithCorrelationId =
            """{"schemaVersion":2,"type":"protocol.error","requestId":"req-9","code":"invalid_json","message":"Message is not valid JSON.","extra":true}""";
        ProtocolParseResult invalidFieldResult = ProtocolCodec.Parse(invalidFieldWithCorrelationId);
        AssertEqual(ProtocolErrorCode.InvalidSchema, invalidFieldResult.Error!.Code, "error field invalid");
        AssertEqual("req-9", invalidFieldResult.Error.RequestId, "valid request ID retained on error field failure");
    }

    private static void Ipc_InvalidEscapedTextRejected()
    {
        // Half of a surrogate pair is allowed by the JSON grammar but is no text.
        foreach (string json in new[]
        {
            """{"schemaVersion":2,"type":"\ud800","requestId":"r1"}""",
            """{"schemaVersion":2,"type":"protection.query","requestId":"\ud800"}""",
            """{"schemaVersion":2,"type":"protection.query","requestId":"r1","\ud800":1}""",
        })
        {
            AssertEqual(ProtocolErrorCode.InvalidJson, ProtocolCodec.Parse(json).Error?.Code, json);
        }
    }

    private static void Ipc_InvalidJsonRejected()
    {
        foreach (string payload in new[] { "{", "{\"schemaVersion\":2,}", "/* comment */ {}", "", "null", "[]" })
        {
            ProtocolParseResult result = ProtocolCodec.Parse(payload);
            AssertTrue(!result.IsSuccess && result.Error is not null, $"rejected JSON: {payload}");
        }

        AssertEqual(
            ProtocolErrorCode.InvalidJson,
            ProtocolCodec.Parse("{").Error!.Code,
            "malformed JSON code");
        AssertEqual(
            ProtocolErrorCode.InvalidJson,
            ProtocolCodec.Parse("{\"schemaVersion\":2,}").Error!.Code,
            "trailing comma code");
        AssertEqual(
            ProtocolErrorCode.InvalidJson,
            ProtocolCodec.Parse("/* comment */ {}").Error!.Code,
            "comment code");
        AssertEqual(
            ProtocolErrorCode.InvalidSchema,
            ProtocolCodec.Parse("[]").Error!.Code,
            "non-object root code");
    }

    private static void Ipc_StrictTextAndDepthValidation()
    {
        const string loneSurrogate =
            "{\"schemaVersion\":2,\"type\":\"protocol.error\",\"requestId\":null,\"code\":\"invalid_json\",\"message\":\"\uD800\"}";
        AssertEqual(
            ProtocolErrorCode.InvalidJson,
            ProtocolCodec.Parse(loneSurrogate).Error!.Code,
            "lone surrogate rejected without replacement");

        byte[] invalidUtf8 = [0xFF, 0xFE];
        AssertEqual(
            ProtocolErrorCode.InvalidJson,
            ProtocolCodec.Parse(invalidUtf8).Error!.Code,
            "invalid UTF-8 bytes rejected");

        string deeplyNested = new string('[', 17) + new string(']', 17);
        AssertEqual(
            ProtocolErrorCode.InvalidJson,
            ProtocolCodec.Parse(deeplyNested).Error!.Code,
            "depth limit exceeded rejected");
    }

    private static void Ipc_UnknownMessageTypeRejected()
    {
        const string json =
            """{"schemaVersion":2,"type":"execute_shell","requestId":"req-1"}""";
        ProtocolParseResult result = ProtocolCodec.Parse(json);
        AssertTrue(!result.IsSuccess && result.Error is not null, "unknown type rejected");
        AssertEqual(ProtocolErrorCode.UnknownMessageType, result.Error!.Code, "unknown type code");
        AssertEqual("req-1", result.Error.RequestId, "correlation ID retained when valid");
    }

    private static void Ipc_ProtocolVersionMismatchRejected()
    {
        const string json =
            """{"schemaVersion":1,"type":"protection.set","requestId":"req-1","target":"obs_profile","cameraProtection":false,"screenProtection":false,"audioProtection":true,"source":"user_action"}""";
        ProtocolParseResult result = ProtocolCodec.Parse(json);
        AssertTrue(!result.IsSuccess && result.Error is not null, "version mismatch rejected");
        AssertEqual(ProtocolErrorCode.UnsupportedProtocolVersion, result.Error!.Code, "version mismatch code");
        AssertEqual("req-1", result.Error.RequestId, "request ID retained for version error");

        foreach (string version in new[] { "\"1\"", "1.0", "2147483648", "null" })
        {
            string wrongType =
                $$"""{"schemaVersion":{{version}},"type":"protection.set","requestId":"req-1"}""";
            ProtocolParseResult wrongTypeResult = ProtocolCodec.Parse(wrongType);
            AssertEqual(
                ProtocolErrorCode.InvalidSchema,
                wrongTypeResult.Error!.Code,
                $"non-integer version rejected: {version}");
        }

        string negativeVersion =
            """{"schemaVersion":-1,"type":"protection.set","requestId":"req-1"}""";
        AssertEqual(
            ProtocolErrorCode.UnsupportedProtocolVersion,
            ProtocolCodec.Parse(negativeVersion).Error!.Code,
            "integer version other than current is unsupported");
    }

    private static void Ipc_UnderstandsOtherVersionsOfTheExtension()
    {
        // Exactly as the extension 0.11.2 sends them. Its copy in a store may be older than the program.
        string[] released =
        [
            """{"schemaVersion":2,"type":"protection.query","requestId":"req_1"}""",
            """{"schemaVersion":2,"type":"protection.set","requestId":"req_1","target":"obs_camera","cameraProtection":true,"screenProtection":false,"audioProtection":false,"source":"user_action"}""",
            """{"schemaVersion":2,"type":"sensitive_context.detected","requestId":"req_1","origin":"https://example.com","signals":{"urlKeywordMatched":true,"passwordInputPresent":true,"authFormHintPresent":false},"confidence":"high"}""",
        ];
        foreach (string json in released)
        {
            ProtocolMessage old = ProtocolCodec.Parse(json).Message!;
            AssertEqual(null, old.Extension, "tells nothing");
            AssertEqual(json, Encoding.UTF8.GetString(ProtocolCodec.Serialize(old)), "passed on without change");

            // Newer ones may add to "optional" what this program does not know. It is dropped, not passed on.
            string Add(string optional) => json[..^1] + ",\"optional\":" + optional + "}";
            ProtocolMessage current = ProtocolCodec.Parse(
                Add("""{"extensionVersion":"1.2.3","somethingNew":true,"another":5,"name":"value-1"}""")).Message!;
            AssertEqual(new ExtensionInfo("1.2.3"), current.Extension, "version read");
            const string All = """{"extensionVersion":"1.2.3","minProgramVersion":"1.0.0","pageAccess":false}""";
            ProtocolMessage complete = ProtocolCodec.Parse(Add(All)).Message!;
            AssertEqual(new ExtensionInfo("1.2.3", "1.0.0", false), complete.Extension, "everything read");
            AssertEqual(Add(All), Encoding.UTF8.GetString(ProtocolCodec.Serialize(complete)), "and passed on");
            AssertEqual(
                Add("""{"extensionVersion":"1.2.3"}"""),
                Encoding.UTF8.GetString(ProtocolCodec.Serialize(current)),
                "only what is known is passed on");
            AssertTrue(ProtocolCodec.Parse(Add("{}")).IsSuccess, "nothing in it");

            foreach (string optional in new[]
            {
                "null", "[]", "\"text\"", """{"nested":{}}""", """{"list":[1]}""", """{"none":null}""", """{"text":"two words"}""",
                """{"bad name":1}""", """{"a":1,"a":2}""", """{"extensionVersion":3}""", """{"extensionVersion":"1.2"}""",
                """{"minProgramVersion":"1"}""", """{"minProgramVersion":true}""", """{"pageAccess":"yes"}""", """{"pageAccess":1}""",
                """{"extensionVersion":"1.2.x"}""", """{"extensionVersion":"1.2.3.4"}""",
                "{" + string.Join(',', Enumerable.Range(0, ProtocolConstants.MaxOptionalCount + 1).Select(index => $"\"n{index}\":1")) + "}",
            })
            {
                AssertEqual(ProtocolErrorCode.InvalidSchema, ProtocolCodec.Parse(Add(optional)).Error!.Code, optional);
            }

            AssertEqual(
                ProtocolErrorCode.ForbiddenContent,
                ProtocolCodec.Parse(Add("""{"password":"secret"}""")).Error!.Code,
                "forbidden here too");
            AssertEqual(
                ProtocolErrorCode.InvalidSchema,
                ProtocolCodec.Parse(json[..^1] + ",\"somethingNew\":true}").Error!.Code,
                "nowhere else");
        }

        AssertTrue(!ExtensionCompatibility.IsOutdated(null), "the released extension still works");
        AssertTrue(!ExtensionCompatibility.IsOutdated("0.12.0"), "newer");
        AssertTrue(ExtensionCompatibility.IsOutdated(null, "0.12.0"), "told no version, so it is an old one");
        AssertTrue(ExtensionCompatibility.IsOutdated("0.9.10", "0.10.0"), "numbers, not text");
        AssertTrue(!ExtensionCompatibility.IsOutdated("0.10.0", "0.10.0"), "same");
        AssertTrue(ExtensionCompatibility.IsValidVersion(ProtocolConstants.MinExtensionVersion), "read by the store script");
    }

    private static void Ipc_MessageSizeLimitExceeded()
    {
        string oversized = "{" + new string(' ', ProtocolConstants.MaxMessageSizeBytes);
        ProtocolParseResult stringResult = ProtocolCodec.Parse(oversized);
        AssertTrue(!stringResult.IsSuccess && stringResult.Error is not null, "oversized string rejected");
        AssertEqual(ProtocolErrorCode.MessageTooLarge, stringResult.Error!.Code, "oversized string code");

        byte[] bytes = Encoding.UTF8.GetBytes(oversized);
        ProtocolParseResult byteResult = ProtocolCodec.Parse(bytes);
        AssertEqual(ProtocolErrorCode.MessageTooLarge, byteResult.Error!.Code, "oversized bytes code");

        string atLimit = new(' ', ProtocolConstants.MaxMessageSizeBytes);
        AssertEqual(ProtocolErrorCode.InvalidJson, ProtocolCodec.Parse(atLimit).Error!.Code, "limit boundary reaches JSON parser");

        string multibyteOverLimit = "{\"" + new string('가', 6000);
        AssertTrue(multibyteOverLimit.Length < ProtocolConstants.MaxMessageSizeBytes, "test premise: char count below limit");
        AssertEqual(
            ProtocolErrorCode.MessageTooLarge,
            ProtocolCodec.Parse(multibyteOverLimit).Error!.Code,
            "UTF-8 byte length controls size limit");
    }

    private static void Ipc_RequestIdValidation()
    {
        AssertTrue(ProtocolValidation.IsValidRequestId("Req_123-abc"), "valid request ID");
        AssertTrue(!ProtocolValidation.IsValidRequestId(""), "empty request ID invalid");
        AssertTrue(!ProtocolValidation.IsValidRequestId("bad id"), "space invalid");
        AssertTrue(!ProtocolValidation.IsValidRequestId("bad:id"), "colon invalid");
        AssertTrue(!ProtocolValidation.IsValidRequestId(new string('a', 65)), "oversized request ID invalid");

        const string missing =
            """{"schemaVersion":2,"type":"protection.set","target":"obs_profile","cameraProtection":false,"screenProtection":false,"audioProtection":true,"source":"user_action"}""";
        AssertEqual(ProtocolErrorCode.InvalidRequestId, ProtocolCodec.Parse(missing).Error!.Code, "missing request ID");

        foreach (string requestId in new[] { "\"\"", "\"bad id\"", "\"bad:id\"", "123", "null", $"\"{new string('a', 65)}\"" })
        {
            string json =
                $$"""{"schemaVersion":2,"type":"protection.set","requestId":{{requestId}},"target":"obs_profile","cameraProtection":false,"screenProtection":false,"audioProtection":true,"source":"user_action"}""";
            ProtocolParseResult result = ProtocolCodec.Parse(json);
            AssertEqual(ProtocolErrorCode.InvalidRequestId, result.Error!.Code, $"invalid request ID: {requestId}");
        }

        const string valid =
            """{"schemaVersion":2,"type":"protection.set","requestId":"Req_123-abc","target":"obs_profile","cameraProtection":false,"screenProtection":false,"audioProtection":true,"source":"user_action"}""";
        AssertTrue(ProtocolCodec.Parse(valid).IsSuccess, "valid request ID accepted");
    }

    private static void Ipc_RejectsUnknownAndForbiddenFields()
    {
        const string unknownField =
            """{"schemaVersion":2,"type":"sensitive_context.detected","requestId":"req-1","signals":{"urlKeywordMatched":false,"passwordInputPresent":false,"authFormHintPresent":false},"confidence":"none","extra":true}""";
        AssertEqual(
            ProtocolErrorCode.InvalidSchema,
            ProtocolCodec.Parse(unknownField).Error!.Code,
            "unknown field rejected");

        const string forbiddenField =
            """{"schemaVersion":2,"type":"sensitive_context.detected","requestId":"req-1","signals":{"urlKeywordMatched":false,"passwordInputPresent":false,"authFormHintPresent":false},"confidence":"none","audioData":"AAAA"}""";
        AssertEqual(
            ProtocolErrorCode.ForbiddenContent,
            ProtocolCodec.Parse(forbiddenField).Error!.Code,
            "raw media field rejected");

        const string forbiddenNested =
            """{"schemaVersion":2,"type":"sensitive_context.detected","requestId":"req-1","signals":{"urlKeywordMatched":false,"passwordInputPresent":false,"authFormHintPresent":false,"rawAudio":"AAAA"},"confidence":"none"}""";
        AssertEqual(
            ProtocolErrorCode.ForbiddenContent,
            ProtocolCodec.Parse(forbiddenNested).Error!.Code,
            "nested raw media field rejected");

        const string duplicateField =
            """{"schemaVersion":2,"schemaVersion":2,"type":"sensitive_context.detected","requestId":"req-1","signals":{"urlKeywordMatched":false,"passwordInputPresent":false,"authFormHintPresent":false},"confidence":"none"}""";
        AssertEqual(
            ProtocolErrorCode.InvalidSchema,
            ProtocolCodec.Parse(duplicateField).Error!.Code,
            "duplicate field rejected");

        const string duplicateRequestId =
            """{"schemaVersion":2,"type":"sensitive_context.detected","requestId":"req-1","requestId":"req-2","signals":{"urlKeywordMatched":false,"passwordInputPresent":false,"authFormHintPresent":false},"confidence":"none"}""";
        AssertEqual(
            ProtocolErrorCode.InvalidSchema,
            ProtocolCodec.Parse(duplicateRequestId).Error!.Code,
            "duplicate requestId rejected");

        const string duplicateNested =
            """{"schemaVersion":2,"type":"sensitive_context.detected","requestId":"req-1","signals":{"urlKeywordMatched":false,"urlKeywordMatched":true,"passwordInputPresent":false,"authFormHintPresent":false},"confidence":"none"}""";
        AssertEqual(
            ProtocolErrorCode.InvalidSchema,
            ProtocolCodec.Parse(duplicateNested).Error!.Code,
            "duplicate nested field rejected");

        const string forbiddenCaseInsensitive =
            """{"schemaVersion":2,"type":"sensitive_context.detected","requestId":"req-1","signals":{"urlKeywordMatched":false,"passwordInputPresent":false,"authFormHintPresent":false},"confidence":"none","AudioData":"AAAA"}""";
        AssertEqual(
            ProtocolErrorCode.ForbiddenContent,
            ProtocolCodec.Parse(forbiddenCaseInsensitive).Error!.Code,
            "forbidden field name is case-insensitive");

        const string passwordField =
            """{"schemaVersion":2,"type":"protection.set","requestId":"req-1","target":"obs_profile","cameraProtection":false,"screenProtection":false,"audioProtection":true,"source":"user_action","PASSWORD":"secret"}""";
        AssertEqual(
            ProtocolErrorCode.ForbiddenContent,
            ProtocolCodec.Parse(passwordField).Error!.Code,
            "password field rejected case-insensitively");
    }

    private static void Ipc_RejectsInvalidPayloads()
    {
        AssertError(
            """{"schemaVersion":2,"type":"protection.query","requestId":"req-1","target":"obs_profile"}""",
            ProtocolErrorCode.InvalidSchema,
            "query with a payload");
        AssertError(
            """{"schemaVersion":2,"type":"protection.query"}""",
            ProtocolErrorCode.InvalidRequestId,
            "query without a request ID");
        AssertError(
            """{"schemaVersion":2,"type":"protection.set","requestId":"req-1","target":"obs_profile","cameraProtection":false,"screenProtection":false,"audioProtection":"true","source":"user_action"}""",
            ProtocolErrorCode.InvalidSchema,
            "string boolean");
        AssertError(
            """{"schemaVersion":2,"type":"protection.set","requestId":"req-1","target":"../evil","cameraProtection":false,"screenProtection":false,"audioProtection":true,"source":"user_action"}""",
            ProtocolErrorCode.InvalidSchema,
            "invalid target identifier");
        AssertError(
            """{"schemaVersion":2,"type":"protection.set","requestId":"req-1","target":"obs_profile","cameraProtection":false,"screenProtection":false,"audioProtection":true,"source":"shell"}""",
            ProtocolErrorCode.InvalidSchema,
            "invalid source enum");
        AssertError(
            """{"schemaVersion":2,"type":"protection.status","requestId":"req-1","overall":"protected","camera":"unknown","screen":"unknown","audio":"protected","details":[]}""",
            ProtocolErrorCode.InvalidSchema,
            "inconsistent overall status");
        AssertError(
            """{"schemaVersion":2,"type":"protection.status","requestId":"req-1","overall":"unknown","camera":"unknown","screen":"unknown","audio":"safe","details":[]}""",
            ProtocolErrorCode.InvalidSchema,
            "invalid state enum");
        AssertError(
            """{"schemaVersion":2,"type":"protection.status","requestId":"req-1","overall":"unknown","camera":"unknown","screen":"unknown","audio":"unknown","details":"none"}""",
            ProtocolErrorCode.InvalidSchema,
            "invalid details type");
        AssertError(
            """{"schemaVersion":2,"type":"sensitive_context.detected","requestId":"req-1","signals":{"urlKeywordMatched":false,"passwordInputPresent":true,"authFormHintPresent":false},"confidence":"high"}""",
            ProtocolErrorCode.InvalidSchema,
            "confidence inconsistent with signals");
        AssertError(
            """{"schemaVersion":2,"type":"sensitive_context.detected","requestId":"req-1","origin":"https://example.test/path","signals":{"urlKeywordMatched":true,"passwordInputPresent":false,"authFormHintPresent":false},"confidence":"low"}""",
            ProtocolErrorCode.InvalidSchema,
            "origin with path");
        AssertError(
            """{"schemaVersion":2,"type":"sensitive_context.detected","requestId":"req-1","signals":{"urlKeywordMatched":false,"passwordInputPresent":false},"confidence":"none"}""",
            ProtocolErrorCode.InvalidSchema,
            "missing nested field");
        AssertError(
            """{"schemaVersion":2,"type":"protocol.error","requestId":"bad id","code":"invalid_json","message":"Message is not valid JSON."}""",
            ProtocolErrorCode.InvalidRequestId,
            "invalid error request ID");
        AssertError(
            """{"schemaVersion":2,"type":"protocol.status","requestId":"req-1","overall":"unknown","camera":"unknown","screen":"unknown","audio":"unknown","details":[]}""",
            ProtocolErrorCode.UnknownMessageType,
            "unsupported summary type");
    }

    private static void Ipc_ValidatesDetailsBoundaries()
    {
        string[] maxDetails = Enumerable.Range(0, ProtocolConstants.MaxDetailCount)
            .Select(index => $"detail_{index}")
            .ToArray();
        ProtectionStatus unknownStatus = ProtectionStatus.Create(
            ProtectionObservation.Unconfirmed(ProtectionState.Unknown),
            ProtectionObservation.Unconfirmed(ProtectionState.Unknown),
            ProtectionObservation.Unconfirmed(ProtectionState.Unknown),
            maxDetails);
        ProtectionStatusMessage message = ProtectionStatusMessage.Create("req-details", unknownStatus);
        ProtocolParseResult parsed = ProtocolCodec.Parse(ProtocolCodec.Serialize(message));
        AssertTrue(parsed.IsSuccess && parsed.Message is ProtectionStatusMessage, "32 details accepted");
        AssertTrue(((ProtectionStatusMessage)parsed.Message!).Details.SequenceEqual(maxDetails), "32 details preserved");

        ProtectionStatus emptyStatus = ProtectionStatus.Create(
            ProtectionObservation.Unconfirmed(ProtectionState.Unknown),
            ProtectionObservation.Unconfirmed(ProtectionState.Unknown),
            ProtectionObservation.Unconfirmed(ProtectionState.Unknown),
            Array.Empty<string>());
        ProtectionStatusMessage empty = ProtectionStatusMessage.Create("req-empty", emptyStatus);
        AssertTrue(ProtocolCodec.Parse(ProtocolCodec.Serialize(empty)).IsSuccess, "empty details accepted");

        string tooMany = string.Join(",", Enumerable.Range(0, 33).Select(index => $"\"detail_{index}\""));
        AssertError(
            $$"""{"schemaVersion":2,"type":"protection.status","requestId":"req-1","overall":"unknown","camera":"unknown","screen":"unknown","audio":"unknown","details":[{{tooMany}}]}""",
            ProtocolErrorCode.InvalidSchema,
            "33 details rejected");

        AssertError(
            """{"schemaVersion":2,"type":"protection.status","requestId":"req-1","overall":"unknown","camera":"unknown","screen":"unknown","audio":"unknown","details":["bad detail"]}""",
            ProtocolErrorCode.InvalidSchema,
            "invalid detail code rejected");

        AssertError(
            """{"schemaVersion":2,"type":"protection.status","requestId":"req-1","overall":"unknown","camera":"unknown","screen":"unknown","audio":"unknown","details":[1]}""",
            ProtocolErrorCode.InvalidSchema,
            "non-string detail rejected");
    }

    private static void AssertError(string json, ProtocolErrorCode expected, string context)
    {
        ProtocolParseResult result = ProtocolCodec.Parse(json);
        AssertTrue(!result.IsSuccess && result.Error is not null, $"expected failure ({context})");
        AssertEqual(expected, result.Error!.Code, context);
    }

    private static void AssertTrue(bool condition, string message)
    {
        if (!condition)
        {
            throw new TestFailureException(message);
        }
    }

    private static void AssertEqual<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new TestFailureException($"{message}: expected '{expected}', got '{actual}'");
        }
    }

    private static void AssertThrows<TException>(Action action, string context) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new TestFailureException(
                $"{context}: expected {typeof(TException).Name}, got {ex.GetType().Name}");
        }

        throw new TestFailureException($"{context}: expected {typeof(TException).Name}");
    }

    private sealed class TestFailureException(string message) : Exception(message);
}
