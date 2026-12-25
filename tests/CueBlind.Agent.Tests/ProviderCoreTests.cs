using System.Diagnostics;
using System.IO;
using CueBlind.Agent.Providers;
using CueBlind.Agent.Runtime;
using CueBlind.Agent.Services;
using CueBlind.Agent.Settings;
using CueBlind.Contracts.Policy;
using CueBlind.Contracts.Protection;
using Microsoft.Extensions.DependencyInjection;

namespace CueBlind.Agent.Tests;

internal static class ProviderCoreTests
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return (nameof(ProviderCoordinator_AudioAndVideoInitializeIndependently), ProviderCoordinator_AudioAndVideoInitializeIndependently);
        yield return (nameof(ProviderCoordinator_ChannelInitializationFailureIsIsolated), ProviderCoordinator_ChannelInitializationFailureIsIsolated);
        yield return (nameof(ProviderCoordinator_StartStopDisposeLifecycle), ProviderCoordinator_StartStopDisposeLifecycle);
        yield return (nameof(ProviderCoordinator_DuplicateApplyIsRejected), ProviderCoordinator_DuplicateApplyIsRejected);
        yield return (nameof(ProviderCoordinator_ApplyAckWithoutVerificationIsNotProtected), ProviderCoordinator_ApplyAckWithoutVerificationIsNotProtected);
        yield return (nameof(ProviderCoordinator_ApplyTimeoutInvalidatesProtected), ProviderCoordinator_ApplyTimeoutInvalidatesProtected);
        yield return (nameof(ProviderCoordinator_VerifyTimeoutInvalidatesProtected), ProviderCoordinator_VerifyTimeoutInvalidatesProtected);
        yield return (nameof(ProviderCoordinator_LateResultAfterTimeoutCannotCommit), ProviderCoordinator_LateResultAfterTimeoutCannotCommit);
        yield return (nameof(ProviderCoordinator_GenerationChangeDiscardsPreviousOperationResult), ProviderCoordinator_GenerationChangeDiscardsPreviousOperationResult);
        yield return (nameof(ProviderCoordinator_QuarantineRejectsNewApply), ProviderCoordinator_QuarantineRejectsNewApply);
        yield return (nameof(ProviderCoordinator_ReinitializeRecoversWithFreshVerification), ProviderCoordinator_ReinitializeRecoversWithFreshVerification);
        yield return (nameof(ProviderCoordinator_ChannelFailureDoesNotChangeOtherChannel), ProviderCoordinator_ChannelFailureDoesNotChangeOtherChannel);
        yield return (nameof(CompositeProtectionStatusProvider_DefaultUnavailableStateIsPreserved), CompositeProtectionStatusProvider_DefaultUnavailableStateIsPreserved);
        yield return (nameof(ProviderCoordinator_CancellationAndConcurrentStopAreSafe), ProviderCoordinator_CancellationAndConcurrentStopAreSafe);
        yield return (nameof(ProviderCoordinator_StopDuringApplyFencesLateCompletion), ProviderCoordinator_StopDuringApplyFencesLateCompletion);
        yield return (nameof(ProviderCoordinator_OldResultDuringReinitializeIsFenced), ProviderCoordinator_OldResultDuringReinitializeIsFenced);
        yield return (nameof(ProviderCoordinator_DuplicateReinitializeIsRejected), ProviderCoordinator_DuplicateReinitializeIsRejected);
        yield return (nameof(ProviderCoordinator_StopDuringReinitializeDoesNotStartProvider), ProviderCoordinator_StopDuringReinitializeDoesNotStartProvider);
        yield return (nameof(ProviderCoordinator_TimeoutAndOtherChannelApplyRunIndependently), ProviderCoordinator_TimeoutAndOtherChannelApplyRunIndependently);
        yield return (nameof(ProviderCoordinator_RefreshAndApplyRaceDuringQuarantine), ProviderCoordinator_RefreshAndApplyRaceDuringQuarantine);
        yield return (nameof(ProviderCoordinator_DisposeWhileLateOperationCompletes), ProviderCoordinator_DisposeWhileLateOperationCompletes);
        yield return (nameof(ProviderCoordinator_RefreshInvalidatesProtectedWhileQueryInFlight), ProviderCoordinator_RefreshInvalidatesProtectedWhileQueryInFlight);
        yield return (nameof(ProviderCoordinator_ConcurrentStartAndStopIsSafe), ProviderCoordinator_ConcurrentStartAndStopIsSafe);
        yield return (nameof(HostRuntime_ProviderInitializationFailureIsIsolated), HostRuntime_ProviderInitializationFailureIsIsolated);
        yield return (nameof(ProviderCoordinator_RecheckDropsProtectedWhenEvidenceIsLost), ProviderCoordinator_RecheckDropsProtectedWhenEvidenceIsLost);
        yield return (nameof(ProviderCoordinator_RecheckKeepsStatusVisibleAndDoesNotRejectCommands), ProviderCoordinator_RecheckKeepsStatusVisibleAndDoesNotRejectCommands);
        yield return (nameof(ProviderCoordinator_RecheckIgnoresUnprotectedChannels), ProviderCoordinator_RecheckIgnoresUnprotectedChannels);
        yield return (nameof(ProviderCoordinator_RecheckRestoresOnlyAnAcknowledgedEnable), ProviderCoordinator_RecheckRestoresOnlyAnAcknowledgedEnable);
        yield return (nameof(ProviderCoordinator_StopFencesRecheckInFlight), ProviderCoordinator_StopFencesRecheckInFlight);
        yield return (nameof(HostRuntime_MonitorPublishesLostProtection), HostRuntime_MonitorPublishesLostProtection);
    }

    private static async Task ProviderCoordinator_AudioAndVideoInitializeIndependently()
    {
        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        var video = new FakeChannelProvider(MediaChannel.Camera, "fake_video");
        audio.QueryHandler = _ => ValueTask.FromResult(
            ProtectionChannelObservation.Unknown("audio_ready"));
        video.QueryHandler = _ => ValueTask.FromResult(
            ProtectionChannelObservation.Unknown("video_ready"));

        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(composite, audio, video);
        await coordinator.StartAsync().WaitAsync(WaitLimit);

        AssertEqual(1, audio.InitializeCalls, "audio initialized once");
        AssertEqual(1, video.InitializeCalls, "video initialized once");
        AssertEqual(1, audio.StartCalls, "audio started once");
        AssertEqual(1, video.StartCalls, "video started once");
        AssertEqual(1, audio.QueryCalls, "audio queried once");
        AssertEqual(1, video.QueryCalls, "video queried once");

        ProtectionStatus status = composite.GetStatus();
        AssertEqual(ProtectionState.Unknown, status.Audio.State, "audio status");
        AssertEqual(ProtectionState.Unknown, status.Camera.State, "video status");
        AssertEqual(ProtectionState.Unavailable, status.Overall, "the screen is not set up");
        AssertTrue(status.Details.Contains("audio_ready"), "audio detail present");
        AssertTrue(status.Details.Contains("video_ready"), "video detail present");
    }

    private static async Task ProviderCoordinator_ChannelInitializationFailureIsIsolated()
    {
        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio")
        {
            InitializeHandler = (_, _) => ValueTask.FromResult(
                ProtectionProviderInitResult.Failed("fake_init_failure")),
        };
        var video = new FakeChannelProvider(MediaChannel.Camera, "fake_video");
        video.QueryHandler = _ => ValueTask.FromResult(
            ProtectionChannelObservation.Unknown("video_ready"));

        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(composite, audio, video);
        await coordinator.StartAsync().WaitAsync(WaitLimit);

        AssertEqual(1, audio.InitializeCalls, "failed channel initialize attempted");
        AssertEqual(0, audio.StartCalls, "failed channel is not started");
        AssertEqual(0, audio.QueryCalls, "failed channel is not queried");
        AssertEqual(1, video.InitializeCalls, "healthy channel initialized");
        AssertEqual(1, video.StartCalls, "healthy channel started");
        AssertEqual(1, video.QueryCalls, "healthy channel queried");

        ProtectionStatus status = composite.GetStatus();
        AssertEqual(ProtectionState.Unavailable, status.Audio.State, "failed channel unavailable");
        AssertEqual(ProtectionState.Unknown, status.Camera.State, "other channel unchanged");
        AssertEqual(ProtectionState.Unavailable, status.Overall, "aggregate includes unavailable channel");
        AssertTrue(
            status.Details.Contains(ProtectionProviderDetailCodes.InitializationFailed),
            "initialization failure detail present");
        AssertTrue(status.Details.Contains("video_ready"), "healthy channel detail preserved");
    }

    private static async Task ProviderCoordinator_StartStopDisposeLifecycle()
    {
        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        var video = new FakeChannelProvider(MediaChannel.Camera, "fake_video");
        var composite = new CompositeProtectionStatusProvider();
        var coordinator = CreateCoordinator(composite, audio, video);

        await coordinator.StartAsync().WaitAsync(WaitLimit);
        await coordinator.StopAsync().WaitAsync(WaitLimit);

        AssertEqual(1, audio.StopCalls, "audio stopped once");
        AssertEqual(1, video.StopCalls, "video stopped once");
        ProtectionStatus stopped = composite.GetStatus();
        AssertEqual(ProtectionState.Unavailable, stopped.Audio.State, "audio unavailable after stop");
        AssertEqual(ProtectionState.Unavailable, stopped.Camera.State, "video unavailable after stop");
        AssertTrue(
            stopped.Details.Contains(ProtectionProviderDetailCodes.Stopped),
            "stopped detail present");

        await coordinator.DisposeAsync().AsTask().WaitAsync(WaitLimit);
        await coordinator.DisposeAsync().AsTask().WaitAsync(WaitLimit);
        AssertEqual(1, audio.DisposeCalls, "audio disposed once");
        AssertEqual(1, video.DisposeCalls, "video disposed once");
        AssertEqual(1, audio.StopCalls, "stop is not repeated on dispose");
    }

    private static async Task ProviderCoordinator_DuplicateApplyIsRejected()
    {
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int applied = 0;

        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        audio.ApplyHandler = async (_, _) =>
        {
            applyStarted.TrySetResult();
            await releaseApply.Task.ConfigureAwait(false);
            Volatile.Write(ref applied, 1);
            return ProtectionApplyResult.Applied;
        };
        audio.QueryHandler = _ => ValueTask.FromResult(
            Volatile.Read(ref applied) == 1
                ? ProtectionChannelObservation.VerifiedProtected(ProtectionVerificationEvidence.Complete("fake_verified"))
                : ProtectionChannelObservation.Unknown("fake_unverified"));

        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(composite, audio);
        await coordinator.StartAsync().WaitAsync(WaitLimit);
        ProtectionTarget target = CreateTarget(MediaChannel.Audio, "audio_target");

        Task<ProtectionStatus> first = coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask();
        await applyStarted.Task.WaitAsync(WaitLimit);

        ProtectionStatus duplicate = await coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);
        AssertEqual(1, audio.ApplyCalls, "duplicate apply does not invoke provider");
        AssertTrue(duplicate.Audio.State != ProtectionState.Protected, "in-flight apply is not protected");

        releaseApply.TrySetResult();
        ProtectionStatus final = await first.WaitAsync(WaitLimit);
        AssertEqual(1, audio.ApplyCalls, "only one provider apply occurred");
        AssertEqual(ProtectionState.Protected, final.Audio.State, "first apply verifies to protected");
        AssertEqual(ProtectionConfirmation.Confirmed, final.Audio.Confirmation, "protected is confirmed");
    }

    private static async Task ProviderCoordinator_ApplyAckWithoutVerificationIsNotProtected()
    {
        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio")
        {
            ApplyHandler = (_, _) => ValueTask.FromResult(ProtectionApplyResult.Applied),
            QueryHandler = _ => ValueTask.FromResult(
                ProtectionChannelObservation.Unavailable("target_verification_failed")),
        };
        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(composite, audio);
        await coordinator.StartAsync().WaitAsync(WaitLimit);
        ProtectionTarget target = CreateTarget(MediaChannel.Audio, "audio_target");

        ProtectionStatus status = await coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);

        AssertEqual(1, audio.ApplyCalls, "apply invoked");
        AssertEqual(2, audio.QueryCalls, "startup and post-apply query invoked");
        AssertEqual(ProtectionState.Unavailable, status.Audio.State, "verification failure is unavailable");
        AssertTrue(status.Audio.State != ProtectionState.Protected, "apply ack alone is not protected");
        AssertTrue(status.Details.Contains("target_verification_failed"), "verification detail preserved");

        AssertThrows<ArgumentException>(
            () => ProtectionChannelObservation.Create(
                ProtectionState.Protected,
                ProtectionConfirmation.Confirmed,
                ProtectionVerificationEvidence.None),
            "protected observation without complete evidence is rejected");
    }

    private static async Task ProviderCoordinator_ApplyTimeoutInvalidatesProtected()
    {
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int applied = 0;
        int applyAttempt = 0;

        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        audio.ApplyHandler = async (_, _) =>
        {
            if (Interlocked.Increment(ref applyAttempt) >= 2)
            {
                applyStarted.TrySetResult();
                await releaseApply.Task.ConfigureAwait(false);
                applyReturned.TrySetResult();
            }

            Volatile.Write(ref applied, 1);
            return ProtectionApplyResult.Applied;
        };
        audio.QueryHandler = _ => ValueTask.FromResult(
            Volatile.Read(ref applied) == 1
                ? ProtectionChannelObservation.VerifiedProtected(ProtectionVerificationEvidence.Complete("fake_verified"))
                : ProtectionChannelObservation.Unknown("fake_unverified"));

        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(composite, audio, options: ShortTimeouts());
        await coordinator.StartAsync().WaitAsync(WaitLimit);
        ProtectionTarget target = CreateTarget(MediaChannel.Audio, "audio_target");

        ProtectionStatus initial = await coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);
        AssertEqual(ProtectionState.Protected, initial.Audio.State, "initial apply establishes protected");

        ProtectionStatus timedOut = await coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);
        AssertEqual(2, audio.ApplyCalls, "second apply attempted");
        AssertEqual(ProtectionState.Unavailable, timedOut.Audio.State, "apply timeout is unavailable");
        AssertTrue(timedOut.Audio.State != ProtectionState.Protected, "timeout removes protected");
        AssertTrue(
            timedOut.Details.Contains(ProtectionProviderDetailCodes.OperationTimedOut),
            "apply timeout detail present");

        releaseApply.TrySetResult();
        await applyReturned.Task.WaitAsync(WaitLimit);
        AssertTrue(composite.GetStatus().Audio.State != ProtectionState.Protected, "late apply is not protected");
    }

    private static async Task ProviderCoordinator_VerifyTimeoutInvalidatesProtected()
    {
        var verifyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseVerify = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verifyReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int applied = 0;
        int blockVerify = 0;

        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        audio.ApplyHandler = (_, _) =>
        {
            Volatile.Write(ref applied, 1);
            return ValueTask.FromResult(ProtectionApplyResult.Applied);
        };
        audio.QueryHandler = async _ =>
        {
            if (Volatile.Read(ref blockVerify) == 1)
            {
                verifyStarted.TrySetResult();
                await releaseVerify.Task.ConfigureAwait(false);
                verifyReturned.TrySetResult();
            }

            return ProtectionChannelObservation.VerifiedProtected(
                ProtectionVerificationEvidence.Complete("fake_verified"));
        };

        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(composite, audio, options: ShortTimeouts());
        await coordinator.StartAsync().WaitAsync(WaitLimit);
        ProtectionTarget target = CreateTarget(MediaChannel.Audio, "audio_target");

        ProtectionStatus initial = await coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);
        AssertEqual(ProtectionState.Protected, initial.Audio.State, "initial apply establishes protected");

        Volatile.Write(ref blockVerify, 1);
        ProtectionStatus timedOut = await coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);
        AssertTrue(verifyStarted.Task.IsCompleted, "verify was invoked");
        AssertEqual(2, audio.ApplyCalls, "second apply invoked");
        AssertEqual(3, audio.QueryCalls, "startup, initial verify and timed-out verify invoked");
        AssertEqual(ProtectionState.Unavailable, timedOut.Audio.State, "verify timeout is unavailable");
        AssertTrue(timedOut.Audio.State != ProtectionState.Protected, "verify timeout removes protected");
        AssertTrue(
            timedOut.Details.Contains(ProtectionProviderDetailCodes.OperationTimedOut),
            "verify timeout detail present");

        releaseVerify.TrySetResult();
        await verifyReturned.Task.WaitAsync(WaitLimit);
        AssertTrue(composite.GetStatus().Audio.State != ProtectionState.Protected, "late verify is not protected");
    }

    private static async Task ProviderCoordinator_LateResultAfterTimeoutCannotCommit()
    {
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int applied = 0;

        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        audio.ApplyHandler = async (_, _) =>
        {
            if (Volatile.Read(ref applied) == 1)
            {
                applyStarted.TrySetResult();
                await releaseApply.Task.ConfigureAwait(false);
                applyReturned.TrySetResult();
            }

            Volatile.Write(ref applied, 1);
            return ProtectionApplyResult.Applied;
        };
        audio.QueryHandler = _ => ValueTask.FromResult(
            Volatile.Read(ref applied) == 1
                ? ProtectionChannelObservation.VerifiedProtected(ProtectionVerificationEvidence.Complete("fake_verified"))
                : ProtectionChannelObservation.Unknown("fake_unverified"));

        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(composite, audio, options: ShortTimeouts());
        await coordinator.StartAsync().WaitAsync(WaitLimit);
        ProtectionTarget target = CreateTarget(MediaChannel.Audio, "audio_target");

        ProtectionStatus initial = await coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);
        AssertEqual(ProtectionState.Protected, initial.Audio.State, "initial protected state");

        ProtectionStatus timedOut = await coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);
        int queriesAfterTimeout = audio.QueryCalls;
        AssertEqual(ProtectionState.Unavailable, timedOut.Audio.State, "timeout unavailable");

        releaseApply.TrySetResult();
        await applyReturned.Task.WaitAsync(WaitLimit);
        await Task.Yield();

        ProtectionStatus final = composite.GetStatus();
        AssertEqual(ProtectionState.Unavailable, final.Audio.State, "late result cannot restore protected");
        AssertEqual(queriesAfterTimeout, audio.QueryCalls, "late result does not trigger an implicit verify");
    }

    private static async Task ProviderCoordinator_GenerationChangeDiscardsPreviousOperationResult()
    {
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int applied = 0;

        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio") { ProviderId = "fake_audio" };
        audio.QueryHandler = _ => ValueTask.FromResult(
            ProtectionChannelObservation.Unknown("initial_unverified"));
        audio.ApplyHandler = async (_, _) =>
        {
            applyStarted.TrySetResult();
            await releaseApply.Task.ConfigureAwait(false);
            applyReturned.TrySetResult();
            Volatile.Write(ref applied, 1);
            return ProtectionApplyResult.Applied;
        };

        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(composite, audio);
        await coordinator.StartAsync().WaitAsync(WaitLimit);
        ProtectionTarget target = CreateTarget(MediaChannel.Audio, "audio_target");

        Task<ProtectionStatus> oldApply = coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask();
        await applyStarted.Task.WaitAsync(WaitLimit);

        audio.QueryHandler = _ => ValueTask.FromResult(
            ProtectionChannelObservation.Unavailable("reinitialized_unverified"));
        ProtectionStatus reinitialized = await coordinator
            .ReinitializeChannelAsync(MediaChannel.Audio)
            .AsTask()
            .WaitAsync(WaitLimit);
        AssertEqual(ProtectionState.Unavailable, reinitialized.Audio.State, "reinitialized status");
        AssertTrue(reinitialized.Details.Contains("reinitialized_unverified"), "fresh query observation committed");
        AssertEqual(2, audio.InitializeCalls, "channel reinitialized");
        AssertEqual(2, audio.StartCalls, "channel restarted");
        AssertEqual(1, audio.StopCalls, "previous provider stopped");
        AssertEqual(2, audio.QueryCalls, "only fresh query ran");

        releaseApply.TrySetResult();
        await applyReturned.Task.WaitAsync(WaitLimit);
        await oldApply.WaitAsync(WaitLimit);

        ProtectionStatus final = composite.GetStatus();
        AssertEqual(ProtectionState.Unavailable, final.Audio.State, "old apply result is fenced");
        AssertTrue(final.Details.Contains("reinitialized_unverified"), "new generation snapshot preserved");
        AssertEqual(2, audio.QueryCalls, "old apply does not verify again");
    }

    private static async Task ProviderCoordinator_QuarantineRejectsNewApply()
    {
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        audio.ApplyHandler = async (_, _) =>
        {
            applyStarted.TrySetResult();
            await releaseApply.Task.ConfigureAwait(false);
            applyReturned.TrySetResult();
            return ProtectionApplyResult.Applied;
        };

        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(composite, audio, options: ShortTimeouts());
        await coordinator.StartAsync().WaitAsync(WaitLimit);
        ProtectionTarget target = CreateTarget(MediaChannel.Audio, "audio_target");

        ProtectionStatus timeout = await coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);
        AssertTrue(applyStarted.Task.IsCompleted, "apply blocked before timeout");
        AssertEqual(ProtectionState.Unavailable, timeout.Audio.State, "timed out apply unavailable");

        ProtectionStatus blockedWhilePending = await coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);
        AssertEqual(1, audio.ApplyCalls, "quarantine blocks apply while old task is pending");
        AssertEqual(ProtectionState.Unavailable, blockedWhilePending.Audio.State, "blocked apply stays unavailable");

        releaseApply.TrySetResult();
        await applyReturned.Task.WaitAsync(WaitLimit);

        ProtectionStatus blockedAfterCompletion = await coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);
        AssertEqual(1, audio.ApplyCalls, "quarantine blocks apply even after late completion");
        AssertTrue(
            blockedAfterCompletion.Details.Contains(ProtectionProviderDetailCodes.OperationTimedOut),
            "quarantine snapshot remains unconfirmed");
    }

    private static async Task ProviderCoordinator_ReinitializeRecoversWithFreshVerification()
    {
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        audio.QueryHandler = _ => ValueTask.FromResult(
            ProtectionChannelObservation.Unknown("initial_unverified"));
        audio.ApplyHandler = async (_, _) =>
        {
            applyStarted.TrySetResult();
            await releaseApply.Task.ConfigureAwait(false);
            applyReturned.TrySetResult();
            return ProtectionApplyResult.Applied;
        };

        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(composite, audio, options: ShortTimeouts());
        await coordinator.StartAsync().WaitAsync(WaitLimit);
        ProtectionTarget target = CreateTarget(MediaChannel.Audio, "audio_target");

        ProtectionStatus timeout = await coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);
        AssertEqual(ProtectionState.Unavailable, timeout.Audio.State, "operation timed out");

        releaseApply.TrySetResult();
        await applyReturned.Task.WaitAsync(WaitLimit);

        audio.QueryHandler = _ => ValueTask.FromResult(
            ProtectionChannelObservation.VerifiedProtected(
                ProtectionVerificationEvidence.Complete("fresh_verification")));
        ProtectionStatus recovered = await coordinator
            .ReinitializeChannelAsync(MediaChannel.Audio)
            .AsTask()
            .WaitAsync(WaitLimit);

        AssertEqual(2, audio.InitializeCalls, "reinitialized provider");
        AssertEqual(2, audio.StartCalls, "restarted provider");
        AssertEqual(1, audio.StopCalls, "stopped provider before reinit");
        AssertEqual(2, audio.QueryCalls, "fresh query verified recovery");
        AssertEqual(ProtectionState.Protected, recovered.Audio.State, "fresh verification recovers protected");
        AssertEqual(ProtectionConfirmation.Confirmed, recovered.Audio.Confirmation, "recovery is confirmed");
        AssertEqual(ProtectionState.PartiallyProtected, recovered.Overall, "unconfigured video keeps overall partial");
    }

    private static async Task ProviderCoordinator_ChannelFailureDoesNotChangeOtherChannel()
    {
        int audioApplied = 0;
        int videoApplied = 0;
        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        var video = new FakeChannelProvider(MediaChannel.Camera, "fake_video");

        audio.ApplyHandler = (_, _) =>
        {
            Volatile.Write(ref audioApplied, 1);
            return ValueTask.FromResult(ProtectionApplyResult.Applied);
        };
        audio.QueryHandler = _ => ValueTask.FromResult(
            Volatile.Read(ref audioApplied) == 1
                ? ProtectionChannelObservation.VerifiedProtected(ProtectionVerificationEvidence.Complete("audio_verified"))
                : ProtectionChannelObservation.Unknown("audio_initial"));
        video.ApplyHandler = (_, _) =>
        {
            if (Volatile.Read(ref videoApplied) == 1)
            {
                return ValueTask.FromResult(ProtectionApplyResult.Failed("video_apply_failed"));
            }

            Volatile.Write(ref videoApplied, 1);
            return ValueTask.FromResult(ProtectionApplyResult.Applied);
        };
        video.QueryHandler = _ => ValueTask.FromResult(
            Volatile.Read(ref videoApplied) == 1
                ? ProtectionChannelObservation.VerifiedProtected(ProtectionVerificationEvidence.Complete("video_verified"))
                : ProtectionChannelObservation.Unknown("video_initial"));

        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(composite, audio, video);
        await coordinator.StartAsync().WaitAsync(WaitLimit);
        ProtectionTarget audioTarget = CreateTarget(MediaChannel.Audio, "audio_target");
        ProtectionTarget videoTarget = CreateTarget(MediaChannel.Camera, "video_target");

        await coordinator.ApplyAsync(MediaChannel.Audio, audioTarget, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);
        await coordinator.ApplyAsync(MediaChannel.Camera, videoTarget, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);
        ProtectionStatus both = composite.GetStatus();
        AssertTrue(
            both is { Audio.State: ProtectionState.Protected, Camera.State: ProtectionState.Protected },
            "both channels protected");
        AssertEqual(ProtectionState.PartiallyProtected, both.Overall, "the screen is not");

        ProtectionStatus videoFailed = await coordinator
            .ApplyAsync(MediaChannel.Camera, videoTarget, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);

        AssertEqual(1, audio.ApplyCalls, "audio apply not invoked again");
        AssertEqual(ProtectionState.Protected, videoFailed.Audio.State, "audio stays protected");
        AssertEqual(ProtectionConfirmation.Confirmed, videoFailed.Audio.Confirmation, "audio status remains confirmed");
        AssertEqual(ProtectionState.Unavailable, videoFailed.Camera.State, "video failed closed");
        AssertTrue(
            videoFailed.Details.Contains(ProtectionProviderDetailCodes.ApplyFailed),
            "video failure detail present");
        AssertEqual(ProtectionState.PartiallyProtected, videoFailed.Overall, "overall reflects partial protection");
    }

    private static async Task CompositeProtectionStatusProvider_DefaultUnavailableStateIsPreserved()
    {
        var composite = new CompositeProtectionStatusProvider();
        IProtectionStatusProvider provider = composite;
        ProtectionStatus status = provider.GetStatus();

        AssertEqual(ProtectionState.Unavailable, status.Overall, "default overall unavailable");
        AssertEqual(ProtectionState.Unavailable, status.Audio.State, "default audio unavailable");
        AssertEqual(ProtectionState.Unavailable, status.Camera.State, "default video unavailable");
        AssertEqual(ProtectionConfirmation.Unconfirmed, status.Audio.Confirmation, "default audio unconfirmed");
        AssertEqual(ProtectionConfirmation.Unconfirmed, status.Camera.Confirmation, "default video unconfirmed");
        AssertEqual(3, status.Details.Count, "all not-configured details present");
        AssertTrue(
            status.Details.Contains(ProtectionProviderDetailCodes.NotConfigured(MediaChannel.Audio)),
            "audio not configured detail");
        AssertTrue(
            status.Details.Contains(ProtectionProviderDetailCodes.NotConfigured(MediaChannel.Camera)),
            "video not configured detail");

        await using var coordinator = CreateCoordinator(composite);
        await coordinator.StartAsync().WaitAsync(WaitLimit);
        ProtectionStatus afterStart = composite.GetStatus();
        AssertEqual(status.Details.Count, afterStart.Details.Count, "no-provider start keeps default details");
        await coordinator.StopAsync().WaitAsync(WaitLimit);
        AssertEqual(ProtectionState.Unavailable, composite.GetStatus().Audio.State, "no-provider stop stays unavailable");
    }

    private static async Task ProviderCoordinator_CancellationAndConcurrentStopAreSafe()
    {
        // Concurrent StopAsync calls share one provider shutdown.
        var stopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopAudio = new FakeChannelProvider(MediaChannel.Audio, "stop_audio")
        {
            StopHandler = async _ =>
            {
                stopStarted.TrySetResult();
                await releaseStop.Task.ConfigureAwait(false);
            },
        };
        var composite = new CompositeProtectionStatusProvider();
        var coordinator = CreateCoordinator(
            composite,
            stopAudio,
            options: new ProtectionProviderOptions
            {
                TotalBudget = TimeSpan.FromSeconds(10),
                ApplyTimeout = TimeSpan.FromSeconds(5),
                VerifyTimeout = TimeSpan.FromSeconds(2),
                StopTimeout = TimeSpan.FromSeconds(5),
            });
        await coordinator.StartAsync().WaitAsync(WaitLimit);

        Task stop1 = coordinator.StopAsync();
        Task stop2 = coordinator.StopAsync();
        await stopStarted.Task.WaitAsync(WaitLimit);
        AssertTrue(!stop1.IsCompleted && !stop2.IsCompleted, "both stop callers wait on shared shutdown");
        releaseStop.TrySetResult();
        await Task.WhenAll(stop1, stop2).WaitAsync(WaitLimit);
        AssertEqual(1, stopAudio.StopCalls, "concurrent stop invokes provider once");
        await coordinator.DisposeAsync().AsTask().WaitAsync(WaitLimit);

        // Caller cancellation invalidates state and quarantines a non-cooperative provider task.
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelAudio = new FakeChannelProvider(MediaChannel.Audio, "cancel_audio")
        {
            ApplyHandler = async (_, _) =>
            {
                applyStarted.TrySetResult();
                await releaseApply.Task.ConfigureAwait(false);
                applyReturned.TrySetResult();
                return ProtectionApplyResult.Applied;
            },
        };
        var cancelComposite = new CompositeProtectionStatusProvider();
        await using var cancelCoordinator = CreateCoordinator(
            cancelComposite,
            cancelAudio,
            options: new ProtectionProviderOptions
            {
                TotalBudget = TimeSpan.FromSeconds(10),
                ApplyTimeout = TimeSpan.FromSeconds(5),
                VerifyTimeout = TimeSpan.FromSeconds(2),
                StopTimeout = TimeSpan.FromMilliseconds(500),
            });
        await cancelCoordinator.StartAsync().WaitAsync(WaitLimit);
        ProtectionTarget target = CreateTarget(MediaChannel.Audio, "audio_target");
        using var cts = new CancellationTokenSource();
        Task<ProtectionStatus> applyTask = cancelCoordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true, cts.Token)
            .AsTask();
        await applyStarted.Task.WaitAsync(WaitLimit);
        cts.Cancel();

        await AssertThrowsAsync<OperationCanceledException>(() => applyTask, "caller cancellation propagates");
        ProtectionStatus canceled = cancelComposite.GetStatus();
        AssertEqual(ProtectionState.Unavailable, canceled.Audio.State, "canceled operation is unavailable");
        AssertTrue(
            canceled.Details.Contains(ProtectionProviderDetailCodes.OperationCanceled),
            "cancel detail present");

        releaseApply.TrySetResult();
        await applyReturned.Task.WaitAsync(WaitLimit);
        AssertTrue(cancelComposite.GetStatus().Audio.State != ProtectionState.Protected, "late canceled result is fenced");
        await cancelCoordinator.DisposeAsync().AsTask().WaitAsync(WaitLimit);
        AssertEqual(1, cancelAudio.DisposeCalls, "canceled provider disposed");
    }

    private static async Task ProviderCoordinator_StopDuringApplyFencesLateCompletion()
    {
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int applied = 0;

        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        audio.ApplyHandler = async (_, _) =>
        {
            applyStarted.TrySetResult();
            await releaseApply.Task.ConfigureAwait(false);
            applyReturned.TrySetResult();
            Volatile.Write(ref applied, 1);
            return ProtectionApplyResult.Applied;
        };
        audio.QueryHandler = _ => ValueTask.FromResult(
            Volatile.Read(ref applied) == 1
                ? ProtectionChannelObservation.VerifiedProtected(ProtectionVerificationEvidence.Complete("fake_verified"))
                : ProtectionChannelObservation.Unknown("fake_unverified"));

        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(composite, audio);
        await coordinator.StartAsync().WaitAsync(WaitLimit);
        ProtectionTarget target = CreateTarget(MediaChannel.Audio, "audio_target");

        Task<ProtectionStatus> applyTask = coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask();
        await applyStarted.Task.WaitAsync(WaitLimit);

        await coordinator.StopAsync().WaitAsync(WaitLimit);
        AssertEqual(1, audio.StopCalls, "provider stopped during in-flight apply");
        ProtectionStatus stopped = composite.GetStatus();
        AssertEqual(ProtectionState.Unavailable, stopped.Audio.State, "stop invalidates channel");
        AssertTrue(stopped.Details.Contains(ProtectionProviderDetailCodes.Stopped), "stopped detail present");

        releaseApply.TrySetResult();
        await applyReturned.Task.WaitAsync(WaitLimit);
        await applyTask.WaitAsync(WaitLimit);

        ProtectionStatus final = composite.GetStatus();
        AssertEqual(ProtectionState.Unavailable, final.Audio.State, "late apply after stop is fenced");
        AssertTrue(final.Details.Contains(ProtectionProviderDetailCodes.Stopped), "stopped snapshot preserved");
        AssertEqual(1, audio.ApplyCalls, "apply called once");
        AssertEqual(1, audio.QueryCalls, "late apply does not trigger verify query after stop");
    }

    private static async Task ProviderCoordinator_OldResultDuringReinitializeIsFenced()
    {
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reinitInitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReinitInit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int initializeCalls = 0;
        int applied = 0;
        int verifiedQuery = 0;

        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        audio.InitializeHandler = async (_, _) =>
        {
            if (Interlocked.Increment(ref initializeCalls) >= 2)
            {
                reinitInitStarted.TrySetResult();
                await releaseReinitInit.Task.ConfigureAwait(false);
            }

            return ProtectionProviderInitResult.Success;
        };
        audio.ApplyHandler = async (_, _) =>
        {
            applyStarted.TrySetResult();
            await releaseApply.Task.ConfigureAwait(false);
            applyReturned.TrySetResult();
            Volatile.Write(ref applied, 1);
            return ProtectionApplyResult.Applied;
        };
        audio.QueryHandler = _ => ValueTask.FromResult(
            Volatile.Read(ref verifiedQuery) == 1
                ? ProtectionChannelObservation.VerifiedProtected(ProtectionVerificationEvidence.Complete("reinit_verified"))
                : ProtectionChannelObservation.Unknown("initial_unverified"));

        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(composite, audio);
        await coordinator.StartAsync().WaitAsync(WaitLimit);
        ProtectionTarget target = CreateTarget(MediaChannel.Audio, "audio_target");

        Task<ProtectionStatus> oldApply = coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask();
        await applyStarted.Task.WaitAsync(WaitLimit);

        Volatile.Write(ref verifiedQuery, 1);
        Task<ProtectionStatus> reinitialize = coordinator
            .ReinitializeChannelAsync(MediaChannel.Audio)
            .AsTask();
        await reinitInitStarted.Task.WaitAsync(WaitLimit);

        releaseApply.TrySetResult();
        await applyReturned.Task.WaitAsync(WaitLimit);
        await oldApply.WaitAsync(WaitLimit);

        ProtectionStatus duringReinit = composite.GetStatus();
        AssertTrue(duringReinit.Audio.State != ProtectionState.Protected, "old result cannot commit while reinitializing");
        AssertEqual(ProtectionState.Unavailable, duringReinit.Audio.State, "reinitializing channel is unavailable");
        AssertTrue(
            duringReinit.Details.Contains(ProtectionProviderDetailCodes.InitializationPending),
            "reinitialization pending detail preserved");
        AssertEqual(1, audio.QueryCalls, "old apply does not verify while generation is stale");

        releaseReinitInit.TrySetResult();
        ProtectionStatus recovered = await reinitialize.WaitAsync(WaitLimit);
        AssertEqual(ProtectionState.Protected, recovered.Audio.State, "fresh post-reinit query verifies protected");
        AssertEqual(2, audio.InitializeCalls, "provider reinitialized once");
        AssertEqual(2, audio.StartCalls, "provider restarted once");
        AssertEqual(1, audio.StopCalls, "provider stopped once before reinit");
        AssertEqual(2, audio.QueryCalls, "only startup and fresh post-reinit query ran");
    }

    private static async Task ProviderCoordinator_DuplicateReinitializeIsRejected()
    {
        var reinitInitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReinitInit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int initializeCalls = 0;

        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        audio.InitializeHandler = async (_, _) =>
        {
            if (Interlocked.Increment(ref initializeCalls) >= 2)
            {
                reinitInitStarted.TrySetResult();
                await releaseReinitInit.Task.ConfigureAwait(false);
            }

            return ProtectionProviderInitResult.Success;
        };
        audio.QueryHandler = _ => ValueTask.FromResult(
            ProtectionChannelObservation.VerifiedProtected(ProtectionVerificationEvidence.Complete("fresh_verified")));

        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(composite, audio);
        await coordinator.StartAsync().WaitAsync(WaitLimit);

        Task<ProtectionStatus> firstReinit = coordinator
            .ReinitializeChannelAsync(MediaChannel.Audio)
            .AsTask();
        await reinitInitStarted.Task.WaitAsync(WaitLimit);

        ProtectionStatus duplicate = await coordinator
            .ReinitializeChannelAsync(MediaChannel.Audio)
            .AsTask()
            .WaitAsync(WaitLimit);
        AssertTrue(duplicate.Audio.State != ProtectionState.Protected, "duplicate reinit does not commit protection");
        AssertEqual(ProtectionState.Unavailable, duplicate.Audio.State, "duplicate reinit keeps channel unavailable");
        AssertTrue(
            duplicate.Details.Contains(ProtectionProviderDetailCodes.InitializationPending),
            "duplicate reinit returns current pending state");
        AssertEqual(2, audio.InitializeCalls, "duplicate reinit rejected while first reinit is in progress");
        AssertEqual(1, audio.StopCalls, "duplicate reinit does not stop provider again");
        AssertEqual(1, audio.StartCalls, "duplicate reinit does not restart provider before first finishes");

        releaseReinitInit.TrySetResult();
        ProtectionStatus final = await firstReinit.WaitAsync(WaitLimit);
        AssertEqual(ProtectionState.Protected, final.Audio.State, "first reinit completes with fresh verification");
        AssertEqual(2, audio.InitializeCalls, "first reinit initialized once");
        AssertEqual(2, audio.StartCalls, "first reinit started once");
        AssertEqual(2, audio.QueryCalls, "startup and reinit query only");
    }

    private static async Task ProviderCoordinator_StopDuringReinitializeDoesNotStartProvider()
    {
        var reinitInitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReinitInit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int initializeCalls = 0;

        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        audio.InitializeHandler = async (_, _) =>
        {
            if (Interlocked.Increment(ref initializeCalls) >= 2)
            {
                reinitInitStarted.TrySetResult();
                await releaseReinitInit.Task.ConfigureAwait(false);
            }

            return ProtectionProviderInitResult.Success;
        };
        audio.QueryHandler = _ => ValueTask.FromResult(
            ProtectionChannelObservation.VerifiedProtected(ProtectionVerificationEvidence.Complete("fresh_verified")));

        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(composite, audio);
        await coordinator.StartAsync().WaitAsync(WaitLimit);

        Task<ProtectionStatus> reinit = coordinator
            .ReinitializeChannelAsync(MediaChannel.Audio)
            .AsTask();
        await reinitInitStarted.Task.WaitAsync(WaitLimit);

        await coordinator.StopAsync().WaitAsync(WaitLimit);
        AssertTrue(
            composite.GetStatus().Details.Contains(ProtectionProviderDetailCodes.Stopped),
            "stop invalidation visible while reinit is awaiting initialize");

        releaseReinitInit.TrySetResult();
        ProtectionStatus afterReinit = await reinit.WaitAsync(WaitLimit);
        AssertEqual(ProtectionState.Unavailable, afterReinit.Audio.State, "stop wins after late initialize");
        AssertTrue(afterReinit.Details.Contains(ProtectionProviderDetailCodes.Stopped), "stopped snapshot remains");
        AssertEqual(1, audio.StartCalls, "late initialize does not start provider");
        AssertEqual(1, audio.QueryCalls, "no fresh query after stop wins");

        ProtectionTarget target = CreateTarget(MediaChannel.Audio, "audio_target");
        ProtectionStatus applyAfterStop = await coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);
        AssertEqual(0, audio.ApplyCalls, "apply after stop does not invoke provider");
        AssertEqual(ProtectionState.Unavailable, applyAfterStop.Audio.State, "apply after stop remains unavailable");
    }

    private static async Task ProviderCoordinator_TimeoutAndOtherChannelApplyRunIndependently()
    {
        var audioStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAudio = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var audioReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        audio.ApplyHandler = async (_, _) =>
        {
            audioStarted.TrySetResult();
            await releaseAudio.Task.ConfigureAwait(false);
            audioReturned.TrySetResult();
            return ProtectionApplyResult.Applied;
        };

        int videoApplied = 0;
        var video = new FakeChannelProvider(MediaChannel.Camera, "fake_video");
        video.ApplyHandler = (_, _) =>
        {
            Volatile.Write(ref videoApplied, 1);
            return ValueTask.FromResult(ProtectionApplyResult.Applied);
        };
        video.QueryHandler = _ => ValueTask.FromResult(
            Volatile.Read(ref videoApplied) == 1
                ? ProtectionChannelObservation.VerifiedProtected(ProtectionVerificationEvidence.Complete("video_verified"))
                : ProtectionChannelObservation.Unknown("video_initial"));

        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(
            composite,
            new[] { audio, video },
            options: ShortTimeouts());
        await coordinator.StartAsync().WaitAsync(WaitLimit);
        ProtectionTarget audioTarget = CreateTarget(MediaChannel.Audio, "audio_target");
        ProtectionTarget videoTarget = CreateTarget(MediaChannel.Camera, "video_target");

        Task<ProtectionStatus> audioApply = coordinator
            .ApplyAsync(MediaChannel.Audio, audioTarget, enableProtection: true)
            .AsTask();
        await audioStarted.Task.WaitAsync(WaitLimit);

        ProtectionStatus videoStatus = await coordinator
            .ApplyAsync(MediaChannel.Camera, videoTarget, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);
        AssertEqual(ProtectionState.Protected, videoStatus.Camera.State, "video apply completes while audio is pending");
        AssertEqual(ProtectionState.Unknown, videoStatus.Audio.State, "audio remains verification pending");

        ProtectionStatus timedOut = await audioApply.WaitAsync(WaitLimit);
        AssertEqual(ProtectionState.Unavailable, timedOut.Audio.State, "audio times out independently");
        AssertTrue(
            timedOut.Details.Contains(ProtectionProviderDetailCodes.OperationTimedOut),
            "audio timeout detail present");
        AssertEqual(ProtectionState.Protected, timedOut.Camera.State, "video protected state is preserved");
        AssertEqual(ProtectionState.PartiallyProtected, timedOut.Overall, "overall reflects partial channel status");
        AssertEqual(1, audio.ApplyCalls, "audio apply attempted once");
        AssertEqual(1, video.ApplyCalls, "video apply attempted once");

        releaseAudio.TrySetResult();
        await audioReturned.Task.WaitAsync(WaitLimit);
        ProtectionStatus final = composite.GetStatus();
        AssertEqual(ProtectionState.Protected, final.Camera.State, "late audio result cannot change video");
        AssertEqual(ProtectionState.Unavailable, final.Audio.State, "late audio result cannot restore protected");
    }

    private static async Task ProviderCoordinator_RefreshAndApplyRaceDuringQuarantine()
    {
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int refreshAttempt = 0;
        int blockRefresh = 0;

        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        audio.ApplyHandler = async (_, _) =>
        {
            applyStarted.TrySetResult();
            await releaseApply.Task.ConfigureAwait(false);
            applyReturned.TrySetResult();
            return ProtectionApplyResult.Applied;
        };
        audio.QueryHandler = async _ =>
        {
            if (Volatile.Read(ref blockRefresh) == 1 && Interlocked.Increment(ref refreshAttempt) == 1)
            {
                refreshStarted.TrySetResult();
                await releaseRefresh.Task.ConfigureAwait(false);
            }

            return ProtectionChannelObservation.VerifiedProtected(
                ProtectionVerificationEvidence.Complete("refresh_verified"));
        };

        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(composite, audio, options: ShortTimeouts());
        await coordinator.StartAsync().WaitAsync(WaitLimit);
        ProtectionTarget target = CreateTarget(MediaChannel.Audio, "audio_target");

        ProtectionStatus timedOut = await coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);
        AssertEqual(ProtectionState.Unavailable, timedOut.Audio.State, "timeout establishes quarantine");
        releaseApply.TrySetResult();
        await applyReturned.Task.WaitAsync(WaitLimit);

        Volatile.Write(ref blockRefresh, 1);
        Task<ProtectionStatus> refreshTask = coordinator
            .RefreshChannelAsync(MediaChannel.Audio)
            .AsTask();
        await refreshStarted.Task.WaitAsync(WaitLimit);

        ProtectionStatus blockedApply = await coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);
        AssertEqual(1, audio.ApplyCalls, "refresh-in-progress blocks concurrent apply");
        AssertTrue(blockedApply.Audio.State != ProtectionState.Protected, "refresh in-flight is unconfirmed");
        AssertTrue(
            blockedApply.Details.Contains(ProtectionProviderDetailCodes.VerificationPending),
            "refresh in-flight exposes pending detail");

        releaseRefresh.TrySetResult();
        ProtectionStatus refreshed = await refreshTask.WaitAsync(WaitLimit);
        AssertEqual(ProtectionState.Protected, refreshed.Audio.State, "fresh refresh query verifies protected");
        AssertEqual(ProtectionConfirmation.Confirmed, refreshed.Audio.Confirmation, "refresh result confirmed");
        AssertEqual(2, audio.QueryCalls, "startup and refresh query only");
    }

    private static async Task ProviderCoordinator_DisposeWhileLateOperationCompletes()
    {
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateFaulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        audio.ApplyHandler = async (_, _) =>
        {
            applyStarted.TrySetResult();
            await releaseApply.Task.ConfigureAwait(false);
            lateFaulted.TrySetResult();
            throw new InvalidOperationException("late provider failure");
        };

        var composite = new CompositeProtectionStatusProvider();
        var coordinator = CreateCoordinator(composite, audio, options: ShortTimeouts());
        await coordinator.StartAsync().WaitAsync(WaitLimit);
        ProtectionTarget target = CreateTarget(MediaChannel.Audio, "audio_target");

        ProtectionStatus timedOut = await coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);
        AssertEqual(ProtectionState.Unavailable, timedOut.Audio.State, "apply timed out before dispose");

        await coordinator.DisposeAsync().AsTask().WaitAsync(WaitLimit);
        AssertEqual(1, audio.DisposeCalls, "provider disposed while late operation is still pending");

        releaseApply.TrySetResult();
        await lateFaulted.Task.WaitAsync(WaitLimit);
        await Task.Yield();

        ProtectionStatus final = composite.GetStatus();
        AssertEqual(ProtectionState.Unavailable, final.Audio.State, "late callback after dispose cannot commit");
        AssertTrue(final.Details.Contains(ProtectionProviderDetailCodes.Stopped), "disposed snapshot exposes stopped detail");

        await AssertThrowsAsync<ObjectDisposedException>(
            () => coordinator.ApplyAsync(MediaChannel.Audio, target, enableProtection: true).AsTask(),
            "disposed coordinator rejects apply");
    }

    private static async Task ProviderCoordinator_RefreshInvalidatesProtectedWhileQueryInFlight()
    {
        var queryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQuery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int blockQuery = 0;

        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        audio.ApplyHandler = (_, _) => ValueTask.FromResult(ProtectionApplyResult.Applied);
        audio.QueryHandler = async _ =>
        {
            if (Volatile.Read(ref blockQuery) == 1)
            {
                queryStarted.TrySetResult();
                await releaseQuery.Task.ConfigureAwait(false);
            }

            return ProtectionChannelObservation.VerifiedProtected(
                ProtectionVerificationEvidence.Complete("refresh_verified"));
        };

        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(composite, audio);
        await coordinator.StartAsync().WaitAsync(WaitLimit);
        ProtectionTarget target = CreateTarget(MediaChannel.Audio, "audio_target");

        ProtectionStatus initial = await coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);
        AssertEqual(ProtectionState.Protected, initial.Audio.State, "initial apply protected");

        Volatile.Write(ref blockQuery, 1);
        Task<ProtectionStatus> refreshTask = coordinator
            .RefreshChannelAsync(MediaChannel.Audio)
            .AsTask();
        await queryStarted.Task.WaitAsync(WaitLimit);

        ProtectionStatus inFlight = composite.GetStatus();
        AssertTrue(inFlight.Audio.State != ProtectionState.Protected, "refresh invalidates old protected immediately");
        AssertEqual(ProtectionState.Unknown, inFlight.Audio.State, "refresh in-flight status is unknown");
        AssertTrue(
            inFlight.Details.Contains(ProtectionProviderDetailCodes.VerificationPending),
            "refresh in-flight detail present");

        releaseQuery.TrySetResult();
        ProtectionStatus refreshed = await refreshTask.WaitAsync(WaitLimit);
        AssertEqual(ProtectionState.Protected, refreshed.Audio.State, "refresh restores protected after verification");
    }

    private static async Task ProviderCoordinator_ConcurrentStartAndStopIsSafe()
    {
        var initializeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInitialize = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        audio.InitializeHandler = async (_, _) =>
        {
            initializeStarted.TrySetResult();
            await releaseInitialize.Task.ConfigureAwait(false);
            return ProtectionProviderInitResult.Success;
        };

        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(composite, audio);
        Task start1 = coordinator.StartAsync();
        Task start2 = coordinator.StartAsync();
        AssertTrue(ReferenceEquals(start1, start2), "concurrent StartAsync calls share one start operation");
        await initializeStarted.Task.WaitAsync(WaitLimit);

        await coordinator.StopAsync().WaitAsync(WaitLimit);
        ProtectionStatus stopped = composite.GetStatus();
        AssertEqual(ProtectionState.Unavailable, stopped.Audio.State, "stop wins while initialize is in progress");
        AssertTrue(stopped.Details.Contains(ProtectionProviderDetailCodes.Stopped), "stopped detail present");

        releaseInitialize.TrySetResult();
        await Task.WhenAll(start1, start2).WaitAsync(WaitLimit);

        AssertEqual(1, audio.InitializeCalls, "initialize attempted once across concurrent starts");
        AssertEqual(0, audio.StartCalls, "late initialize completion does not start provider after stop");
        AssertEqual(0, audio.QueryCalls, "no initial query after stop wins");
        ProtectionStatus final = composite.GetStatus();
        AssertEqual(ProtectionState.Unavailable, final.Audio.State, "stopped snapshot remains after late initialize");
        AssertTrue(final.Details.Contains(ProtectionProviderDetailCodes.Stopped), "stopped detail remains");

        ProtectionTarget target = CreateTarget(MediaChannel.Audio, "audio_target");
        await coordinator.ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask()
            .WaitAsync(WaitLimit);
        AssertEqual(0, audio.ApplyCalls, "apply after stopped start does not invoke provider");
    }

    private static async Task HostRuntime_ProviderInitializationFailureIsIsolated()
    {
        using var workspace = new TempWorkspace();
        string settingsPath = Path.Combine(workspace.Path, "settings.json");
        string logPath = Path.Combine(workspace.Path, "logs", "agent.log");
        AgentRuntimeOptions options = AgentRuntimeOptions.Create(settingsPath, logPath);
        string pipeName = "CueBlind.Agent.ProviderTest." + Guid.NewGuid().ToString("N");

        var failingAudio = new FakeChannelProvider(MediaChannel.Audio, "host_audio")
        {
            InitializeHandler = (_, _) => ValueTask.FromResult(
                ProtectionProviderInitResult.Failed("host_init_failure")),
        };
        var healthyVideo = new FakeChannelProvider(MediaChannel.Camera, "host_video");
        healthyVideo.QueryHandler = _ => ValueTask.FromResult(
            ProtectionChannelObservation.Unknown("host_video_ready"));

        AgentHostRuntime runtime = AgentHostRuntime.Create(
            options,
            services =>
            {
                services.AddSingleton<IProtectionChannelProvider>(failingAudio);
                services.AddSingleton<IProtectionChannelProvider>(healthyVideo);
                services.AddSingleton(provider => new NamedPipeAgentServer(
                    provider.GetRequiredService<IPolicyExecutionService>(),
                    provider.GetRequiredService<CueBlind.Agent.Logging.ISafeAgentLogger>(),
                    provider.GetRequiredService<ProtectionProviderCoordinator>(),
                    pipeName));
            });

        IPolicyExecutionService? policy = null;
        try
        {
            await runtime.StartAsync().WaitAsync(WaitLimit);
            policy = runtime.Services.GetRequiredService<IPolicyExecutionService>();
            AssertTrue(policy.IsInitialized, "policy initialized despite provider failure");
            AssertEqual(ProtectionState.Unavailable, policy.Status.Audio.State, "failed audio channel unavailable");
            AssertTrue(
                policy.Status.Details.Contains(ProtectionProviderDetailCodes.InitializationFailed),
                "host status includes initialization failure detail");
            AssertEqual(ProtectionState.Unknown, policy.Status.Camera.State, "healthy video channel remains available");
            AssertTrue(policy.Status.Details.Contains("host_video_ready"), "healthy video detail visible");
            AssertEqual(1, failingAudio.InitializeCalls, "failed provider attempted once");
            AssertEqual(0, failingAudio.StartCalls, "failed provider not started");
            AssertEqual(1, healthyVideo.StartCalls, "healthy provider started");
        }
        finally
        {
            await runtime.StopAsync().WaitAsync(WaitLimit);
        }

        AssertTrue(policy is not null, "policy service observed");
        IPolicyExecutionService stoppedPolicy = policy!;
        AssertEqual(ProtectionState.Unavailable, stoppedPolicy.Status.Audio.State, "audio invalidated after host stop");
        AssertEqual(ProtectionState.Unavailable, stoppedPolicy.Status.Camera.State, "video invalidated after host stop");
        AssertTrue(
            stoppedPolicy.Status.Details.Contains(ProtectionProviderDetailCodes.Stopped),
            "host stop snapshot exposes stopped detail");

        string log = File.ReadAllText(logPath);
        AssertTrue(log.Contains("agent.host.started", StringComparison.Ordinal), "host start logged");
        AssertTrue(
            log.Contains("agent.provider.initialization_failed", StringComparison.Ordinal),
            "provider initialization failure logged safely");
        AssertTrue(
            !log.Contains("agent.host.stop_failed", StringComparison.Ordinal),
            "host stop did not fail during provider disposal");
        AssertTrue(
            !log.Contains("agent.provider.dispose_failed", StringComparison.Ordinal),
            "provider disposal succeeded");
    }

    private static readonly ProtectionChannelObservation Verified =
        ProtectionChannelObservation.VerifiedProtected(ProtectionVerificationEvidence.Complete("recheck_verified"));

    private static async Task ProviderCoordinator_RecheckDropsProtectedWhenEvidenceIsLost()
    {
        var hung = new TaskCompletionSource<ProtectionChannelObservation>();
        (string Name, Func<ValueTask<ProtectionChannelObservation>> Query, string Detail)[] cases =
        [
            ("route lost", () => ValueTask.FromResult(ProtectionChannelObservation.Unavailable("fake_route_lost")), "fake_route_lost"),
            ("query fault", () => throw new InvalidOperationException("fake"), ProtectionProviderDetailCodes.QueryFailed),
            ("query timeout", () => new ValueTask<ProtectionChannelObservation>(hung.Task), ProtectionProviderDetailCodes.OperationTimedOut),
        ];

        foreach (var (name, query, detail) in cases)
        {
            var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
            var video = new FakeChannelProvider(MediaChannel.Camera, "fake_video");
            audio.QueryHandler = _ => ValueTask.FromResult(Verified);
            video.QueryHandler = _ => ValueTask.FromResult(Verified);
            var composite = new CompositeProtectionStatusProvider();
            await using var coordinator = CreateCoordinator(composite, [audio, video], ShortTimeouts());
            await coordinator.StartAsync().WaitAsync(WaitLimit);

            AssertTrue(!await coordinator.RecheckChannelAsync(MediaChannel.Audio), $"{name}: unchanged recheck");
            AssertEqual(ProtectionState.Protected, composite.GetStatus().Audio.State, $"{name}: still protected");

            audio.QueryHandler = _ => query();
            AssertTrue(
                await coordinator.RecheckChannelAsync(MediaChannel.Audio).AsTask().WaitAsync(WaitLimit),
                $"{name}: change reported");
            ProtectionStatus status = composite.GetStatus();
            AssertEqual(ProtectionState.Unavailable, status.Audio.State, $"{name}: protected dropped");
            AssertTrue(status.Details.Contains(detail), $"{name}: detail present");
            AssertEqual(ProtectionState.Protected, status.Camera.State, $"{name}: other channel unaffected");
            AssertEqual(0, audio.ApplyCalls, $"{name}: recheck never applies");
        }

        hung.SetResult(Verified);
    }

    private static async Task ProviderCoordinator_RecheckKeepsStatusVisibleAndDoesNotRejectCommands()
    {
        var queryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQuery = new TaskCompletionSource<ProtectionChannelObservation>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        audio.QueryHandler = _ => ValueTask.FromResult(Verified);
        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(
            composite,
            audio,
            new ProtectionProviderOptions
            {
                TotalBudget = TimeSpan.FromSeconds(10),
                VerifyTimeout = TimeSpan.FromSeconds(5),
            });
        await coordinator.StartAsync().WaitAsync(WaitLimit);

        audio.QueryHandler = _ =>
        {
            queryStarted.TrySetResult();
            return new ValueTask<ProtectionChannelObservation>(releaseQuery.Task);
        };
        Task<bool> recheck = coordinator.RecheckChannelAsync(MediaChannel.Audio).AsTask();
        await queryStarted.Task.WaitAsync(WaitLimit);
        AssertEqual(ProtectionState.Protected, composite.GetStatus().Audio.State, "status does not flicker during recheck");

        ProtectionTarget target = CreateTarget(MediaChannel.Audio, "audio_target");
        Task<ProtectionStatus> command = coordinator
            .ApplyAsync(MediaChannel.Audio, target, enableProtection: true)
            .AsTask();
        AssertEqual(0, audio.ApplyCalls, "provider calls stay serialized");

        audio.QueryHandler = _ => ValueTask.FromResult(Verified);
        releaseQuery.SetResult(Verified);
        await recheck.WaitAsync(WaitLimit);
        ProtectionStatus applied = await command.WaitAsync(WaitLimit);
        AssertEqual(1, audio.ApplyCalls, "user command runs after the recheck");
        AssertEqual(ProtectionState.Protected, applied.Audio.State, "user command verified");

        int queries = audio.QueryCalls;
        await coordinator.RecheckChannelAsync(MediaChannel.Audio);
        AssertEqual(queries + 1, audio.QueryCalls, "monitoring resumes after the command");

        // A waiting command that is canceled must not block monitoring forever.
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource<ProtectionChannelObservation>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        audio.QueryHandler = _ =>
        {
            secondStarted.TrySetResult();
            return new ValueTask<ProtectionChannelObservation>(releaseSecond.Task);
        };
        recheck = coordinator.RecheckChannelAsync(MediaChannel.Audio).AsTask();
        await secondStarted.Task.WaitAsync(WaitLimit);
        using var cts = new CancellationTokenSource();
        command = coordinator.ApplyAsync(MediaChannel.Audio, target, enableProtection: true, cts.Token).AsTask();
        cts.Cancel();
        await AssertThrowsAsync<OperationCanceledException>(() => command, "waiting command is cancelable");
        audio.QueryHandler = _ => ValueTask.FromResult(Verified);
        releaseSecond.SetResult(Verified);
        await recheck.WaitAsync(WaitLimit);
        queries = audio.QueryCalls;
        await coordinator.RecheckChannelAsync(MediaChannel.Audio);
        AssertEqual(queries + 1, audio.QueryCalls, "monitoring resumes after a canceled command");
        AssertEqual(1, audio.ApplyCalls, "canceled command never reached the provider");
    }

    private static async Task ProviderCoordinator_RecheckIgnoresUnprotectedChannels()
    {
        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        audio.QueryHandler = _ => ValueTask.FromResult(ProtectionChannelObservation.Unknown("fake_initial"));
        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(composite, audio);
        AssertTrue(!await coordinator.RecheckChannelAsync(MediaChannel.Audio), "not started");
        await coordinator.StartAsync().WaitAsync(WaitLimit);

        audio.QueryHandler = _ => ValueTask.FromResult(Verified);
        AssertTrue(!await coordinator.RecheckChannelAsync(MediaChannel.Audio), "unprotected channel skipped");
        AssertTrue(!await coordinator.RecheckChannelAsync(MediaChannel.Camera), "missing provider skipped");
        AssertEqual(1, audio.QueryCalls, "only the startup query ran");
        AssertEqual(ProtectionState.Unknown, composite.GetStatus().Audio.State, "recheck never upgrades a channel");
    }

    private static async Task ProviderCoordinator_RecheckRestoresOnlyAnAcknowledgedEnable()
    {
        ProtectionTarget target = ProtectionTarget.Create("target", "app", "path", MediaChannel.Audio);
        foreach (var (name, enable, accepted, restored) in new[]
        {
            ("enable accepted", true, true, true),
            ("enable rejected", true, false, false),
            ("disabled", false, true, false),
        })
        {
            var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
            audio.ApplyHandler = (_, _) => ValueTask.FromResult(
                accepted ? ProtectionApplyResult.Applied : ProtectionApplyResult.Failed("fake_failed"));
            audio.QueryHandler = _ => ValueTask.FromResult(ProtectionChannelObservation.Unknown("fake_not_yet"));
            var composite = new CompositeProtectionStatusProvider();
            await using var coordinator = CreateCoordinator(composite, audio);
            await coordinator.StartAsync().WaitAsync(WaitLimit);
            await coordinator.ApplyAsync(MediaChannel.Audio, target, enable);
            AssertTrue(composite.GetStatus().Audio.State != ProtectionState.Protected, $"{name}: not protected yet");

            audio.QueryHandler = _ => ValueTask.FromResult(Verified);
            AssertEqual(restored, await coordinator.RecheckChannelAsync(MediaChannel.Audio), $"{name}: change reported");
            AssertEqual(
                restored,
                composite.GetStatus().Audio.State == ProtectionState.Protected,
                $"{name}: protected after recheck");
            AssertEqual(1, audio.ApplyCalls, $"{name}: recheck never applies");

            if (restored)
            {
                // A later command replaces the acknowledgement even when it fails.
                audio.ApplyHandler = (_, _) => ValueTask.FromResult(ProtectionApplyResult.Failed("fake_failed"));
                await coordinator.ApplyAsync(MediaChannel.Audio, target, enableProtection: true);
                AssertTrue(!await coordinator.RecheckChannelAsync(MediaChannel.Audio), "failed command is not restored");
            }
        }
    }

    private static async Task ProviderCoordinator_StopFencesRecheckInFlight()
    {
        var queryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQuery = new TaskCompletionSource<ProtectionChannelObservation>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var audio = new FakeChannelProvider(MediaChannel.Audio, "fake_audio");
        audio.QueryHandler = _ => ValueTask.FromResult(Verified);
        var composite = new CompositeProtectionStatusProvider();
        await using var coordinator = CreateCoordinator(composite, audio);
        await coordinator.StartAsync().WaitAsync(WaitLimit);
        audio.QueryHandler = _ =>
        {
            queryStarted.TrySetResult();
            return new ValueTask<ProtectionChannelObservation>(releaseQuery.Task);
        };
        Task<bool> recheck = coordinator.RecheckChannelAsync(MediaChannel.Audio).AsTask();
        await queryStarted.Task.WaitAsync(WaitLimit);
        await coordinator.StopAsync().WaitAsync(WaitLimit);
        releaseQuery.SetResult(Verified);
        await recheck.WaitAsync(WaitLimit);
        ProtectionStatus status = composite.GetStatus();
        AssertEqual(ProtectionState.Unavailable, status.Audio.State, "late recheck cannot restore protected after stop");
        AssertTrue(status.Details.Contains(ProtectionProviderDetailCodes.Stopped), "stopped detail remains");
    }

    private static async Task HostRuntime_MonitorPublishesLostProtection()
    {
        using var workspace = new TempWorkspace();
        string logPath = Path.Combine(workspace.Path, "logs", "agent.log");
        AgentRuntimeOptions options = AgentRuntimeOptions.Create(
            Path.Combine(workspace.Path, "settings.json"), logPath);
        string pipeName = "CueBlind.Agent.ProviderTest." + Guid.NewGuid().ToString("N");
        var rechecked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeChannelProvider audio = new(MediaChannel.Audio, "host_audio");
        audio.QueryHandler = _ =>
        {
            if (audio.QueryCalls >= 4)
            {
                rechecked.TrySetResult();
            }

            return ValueTask.FromResult(Verified);
        };

        AgentHostRuntime runtime = AgentHostRuntime.Create(
            options,
            services =>
            {
                services.AddSingleton(new ProtectionProviderOptions { RecheckInterval = TimeSpan.FromMilliseconds(20) });
                services.AddSingleton<IProtectionChannelProvider>(audio);
                services.AddSingleton(provider => new NamedPipeAgentServer(
                    provider.GetRequiredService<IPolicyExecutionService>(),
                    provider.GetRequiredService<CueBlind.Agent.Logging.ISafeAgentLogger>(),
                    provider.GetRequiredService<ProtectionProviderCoordinator>(),
                    pipeName));
            });
        try
        {
            await runtime.StartAsync().WaitAsync(WaitLimit);
            IPolicyExecutionService policy = runtime.Services.GetRequiredService<IPolicyExecutionService>();
            await rechecked.Task.WaitAsync(WaitLimit);
            AssertEqual(ProtectionState.Protected, policy.Status.Audio.State, "protected while evidence is fresh");

            var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            policy.StateChanged += (_, _) =>
            {
                if (policy.Status.Audio.State == ProtectionState.Unavailable)
                {
                    lost.TrySetResult();
                }
            };
            audio.QueryHandler = _ => ValueTask.FromResult(ProtectionChannelObservation.Unavailable("host_route_lost"));
            await lost.Task.WaitAsync(WaitLimit);
            AssertTrue(policy.Status.Details.Contains("host_route_lost"), "agent status publishes the loss");
        }
        finally
        {
            await runtime.StopAsync().WaitAsync(WaitLimit);
        }

        string log = File.ReadAllText(logPath);
        AssertEqual(1, log.Split("agent.provider.protection_lost").Length - 1, "loss logged once");
        AssertEqual(2, log.Split("agent.provider.observation_committed").Length - 1, "unchanged rechecks are not logged");
        AssertTrue(!log.Contains("agent.host.stop_failed", StringComparison.Ordinal), "host stop clean");
    }

    private static ProtectionProviderCoordinator CreateCoordinator(
        CompositeProtectionStatusProvider composite,
        params FakeChannelProvider[] providers)
    {
        return CreateCoordinator(composite, providers, options: null);
    }

    private static ProtectionProviderCoordinator CreateCoordinator(
        CompositeProtectionStatusProvider composite,
        FakeChannelProvider provider,
        ProtectionProviderOptions? options = null)
    {
        return CreateCoordinator(
            composite,
            new[] { provider },
            options);
    }

    private static ProtectionProviderCoordinator CreateCoordinator(
        CompositeProtectionStatusProvider composite,
        FakeChannelProvider[] providers,
        ProtectionProviderOptions? options = null)
    {
        return new ProtectionProviderCoordinator(
            providers,
            composite,
            new TestLogger(),
            options ?? ProtectionProviderOptions.Default);
    }

    private static ProtectionProviderOptions ShortTimeouts()
    {
        return new ProtectionProviderOptions
        {
            TotalBudget = TimeSpan.FromMilliseconds(200),
            ApplyTimeout = ShortTimeout,
            VerifyTimeout = ShortTimeout,
            StopTimeout = TimeSpan.FromMilliseconds(500),
        };
    }

    private static ProtectionTarget CreateTarget(MediaChannel channel, string targetId)
    {
        return ProtectionTarget.Create(targetId, "fake.exe", "fake." + targetId, channel);
    }

    private static void AssertTrue(bool condition, string message)
    {
        if (!condition)
        {
            throw new ProviderTestFailureException(message);
        }
    }

    private static void AssertEqual<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new ProviderTestFailureException(
                $"{message}: expected '{expected}', got '{actual}'");
        }
    }

    private static void AssertThrows<TException>(Action action, string context)
        where TException : Exception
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
            throw new ProviderTestFailureException(
                $"{context}: expected {typeof(TException).Name}, got {ex.GetType().Name}");
        }

        throw new ProviderTestFailureException($"{context}: expected {typeof(TException).Name}");
    }

    private static async Task AssertThrowsAsync<TException>(Func<Task> action, string context)
        where TException : Exception
    {
        try
        {
            await action().WaitAsync(WaitLimit);
        }
        catch (TException)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new ProviderTestFailureException(
                $"{context}: expected {typeof(TException).Name}, got {ex.GetType().Name}");
        }

        throw new ProviderTestFailureException($"{context}: expected {typeof(TException).Name}");
    }

    private sealed class FakeChannelProvider : IProtectionChannelProvider
    {
        private int _initializeCalls;
        private int _startCalls;
        private int _queryCalls;
        private int _applyCalls;
        private int _stopCalls;
        private int _disposeCalls;
        private int _disposeStarted;

        public FakeChannelProvider(MediaChannel channel, string providerId)
        {
            Channel = channel;
            ProviderId = providerId;
        }

        public MediaChannel Channel { get; }

        public string ProviderId { get; set; }

        public Func<ProtectionProviderContext, CancellationToken, ValueTask<ProtectionProviderInitResult>>
            InitializeHandler { get; set; } =
            static (_, _) => ValueTask.FromResult(ProtectionProviderInitResult.Success);

        public Func<CancellationToken, ValueTask> StartHandler { get; set; } =
            static _ => ValueTask.CompletedTask;

        public Func<CancellationToken, ValueTask<ProtectionChannelObservation>> QueryHandler { get; set; } =
            static _ => ValueTask.FromResult(
                ProtectionChannelObservation.Unknown("fake_unverified"));

        public Func<ProtectionApplyRequest, CancellationToken, ValueTask<ProtectionApplyResult>>
            ApplyHandler { get; set; } =
            static (_, _) => ValueTask.FromResult(ProtectionApplyResult.Applied);

        public Func<CancellationToken, ValueTask> StopHandler { get; set; } =
            static _ => ValueTask.CompletedTask;

        public Func<ValueTask> DisposeHandler { get; set; } =
            static () => ValueTask.CompletedTask;

        public int InitializeCalls => Volatile.Read(ref _initializeCalls);

        public int StartCalls => Volatile.Read(ref _startCalls);

        public int QueryCalls => Volatile.Read(ref _queryCalls);

        public int ApplyCalls => Volatile.Read(ref _applyCalls);

        public int StopCalls => Volatile.Read(ref _stopCalls);

        public int DisposeCalls => Volatile.Read(ref _disposeCalls);

        public ValueTask<ProtectionProviderInitResult> InitializeAsync(
            ProtectionProviderContext context,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(context);
            Interlocked.Increment(ref _initializeCalls);
            return InitializeHandler(context, cancellationToken);
        }

        public ValueTask StartAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _startCalls);
            return StartHandler(cancellationToken);
        }

        public ValueTask<ProtectionChannelObservation> QueryStatusAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _queryCalls);
            return QueryHandler(cancellationToken);
        }

        public ValueTask<ProtectionApplyResult> ApplyAsync(
            ProtectionApplyRequest request,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            Interlocked.Increment(ref _applyCalls);
            return ApplyHandler(request, cancellationToken);
        }

        public ValueTask StopAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _stopCalls);
            return StopHandler(cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposeStarted, 1) == 0)
            {
                Interlocked.Increment(ref _disposeCalls);
                await DisposeHandler().ConfigureAwait(false);
            }
        }
    }

    private sealed class TestLogger : Logging.ISafeAgentLogger
    {
        public void Info(string eventCode)
        {
        }

        public void Warning(string eventCode)
        {
        }

        public void Error(string eventCode, Exception? exception = null)
        {
        }
    }

    private sealed class TempWorkspace : IDisposable
    {
        public TempWorkspace()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "CueBlind-Provider-Tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"CueBlind provider test cleanup failed: {ex.GetType().Name}");
            }
        }
    }

    private sealed class ProviderTestFailureException(string message) : Exception(message);
}
