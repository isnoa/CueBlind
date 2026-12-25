using System.Diagnostics;
using System.Text.Json.Nodes;
using CueBlind.Agent.Modules.Obs;
using CueBlind.Agent.Providers;
using CueBlind.Agent.Services;
using CueBlind.Agent.Settings;
using CueBlind.Agent.UI;
using CueBlind.Contracts.Protection;
using static CueBlind.Obs.Tests.Program;

namespace CueBlind.Obs.Tests;

/// <summary>Runs audio protection in the real Agent host, with the target saved by the settings window.</summary>
internal static class ObsAudioProviderTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return (nameof(Audio_IsOffUntilTheUserAllowsIt), Audio_IsOffUntilTheUserAllowsIt);
        yield return (nameof(Audio_MutesEveryMicrophoneAndRestores), Audio_MutesEveryMicrophoneAndRestores);
        yield return (nameof(Audio_LeavesWhatTheUserExcluded), Audio_LeavesWhatTheUserExcluded);
        yield return (nameof(Audio_NeverUnmutesWhatTheUserMuted), Audio_NeverUnmutesWhatTheUserMuted);
        yield return (nameof(Audio_AcceptedButIgnoredMuteIsNotProtected), Audio_AcceptedButIgnoredMuteIsNotProtected);
        yield return (nameof(Audio_UnknownSourcesCountAsMicrophones), Audio_UnknownSourcesCountAsMicrophones);
        yield return (nameof(Audio_NoticesChangesInObsPromptly), Audio_NoticesChangesInObsPromptly);
        yield return (nameof(Audio_AndVideoTogetherAreFullyProtected), Audio_AndVideoTogetherAreFullyProtected);
        yield return (nameof(Audio_StaysMutedWhenRemovedOrStopped), Audio_StaysMutedWhenRemovedOrStopped);
    }

    private static async Task Audio_IsOffUntilTheUserAllowsIt()
    {
        await using var server = new MockObsServer();
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        var model = new ObsSettingsViewModel(host.Setup) { PortText = server.Port.ToString() };
        await model.LoadScenesAsync(MockObsServer.Password);
        model.SelectedScene = "Privacy";
        AssertTrue(!model.MuteMicrophones, "never preselected");
        await model.SaveAsync(MockObsServer.Password);
        AssertTrue(!host.Policy.Policy.Allowlist.Contains(ObsSetupService.AudioTargetId), "no audio target");
        AssertAudio(host, ProtectionState.Unavailable, ProtectionProviderDetailCodes.NotConfigured(MediaChannel.Audio));

        model.MuteMicrophones = true;
        await model.SaveAsync("");
        AssertEqual(
            "Mic, Webcam",
            string.Join(", ", model.AudioSources.Where(choice => choice.IsProtected).Select(choice => choice.Name).Order()),
            "the user sees what will be muted");
        AssertTrue(Muted(server).Length == 0 && !host.Policy.Policy.AudioProtectionEnabled, "saving mutes nothing");
        AssertAudio(host, ProtectionState.AttentionRequired, ObsDetailCodes.MicrophoneLive);
        AssertEqual(3, new SettingsStore(host.SettingsPath).Load().Settings.Allowlist.Targets.Count, "all targets persisted");
        AssertTrue(new ObsSettingsViewModel(host.Setup).MuteMicrophones, "saved choice shown");

        await host.SetAudioAsync(true);
        model.MuteMicrophones = false;
        await model.SaveAsync("");
        AssertTrue(
            model.Message.Contains("보호를 끈 뒤", StringComparison.Ordinal)
                && host.Policy.Policy.Allowlist.Contains(ObsSetupService.AudioTargetId),
            "refused while microphones are muted");
        await host.SetAudioAsync(false);
        await model.SaveAsync("");
        AssertEqual(0, Muted(server).Length, "no microphone is left muted");
        AssertTrue(
            !host.Policy.Policy.Allowlist.Contains(ObsSetupService.AudioTargetId)
                && !host.Policy.Policy.AudioProtectionEnabled,
            "audio target removed");
        AssertAudio(host, ProtectionState.Unavailable, ProtectionProviderDetailCodes.NotConfigured(MediaChannel.Audio));
    }

    private static async Task Audio_MutesEveryMicrophoneAndRestores()
    {
        await using var server = new MockObsServer();
        await using var host = await StartAsync(server);
        for (int round = 0; round < 2; round++)
        {
            AssertEqual(ProtectionState.Protected, await host.SetAudioAsync(true), "protected");
            AssertAudio(host, ProtectionState.Protected, ObsDetailCodes.MicrophonesMuted);
            AssertEqual("Mic,Webcam", string.Join(',', Muted(server)), "microphone and camera sound, not computer sound");
            AssertEqual(ProtectionState.Protected, await host.SetAudioAsync(true), "enabling twice");
            AssertEqual(ProtectionState.AttentionRequired, await host.SetAudioAsync(false), "off");
            AssertEqual(0, Muted(server).Length, "restored");
        }

        AssertEqual("Camera", server.CurrentScene, "audio protection never switches the scene");
    }

    private static async Task Audio_LeavesWhatTheUserExcluded()
    {
        await using var server = new MockObsServer();
        await using var host = await StartAsync(server);
        Task Exclude(params string[] names) => host.Setup.SaveAsync(
            server.Port, null, "Privacy", muteMicrophones: true, keepAudible: names);

        await host.SetAudioAsync(true);
        AssertEqual("Mic,Webcam", string.Join(',', Muted(server)), "everything by default");
        await Exclude("Webcam");
        await host.SetAudioAsync(false);
        AssertEqual("", string.Join(',', Muted(server)), "what was muted before it was excluded is restored");

        AssertEqual(ProtectionState.Protected, await host.SetAudioAsync(true), "protected");
        AssertEqual("Mic", string.Join(',', Muted(server)), "excluded input still audible");
        AssertAudio(host, ProtectionState.Protected, ObsDetailCodes.MicrophonesExcluded);

        await Task.Delay(300);
        await server.ChangeInputAsync("New mic", "wasapi_input_capture", false, "InputCreated");
        await WaitForAudioAsync(host, ProtectionState.AttentionRequired, "an input added later is not excluded");
        await host.SetAudioAsync(true);
        AssertEqual("Mic,New mic", string.Join(',', Muted(server).Order()), "muted too");
        await host.SetAudioAsync(false);
        AssertEqual("", string.Join(',', Muted(server)), "restored");

        try
        {
            await Exclude("Webcam", "Mic", "New mic");
            AssertTrue(false, "nothing to mute must not be saved");
        }
        catch (ObsSetupException ex)
        {
            AssertEqual(ObsDetailCodes.NoMicrophoneSelected, ex.Detail, "explained");
        }

        AssertEqual("Webcam", string.Join(',', host.Setup.LoadSettings()!.KeepAudible), "previous choice kept");
    }

    private static async Task Audio_NeverUnmutesWhatTheUserMuted()
    {
        await using var server = new MockObsServer();
        await using var host = await StartAsync(server);
        server.Inputs["Mic"] = ("wasapi_input_capture", true);
        await host.SetAudioAsync(true);
        await host.SetAudioAsync(false);
        AssertEqual("Mic", string.Join(',', Muted(server)), "only what CueBlind muted is restored");

        // The same as after a restart: everything is muted and CueBlind does not know by whom.
        server.Inputs["Webcam"] = ("dshow_input", true);
        AssertEqual(ProtectionState.Protected, await host.SetAudioAsync(true), "already muted");
        AssertTrue(await host.SetAudioAsync(false) != ProtectionState.Protected, "not shown as protected");
        AssertTrue(host.Policy.Status.Details.Contains(ObsDetailCodes.MicrophonesLeftMuted), "explained");
        AssertEqual("Mic,Webcam", string.Join(',', Muted(server)), "left muted");
    }

    private static async Task Audio_AcceptedButIgnoredMuteIsNotProtected()
    {
        await using var server = new MockObsServer();
        await using var host = await StartAsync(server);
        server.OnRequest = (socket, request) => MockObsServer.SendTextAsync(
            socket,
            (string)request["requestType"]! == "SetInputMute"
                && (string)request["requestData"]!["inputName"]! == "Webcam"
                ? MockObsServer.Response(request, true, 100)
                : server.Answer(request));
        AssertEqual(ProtectionState.AttentionRequired, await host.SetAudioAsync(true), "one microphone still live");
        AssertTrue(host.Policy.Status.Details.Contains(ObsDetailCodes.MicrophoneLive), "explained");
    }

    private static async Task Audio_UnknownSourcesCountAsMicrophones()
    {
        await using var server = new MockObsServer();
        await using var host = await StartAsync(server);
        foreach (string kind in new[] { "some_plugin_source", "browser_source", "decklink-input" })
        {
            server.Inputs.Clear();
            server.Inputs["Other"] = (kind, false);
            await host.SetAudioAsync(true);
            AssertEqual("Other", string.Join(',', Muted(server)), kind);
            await host.SetAudioAsync(false);
        }

        server.Inputs.Clear();
        server.Inputs["Desktop"] = ("wasapi_output_capture", false);
        server.Inputs["Image"] = ("image_source", null);
        AssertEqual(ProtectionState.Unavailable, await host.SetAudioAsync(true), "nothing to protect is not protected");
        AssertTrue(host.Policy.Status.Details.Contains(ObsDetailCodes.MicrophoneNotFound), "explained");
    }

    private static async Task Audio_NoticesChangesInObsPromptly()
    {
        // Disposed below: OBS ends while the Agent is running.
        var server = new MockObsServer();
        await using var host = await StartAsync(server);
        await host.SetAudioAsync(true);
        // Let the rechecks caused by CueBlind's own requests finish; they must not find the changes below.
        await Task.Delay(300);

        await server.ChangeInputAsync("Mic", "wasapi_input_capture", false);
        await WaitForAudioAsync(host, ProtectionState.AttentionRequired, "unmuted by the user");
        AssertEqual("Webcam", string.Join(',', Muted(server)), "the user's choice is not undone");
        await server.ChangeInputAsync("Mic", "wasapi_input_capture", true);
        await WaitForAudioAsync(host, ProtectionState.Protected, "muted again");

        await Task.Delay(300);
        await server.ChangeInputAsync("New mic", "wasapi_input_capture", false, "InputCreated");
        await WaitForAudioAsync(host, ProtectionState.AttentionRequired, "microphone added");
        AssertEqual(ProtectionState.Protected, await host.SetAudioAsync(true), "applied again");

        await server.DisposeAsync();
        await WaitForAudioAsync(host, ProtectionState.Unavailable, "OBS ended");
    }

    private static async Task Audio_AndVideoTogetherAreFullyProtected()
    {
        await using var server = new MockObsServer();
        await using var host = await StartAsync(server);
        await host.SetAudioAsync(true);
        AssertTrue(host.Policy.Status.Overall != ProtectionState.Protected, "video is still open");
        await host.SetVideoAsync(true);
        AssertEqual(ProtectionState.Protected, host.Policy.Status.Overall, "both confirmed");

        await host.SetVideoAsync(false);
        AssertEqual(ProtectionState.Protected, host.Policy.Status.Audio.State, "channels are independent");
        AssertTrue(host.Policy.Status.Overall != ProtectionState.Protected, "video is open again");
    }

    private static async Task Audio_StaysMutedWhenRemovedOrStopped()
    {
        await using var server = new MockObsServer();
        await using (var host = await StartAsync(server))
        {
            await host.SetAudioAsync(true);
        }

        AssertEqual("Mic,Webcam", string.Join(',', Muted(server)), "closing the Agent never opens the microphone");
        await using (var host = await StartAsync(server))
        {
            await host.Setup.RemoveAsync();
            AssertEqual(0, host.Policy.Policy.Allowlist.Targets.Count, "both targets removed");
            AssertAudio(host, ProtectionState.Unavailable, ProtectionProviderDetailCodes.NotConfigured(MediaChannel.Audio));
        }

        AssertEqual("Mic,Webcam", string.Join(',', Muted(server)), "removing the settings never opens the microphone");
    }

    private static async Task<ObsSetupTests.HostFixture> StartAsync(MockObsServer server)
    {
        ObsSetupTests.HostFixture host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy", muteMicrophones: true);
        return host;
    }

    private static string[] Muted(MockObsServer server) =>
        [.. server.Inputs.Where(input => input.Value.Muted == true).Select(input => input.Key).Order(StringComparer.Ordinal)];

    private static void AssertAudio(ObsSetupTests.HostFixture host, ProtectionState state, string detail)
    {
        ProtectionStatus status = host.Policy.Status;
        AssertTrue(
            status.Audio.State == state && status.Details.Contains(detail),
            $"expected {state}/{detail}, got {status.Audio.State}/{string.Join(',', status.Details)}");
    }

    private static async Task WaitForAudioAsync(ObsSetupTests.HostFixture host, ProtectionState expected, string context)
    {
        // Shorter than the periodic recheck, so only the notification from OBS can be the cause.
        var elapsed = Stopwatch.StartNew();
        while (host.Policy.Status.Audio.State != expected)
        {
            AssertTrue(elapsed.Elapsed < TimeSpan.FromSeconds(2), $"{context}: still {host.Policy.Status.Audio.State}");
            await Task.Delay(10);
        }
    }
}
