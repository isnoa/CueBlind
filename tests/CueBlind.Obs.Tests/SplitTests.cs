using System.IO;
using System.IO.Pipes;
using CueBlind.Agent.Modules.Obs;
using CueBlind.Agent.Providers;
using CueBlind.Agent.Services;
using CueBlind.Agent.Settings;
using CueBlind.Agent.UI;
using CueBlind.Contracts.Ipc;
using CueBlind.Contracts.Policy;
using CueBlind.Contracts.Protection;
using CueBlind.Transport;
using Microsoft.Extensions.DependencyInjection;
using static CueBlind.Obs.Tests.Program;

namespace CueBlind.Obs.Tests;

/// <summary>Camera and screen are protected on their own, although they can need the same scene or source.</summary>
internal static class SplitTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return (nameof(Split_HidesAndShowsEachOnItsOwn), Split_HidesAndShowsEachOnItsOwn);
        yield return (nameof(Split_SourceThatMayShowBothWaitsForBoth), Split_SourceThatMayShowBothWaitsForBoth);
        yield return (nameof(Split_PrivacySceneStaysUntilNeitherNeedsIt), Split_PrivacySceneStaysUntilNeitherNeedsIt);
        yield return (nameof(Split_WhatTheUserLetsThroughIsNoProblem), Split_WhatTheUserLetsThroughIsNoProblem);
        yield return (nameof(Split_SceneWithoutScreenIsOffWhenTurnedOff), Split_SceneWithoutScreenIsOffWhenTurnedOff);
        yield return (nameof(Split_SetupChecksEachChannel), Split_SetupChecksEachChannel);
        yield return (nameof(Split_PopupSetsOneChannel), Split_PopupSetsOneChannel);
        yield return (nameof(Split_KeepsTheChoicesOfEarlierVersions), Split_KeepsTheChoicesOfEarlierVersions);
    }

    private static ObsSceneItem Source(int id, string name, string kind, bool enabled = true) =>
        new(name, kind, false, enabled, id);

    private static MockObsServer CreateServer()
    {
        var server = new MockObsServer();
        server.SceneItems["Camera"] = [Source(1, "Cam", "dshow_input"), Source(2, "Display", "monitor_capture")];
        server.Inputs["Display"] = ("monitor_capture", null);
        return server;
    }

    private static string Visible(MockObsServer server) =>
        string.Join(',', server.SceneItems["Camera"].Where(item => item.IsEnabled).Select(item => item.SourceName));

    private static string Describe(ObsSetupTests.HostFixture host) => string.Join(
        ", ",
        Enum.GetValues<MediaChannel>().Select(channel =>
            ProtectionStatusPresenter.DescribeChannel(host.Policy.Policy, host.Policy.Status, channel).State));

    private const string On = "보호 중 (확인됨)";
    private const string Off = "꺼짐";
    private const string NotSetUp = "비활성";

    private static async Task Split_HidesAndShowsEachOnItsOwn()
    {
        await using MockObsServer server = CreateServer();
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "", videoMethod: ObsVideoMethod.HideSources);
        AssertEqual($"{Off}, {Off}, {NotSetUp}", Describe(host), "nothing is on");

        AssertEqual(ProtectionState.Protected, await host.SetCameraAsync(true), "camera on");
        AssertEqual("Display", Visible(server), "only the camera is hidden");
        AssertEqual($"{On}, {Off}, {NotSetUp}", Describe(host), "only the camera is protected");
        AssertEqual(ProtectionState.PartiallyProtected, host.Policy.Status.Overall, "not everything");

        AssertEqual(ProtectionState.Protected, await host.SetScreenAsync(true), "screen on");
        AssertEqual("", Visible(server), "both hidden");
        await host.RestartAsync();
        AssertEqual($"{On}, {On}, {NotSetUp}", Describe(host), "confirmed again after a restart");

        await host.SetCameraAsync(false);
        AssertEqual("Cam", Visible(server), "the screen stays hidden");
        AssertEqual($"{Off}, {On}, {NotSetUp}", Describe(host), "only the camera is off");
        await host.SetScreenAsync(false);
        AssertEqual("Cam,Display", Visible(server), "all back");
        AssertTrue(!File.Exists(host.RestorePath), "nothing left to undo");
    }

    private static async Task Split_SourceThatMayShowBothWaitsForBoth()
    {
        foreach (bool cameraFirst in new[] { true, false })
        {
            await using var server = new MockObsServer();
            server.SceneItems["Camera"] = [Source(1, "Plugin", "some_plugin")];
            await using var host = await ObsSetupTests.HostFixture.StartAsync();
            await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "", videoMethod: ObsVideoMethod.HideSources);
            Task<ProtectionState> SetAsync(bool first, bool enabled) =>
                first == cameraFirst ? host.SetCameraAsync(enabled) : host.SetScreenAsync(enabled);

            AssertEqual(ProtectionState.Protected, await SetAsync(true, true), "first on");
            AssertEqual("", Visible(server), "hidden for the first");
            AssertEqual(ProtectionState.Protected, await SetAsync(false, true), "second on");
            await SetAsync(true, false);
            AssertEqual("", Visible(server), "still needed by the second");
            AssertTrue(Describe(host).Contains(Off, StringComparison.Ordinal), "the first is off all the same");
            await host.RestartAsync();
            await SetAsync(false, false);
            AssertEqual("Plugin", Visible(server), "shown by the last");
            AssertEqual($"{Off}, {Off}, {NotSetUp}", Describe(host), "off");
        }

        // Both at the same time, as the shortcut does.
        await using var both = new MockObsServer();
        both.SceneItems["Camera"] = [Source(1, "Plugin", "some_plugin")];
        await using var fixture = await ObsSetupTests.HostFixture.StartAsync();
        await fixture.Setup.SaveAsync(both.Port, MockObsServer.Password, "", videoMethod: ObsVideoMethod.HideSources);
        for (int i = 0; i < 10; i++)
        {
            AssertEqual(ProtectionState.Protected, await fixture.SetVideoAsync(true), "both on");
            AssertEqual("", Visible(both), "hidden");
            await fixture.SetVideoAsync(false);
            AssertEqual("Plugin", Visible(both), "shown again");
            AssertEqual($"{Off}, {Off}, {NotSetUp}", Describe(fixture), "both off");
        }
    }

    private static async Task Split_PrivacySceneStaysUntilNeitherNeedsIt()
    {
        await using var server = new MockObsServer();
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy");
        AssertEqual(ProtectionState.Protected, await host.SetCameraAsync(true), "camera on");
        AssertEqual("Privacy", server.CurrentScene, "switched for the camera");
        await host.SetScreenAsync(true);
        AssertEqual($"{On}, {On}, {NotSetUp}", Describe(host), "one scene for both");

        await host.SetCameraAsync(false);
        AssertEqual("Privacy", server.CurrentScene, "the screen still needs it");
        AssertEqual($"{Off}, {On}, {NotSetUp}", Describe(host), "the camera is off, although the scene hides it");
        await host.RestartAsync();
        AssertEqual($"{Off}, {On}, {NotSetUp}", Describe(host), "the same after a restart");
        await host.SetScreenAsync(false);
        AssertEqual("Camera", server.CurrentScene, "back to the scene from before");

        // Both at the same time, also with a scene that cannot be confirmed.
        server.SceneItems["Privacy"] = [Source(1, "Plugin", "some_plugin")];
        for (int i = 0; i < 10; i++)
        {
            await host.SetVideoAsync(true);
            AssertEqual("Privacy", server.CurrentScene, "on");
            await host.SetVideoAsync(false);
            AssertEqual("Camera", server.CurrentScene, "off");
            AssertEqual($"{Off}, {Off}, {NotSetUp}", Describe(host), "both off");
        }

        AssertTrue(!File.Exists(host.RestorePath), "nothing left to undo");
    }

    private static async Task Split_WhatTheUserLetsThroughIsNoProblem()
    {
        await using MockObsServer server = CreateServer();
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(
            server.Port, MockObsServer.Password, "", true, ObsVideoMethod.HideSources, keepVisible: ["Display"]);
        using ProtectionControl control = ControlTests.Create(host, new AgentPreferences());
        var notices = new List<ProtectionNotice>();
        control.Notified += notices.Add;
        const string Result = "카메라 보호 중 (확인됨) Protected, 화면 막지 않음 Neutral, 오디오 보호 중 (확인됨) Protected";

        await control.ToggleAsync();
        AssertEqual("Display", Visible(server), "the display stays");
        AssertEqual(Result, ControlTests.Describe(notices[^1]), "said as it is");
        AssertTrue(host.Policy.Status.Screen.State != ProtectionState.Protected, "never called protected");
        AssertTrue(!control.TogglesOn, "all of it is on");
        await control.ToggleAsync();
        AssertEqual("Cam,Display", Visible(server), "off with the same key");
        AssertEqual("카메라 꺼짐 Neutral, 화면 꺼짐 Neutral, 오디오 꺼짐 Neutral", ControlTests.Describe(notices[^1]), "off");

        notices.Clear();
        await control.HandleDetectionAsync(ControlTests.Page(sensitive: true));
        AssertEqual(Result, ControlTests.Describe(notices[^1]), "automatically");
        int shown = notices.Count;
        int requests = server.Received.Count(request => (string?)request["requestType"] == "SetSceneItemEnabled");
        await control.HandleDetectionAsync(ControlTests.Page(sensitive: true));
        AssertEqual(shown, notices.Count, "quiet with every further report");
        AssertEqual(
            requests,
            server.Received.Count(request => (string?)request["requestType"] == "SetSceneItemEnabled"),
            "and nothing is done again");
        await control.HandleDetectionAsync(ControlTests.Page(sensitive: false));
        await ControlTests.WaitAsync(() => Visible(server) == "Cam,Display" && !host.Policy.Policy.IsAnyEnabled, "released");

        // A capture that was added later is not let through.
        await control.ToggleAsync();
        await Task.Delay(300);
        await server.ChangeItemsAsync(
            "Camera", "SceneItemCreated", [.. server.SceneItems["Camera"], Source(3, "New", "window_capture")]);
        await ControlTests.WaitAsync(
            () => host.Policy.Status.Details.Contains("obs_source_visible:screen"), "the new capture is a problem");
        AssertTrue(control.TogglesOn, "the shortcut protects again");
        await control.ToggleAsync();
        AssertEqual("Display", Visible(server), "hidden too");
        AssertEqual(ProtectionState.Protected, host.Policy.Status.Screen.State, "now something is kept back");
    }

    private static async Task Split_SceneWithoutScreenIsOffWhenTurnedOff()
    {
        await using var server = new MockObsServer();
        server.SceneItems["Camera"] = [Source(1, "Cam", "dshow_input")];
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        ObsSaveResult saved = await host.Setup.SaveAsync(
            server.Port, MockObsServer.Password, "", videoMethod: ObsVideoMethod.HideSources);
        AssertEqual(MediaChannel.Screen, saved.NothingToProtect.Single(), "told when saving");
        AssertEqual($"{Off}, {Off}, {NotSetUp}", Describe(host), "a scene without a screen is no protection");

        AssertEqual(ProtectionState.Protected, await host.SetVideoAsync(true), "on");
        await host.RestartAsync();
        AssertEqual($"{On}, {On}, {NotSetUp}", Describe(host), "still on after a restart");
        await server.ChangeItemsAsync(
            "Camera", "SceneItemCreated", [.. server.SceneItems["Camera"], Source(2, "Display", "monitor_capture")]);
        await ControlTests.WaitAsync(() => host.Policy.Status.Screen.State == ProtectionState.AttentionRequired, "a screen appeared");
        AssertEqual(ProtectionState.Protected, await host.SetScreenAsync(true), "hidden");
        await host.SetVideoAsync(false);
        AssertEqual($"{Off}, {Off}, {NotSetUp}", Describe(host), "off");

        server.SceneItems["Camera"] = [];
        await host.SetVideoAsync(true);
        await host.SetVideoAsync(false);
        AssertEqual($"{Off}, {Off}, {NotSetUp}", Describe(host), "off in an empty scene");
        AssertTrue(!File.Exists(host.RestorePath), "nothing left to undo");
    }

    private static async Task Split_SetupChecksEachChannel()
    {
        await using MockObsServer server = CreateServer();
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        Task<ObsSaveResult> SaveAsync(bool camera, bool screen, params string[] keep) => host.Setup.SaveAsync(
            server.Port, MockObsServer.Password, "", videoMethod: ObsVideoMethod.HideSources,
            keepVisible: keep, protectCamera: camera, protectScreen: screen);
        string Targets() => string.Join(',', host.Policy.Policy.Allowlist.Targets.Select(target => target.TargetId).Order());

        await AssertFailsAsync("obs_nothing_selected", () => SaveAsync(false, false));
        await AssertFailsAsync("obs_no_source_selected", () => SaveAsync(true, true, "Display", "Webcam"));
        await AssertFailsAsync("obs_no_source_selected", () => SaveAsync(false, true, "Display"));
        AssertEqual("", Targets(), "nothing saved");
        AssertEqual(
            MediaChannel.Screen,
            (await SaveAsync(true, true, "Display")).NothingToProtect.Single(),
            "leaving out all of one channel is a choice");
        AssertEqual("obs_camera,obs_screen", Targets(), "both saved");

        await SaveAsync(true, false, "Display");
        AssertEqual("obs_camera", Targets(), "only the camera can be turned on");
        AssertEqual($"{Off}, {NotSetUp}, {NotSetUp}", Describe(host), "the screen is not used");
        using (ProtectionControl control = ControlTests.Create(host, new AgentPreferences()))
        {
            await control.ToggleAsync();
            AssertEqual("Display", Visible(server), "the shortcut leaves the screen alone");
        }

        await AssertFailsAsync("obs_protection_active", () => SaveAsync(false, true));
        await SaveAsync(true, true);
        AssertEqual("obs_camera,obs_screen", Targets(), "adding the screen while the camera is hidden");
        await host.SetVideoAsync(false);
        await SaveAsync(false, true);
        AssertEqual("obs_screen", Targets(), "the other way round");

        // Written by a version that knew only video.
        File.WriteAllText(
            host.ObsPath,
            $$"""{"port":{{server.Port}},"privacyScene":"Privacy","videoMethod":"HideSources","muteMicrophones":true,"keepVisible":["Display"],"keepAudible":[]}""");
        AssertTrue(
            host.Setup.LoadSettings() is { ProtectCamera: true, ProtectScreen: true, MuteMicrophones: true, KeepVisible: ["Display"] },
            "earlier settings protect both");
    }

    private static async Task AssertFailsAsync(string detail, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (ObsSetupException ex)
        {
            AssertEqual(detail, ex.Detail, "reason");
            AssertTrue(ProtectionStatusPresenter.DescribeObsDetail(ex.Detail) is not null, "explained");
            return;
        }

        throw new InvalidDataException($"expected {detail}");
    }

    private static async Task Split_PopupSetsOneChannel()
    {
        await using MockObsServer server = CreateServer();
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "", videoMethod: ObsVideoMethod.HideSources);

        ProtectionStatusMessage status = await SetAsync("obs_screen", screen: true);
        AssertEqual("Cam", Visible(server), "only the screen is hidden");
        AssertEqual(ProtectionState.Protected, status.Screen, "screen");
        AssertEqual(ProtectionState.AttentionRequired, status.Camera, "camera");
        AssertEqual(ProtectionState.PartiallyProtected, status.Overall, "overall");
        AssertEqual(
            "audio_protection_not_configured,camera_protection_disabled_by_user,obs_sources_hidden:screen",
            string.Join(',', status.Details.Order(StringComparer.Ordinal)),
            "what the popup explains");
        await SetAsync("obs_screen", screen: false);
        AssertEqual("Cam,Display", Visible(server), "shown again");

        // The request must name the channel of its target.
        await using var client = await ConnectAsync();
        await TransportFraming.WriteFrameAsync(client, ProtocolCodec.Serialize(ProtectionSetMessage.Create(
            "wrong", "obs_screen", cameraProtection: true, screenProtection: false, audioProtection: false, ProtectionSetSource.UserAction)));
        AssertTrue(
            ProtocolCodec.Parse((await TransportFraming.ReadFrameAsync(client))!).Message is ProtocolErrorMessage,
            "the camera is no choice for the screen target");
        AssertEqual("Cam,Display", Visible(server), "nothing changed");

        async Task<NamedPipeClientStream> ConnectAsync()
        {
            var pipe = new NamedPipeClientStream(".", host.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(5000);
            return pipe;
        }

        async Task<ProtectionStatusMessage> SetAsync(string target, bool screen)
        {
            await using NamedPipeClientStream pipe = await ConnectAsync();
            await TransportFraming.WriteFrameAsync(pipe, ProtocolCodec.Serialize(ProtectionSetMessage.Create(
                "popup", target, cameraProtection: false, screenProtection: screen, audioProtection: false, ProtectionSetSource.UserAction)));
            return (ProtectionStatusMessage)ProtocolCodec.Parse((await TransportFraming.ReadFrameAsync(pipe))!).Message!;
        }
    }

    private static Task Split_KeepsTheChoicesOfEarlierVersions()
    {
        string root = Path.Combine(Path.GetTempPath(), "CueBlind-Obs-Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "preferences.json");
        try
        {
            foreach (bool video in new[] { true, false })
            {
                File.WriteAllText(
                    path,
                    $$"""{"version":2,"hotkey":null,"autoProtectVideo":{{(video ? "true" : "false")}},"autoProtectAudio":{{(video ? "false" : "true")}},"autoRelease":false}""");
                var store = new PreferencesStore(path);
                AssertEqual(
                    new AgentPreferences
                    {
                        AutoProtectCamera = video, AutoProtectScreen = video, AutoProtectAudio = !video, AutoRelease = false,
                    },
                    store.Current,
                    "the choice for video counts for both");
                AssertTrue(store.TrySave(store.Current with { AutoProtectScreen = !video }), "chosen on its own");
                AssertEqual(store.Current, new PreferencesStore(path).Current, "loaded again");
            }

            return Task.CompletedTask;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
