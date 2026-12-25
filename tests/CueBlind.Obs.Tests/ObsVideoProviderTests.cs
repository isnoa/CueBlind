using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using CueBlind.Agent.Logging;
using CueBlind.Agent.Modules.Obs;
using CueBlind.Agent.Providers;
using CueBlind.Agent.Runtime;
using CueBlind.Agent.Services;
using CueBlind.Agent.UI;
using CueBlind.Contracts.Policy;
using CueBlind.Contracts.Protection;
using Microsoft.Extensions.DependencyInjection;
using static CueBlind.Obs.Tests.Program;

namespace CueBlind.Obs.Tests;

/// <summary>Runs the provider behind the real coordinator with its default time limits.</summary>
internal static class ObsVideoProviderTests
{
    private const string Privacy = "Privacy";
    private const string DisabledByUser = "protection_disabled_by_user";

    private static readonly IReadOnlyList<ProtectionTarget> Targets = [.. ObsSetupService.CreatePictureTargets()];

    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return (nameof(Provider_SwitchesVerifiesAndRestoresScene), Provider_SwitchesVerifiesAndRestoresScene);
        yield return (nameof(Provider_RestoresTheSceneThatWasActive), Provider_RestoresTheSceneThatWasActive);
        yield return (nameof(Provider_IsNotProtectedBeforeTransitionEnds), Provider_IsNotProtectedBeforeTransitionEnds);
        yield return (nameof(Provider_UnverifiableTransitionsAreNeverProtected), Provider_UnverifiableTransitionsAreNeverProtected);
        yield return (nameof(Provider_AcceptedButIgnoredSwitchIsNotProtected), Provider_AcceptedButIgnoredSwitchIsNotProtected);
        yield return (nameof(Provider_SceneChangeDuringVerificationIsNotProtected), Provider_SceneChangeDuringVerificationIsNotProtected);
        yield return (nameof(Provider_RecheckDetectsSceneChangeAndObsExit), Provider_RecheckDetectsSceneChangeAndObsExit);
        yield return (nameof(Provider_LostConnectionIsNeverATimeout), Provider_LostConnectionIsNeverATimeout);
        yield return (nameof(Host_DropsProtectedPromptlyOnSceneChangeAndObsExit), Host_DropsProtectedPromptlyOnSceneChangeAndObsExit);
        yield return (nameof(Host_ChangeDuringApplyIsNotMissed), Host_ChangeDuringApplyIsNotMissed);
        yield return (nameof(Provider_FollowsObsThatIsStartedLater), Provider_FollowsObsThatIsStartedLater);
        yield return (nameof(Host_NoticesObsExitWhileProtectionIsOff), Host_NoticesObsExitWhileProtectionIsOff);
        yield return (nameof(Host_RecoversAfterLongTransitionAndReturn), Host_RecoversAfterLongTransitionAndReturn);
        yield return (nameof(Provider_CameraInPrivacySceneIsNeverProtected), Provider_CameraInPrivacySceneIsNeverProtected);
        yield return (nameof(Host_NoticesCameraAddedToPrivacyScene), Host_NoticesCameraAddedToPrivacyScene);
        yield return (nameof(Hide_HidesVerifiesAndShowsOnlyItsOwnSources), Hide_HidesVerifiesAndShowsOnlyItsOwnSources);
        yield return (nameof(Video_LeavesWhatTheUserExcluded), Video_LeavesWhatTheUserExcluded);
        yield return (nameof(Hide_FollowsTheSceneAndKeepsItsRecord), Hide_FollowsTheSceneAndKeepsItsRecord);
        yield return (nameof(Hide_UncertainOrIgnoredIsNeverProtected), Hide_UncertainOrIgnoredIsNeverProtected);
        yield return (nameof(Provider_ReconnectsAfterObsRestart), Provider_ReconnectsAfterObsRestart);
        yield return (nameof(Provider_SetupProblemsAreReportedWithoutQuarantine), Provider_SetupProblemsAreReportedWithoutQuarantine);
        yield return (nameof(Provider_SilentObsStaysWithinTimeLimits), Provider_SilentObsStaysWithinTimeLimits);
        yield return (nameof(Provider_NeverGuessesSceneOrTarget), Provider_NeverGuessesSceneOrTarget);
        yield return (nameof(Provider_StoppingKeepsPrivacyScene), Provider_StoppingKeepsPrivacyScene);
        yield return (nameof(CredentialStore_RoundTripsInWindows), CredentialStore_RoundTripsInWindows);
        yield return (nameof(Settings_AreStrict), Settings_AreStrict);
        yield return (nameof(Host_UsesProviderOnlyWhenConfigured), Host_UsesProviderOnlyWhenConfigured);
        yield return (nameof(Presenter_ExplainsEveryObsDetail), Presenter_ExplainsEveryObsDetail);
    }

    private static async Task Provider_SwitchesVerifiesAndRestoresScene()
    {
        await using var server = new MockObsServer();
        await using var fixture = await Fixture.StartAsync(server.Port);
        fixture.AssertVideo(ProtectionState.AttentionRequired, ObsDetailCodes.PrivacySceneInactive);
        AssertEqual("Camera", server.CurrentScene, "starting never switches");

        await fixture.SetAsync(true);
        fixture.AssertVideo(ProtectionState.Protected, ObsDetailCodes.ProgramSceneVerified);
        AssertEqual(Privacy, server.CurrentScene, "privacy scene active");
        await fixture.SetAsync(true);
        fixture.AssertVideo(ProtectionState.Protected, ObsDetailCodes.ProgramSceneVerified);

        await fixture.SetAsync(false);
        fixture.AssertVideo(ProtectionState.AttentionRequired, DisabledByUser);
        AssertEqual("Camera", server.CurrentScene, "previous scene restored");
        AssertEqual(2, server.Connections, "one connection for each channel, reused");
    }

    private static async Task Provider_RestoresTheSceneThatWasActive()
    {
        await using var server = new MockObsServer();
        server.Scenes.AddRange(["Game", "Chat"]);
        await using var fixture = await Fixture.StartAsync(server.Port);
        foreach (string scene in new[] { "Game", "Chat", "Camera" })
        {
            server.CurrentScene = scene;
            await fixture.SetAsync(true);
            AssertEqual(Privacy, server.CurrentScene, $"protected from {scene}");
            await fixture.SetAsync(false);
            AssertEqual(scene, server.CurrentScene, "the scene used before is restored");
        }

        // A scene the user chose while protected is kept.
        await fixture.SetAsync(true);
        server.CurrentScene = "Chat";
        await fixture.SetAsync(false);
        AssertEqual("Chat", server.CurrentScene, "the user's choice is kept");
    }

    private static async Task Provider_IsNotProtectedBeforeTransitionEnds()
    {
        await using (var server = new MockObsServer { TransitionDuration = TimeSpan.FromMilliseconds(300) })
        await using (var fixture = await Fixture.StartAsync(server.Port))
        {
            var elapsed = Stopwatch.StartNew();
            await fixture.SetAsync(true);
            fixture.AssertVideo(ProtectionState.Protected, ObsDetailCodes.ProgramSceneVerified);
            AssertTrue(elapsed.Elapsed >= server.TransitionDuration, "waited for the transition");
        }

        await using (var server = new MockObsServer { TransitionDuration = TimeSpan.FromSeconds(4) })
        await using (var fixture = await Fixture.StartAsync(server.Port))
        {
            await fixture.SetAsync(true);
            fixture.AssertVideo(ProtectionState.Unknown, ObsDetailCodes.TransitionInProgress);
            server.TransitionDuration = TimeSpan.Zero;
            await fixture.SetAsync(true);
            fixture.AssertVideo(ProtectionState.Protected, ObsDetailCodes.ProgramSceneVerified);
        }
    }

    private static async Task Provider_UnverifiableTransitionsAreNeverProtected()
    {
        await using var server = new MockObsServer { TransitionOverride = "Stinger" };
        await using var fixture = await Fixture.StartAsync(server.Port);
        await fixture.SetAsync(true);
        fixture.AssertVideo(ProtectionState.Unknown, ObsDetailCodes.TransitionOverrideUnsupported);
        AssertEqual(Privacy, server.CurrentScene, "still switched to the safer scene");

        server.TransitionOverride = null;
        server.StudioMode = true;
        await fixture.SetAsync(true);
        fixture.AssertVideo(ProtectionState.Unknown, ObsDetailCodes.StudioModeUnsupported);
    }

    private static async Task Provider_AcceptedButIgnoredSwitchIsNotProtected()
    {
        await using var server = new MockObsServer();
        await using var fixture = await Fixture.StartAsync(server.Port);
        server.OnRequest = (socket, request) => MockObsServer.SendTextAsync(
            socket,
            IsSwitch(request) ? MockObsServer.Response(request, true, 100) : server.Answer(request));
        await fixture.SetAsync(true);
        fixture.AssertVideo(ProtectionState.AttentionRequired, ObsDetailCodes.PrivacySceneInactive);

        server.OnRequest = null;
        await fixture.SetAsync(true);
        server.OnRequest = (socket, request) => MockObsServer.SendTextAsync(
            socket,
            IsSwitch(request) ? MockObsServer.Response(request, true, 100) : server.Answer(request));
        await fixture.SetAsync(false);
        // The last one returns to the scene from before, so it is the one that notices.
        fixture.AssertReported(ProtectionProviderDetailCodes.DeactivationUnconfirmed);
    }

    private static async Task Provider_SceneChangeDuringVerificationIsNotProtected()
    {
        await using var server = new MockObsServer();
        await using var fixture = await Fixture.StartAsync(server.Port);
        int cursorReads = 0;
        server.OnRequest = async (socket, request) =>
        {
            await MockObsServer.SendTextAsync(socket, server.Answer(request));
            // The second read belongs to the verification query; the user switches back right after it.
            if ((string)request["requestType"]! == "GetCurrentSceneTransitionCursor" && ++cursorReads == 2)
            {
                server.CurrentScene = "Camera";
            }
        };
        await fixture.SetAsync(true, MediaChannel.Camera);
        AssertEqual(2, cursorReads, "scene changed during verification");
        fixture.AssertChannel(MediaChannel.Camera, ProtectionState.AttentionRequired, ObsDetailCodes.PrivacySceneInactive);
    }

    private static async Task Provider_RecheckDetectsSceneChangeAndObsExit()
    {
        await using (var server = new MockObsServer())
        await using (var fixture = await Fixture.StartAsync(server.Port))
        {
            await fixture.SetAsync(true);
            server.CurrentScene = "Camera";
            AssertTrue(await fixture.RecheckAsync(), "change reported");
            fixture.AssertVideo(ProtectionState.AttentionRequired, ObsDetailCodes.PrivacySceneInactive);
            AssertEqual("Camera", server.CurrentScene, "recheck never switches");
        }

        var exiting = new MockObsServer();
        await using var other = await Fixture.StartAsync(exiting.Port);
        await other.SetAsync(true);
        await exiting.DisposeAsync();
        AssertTrue(await other.RecheckAsync(), "OBS exit reported");
        other.AssertVideo(ProtectionState.Unavailable, ObsDetailCodes.NotReachable);
    }

    private static async Task Provider_LostConnectionIsNeverATimeout()
    {
        // The reading loop and the next request notice the loss at the same time, in either order.
        for (int i = 0; i < 40; i++)
        {
            await using var server = new MockObsServer();
            await using var fixture = await Fixture.StartAsync(server.Port);
            await fixture.SetAsync(true);
            server.KillConnection();
            await fixture.RecheckAsync();
            fixture.AssertVideo(ProtectionState.Protected, ObsDetailCodes.ProgramSceneVerified);
        }
    }

    /// <summary>Well below the 5 s interval, so the periodic recheck cannot be what passes these tests.</summary>
    private static readonly TimeSpan Prompt = TimeSpan.FromMilliseconds(1500);

    private static async Task Host_DropsProtectedPromptlyOnSceneChangeAndObsExit()
    {
        var server = new MockObsServer();
        await using ObsSetupTests.HostFixture host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, Privacy);
        AssertEqual(ProtectionState.Protected, await host.SetVideoAsync(true), "protected");

        // The camera fades in for three seconds; the status must not wait for the end of it.
        server.TransitionDuration = TimeSpan.FromSeconds(3);
        await server.SwitchSceneAsync("Camera");
        await WaitForVideoAsync(host, ProtectionState.AttentionRequired, "scene change");
        server.TransitionDuration = TimeSpan.Zero;
        AssertEqual("Camera", server.CurrentScene, "never switches back by itself");

        AssertEqual(ProtectionState.Protected, await host.SetVideoAsync(true), "protected again");
        await server.DisposeAsync();
        await WaitForVideoAsync(host, ProtectionState.Unavailable, "OBS exit");
    }

    private static async Task Host_ChangeDuringApplyIsNotMissed()
    {
        await using var server = new MockObsServer();
        await using ObsSetupTests.HostFixture host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, Privacy);
        int sceneReads = 0;
        server.OnRequest = async (socket, request) =>
        {
            await MockObsServer.SendTextAsync(socket, server.Answer(request));
            // Right after the last scene check of the verification, before its result is stored.
            if ((string)request["requestType"]! == "GetCurrentProgramScene" && ++sceneReads == 3)
            {
                await server.SwitchSceneAsync("Camera");
            }
        };
        await host.SetCameraAsync(true);
        AssertTrue(sceneReads >= 3, "changed after the last check");
        await WaitForVideoAsync(host, ProtectionState.AttentionRequired, "change during apply");
    }

    private static async Task Provider_FollowsObsThatIsStartedLater()
    {
        var closed = new MockObsServer();
        int port = closed.Port;
        await closed.DisposeAsync();
        await using var fixture = await Fixture.StartAsync(port);
        fixture.AssertVideo(ProtectionState.Unavailable, ObsDetailCodes.NotReachable);
        AssertTrue(!await fixture.RecheckAsync(), "nothing changed yet");

        await using var server = new MockObsServer(port);
        AssertTrue(await fixture.RecheckAsync(), "OBS was started");
        fixture.AssertVideo(ProtectionState.AttentionRequired, ObsDetailCodes.PrivacySceneInactive);
        AssertEqual("Camera", server.CurrentScene, "a recheck never switches");

        // Once OBS answers, protection that is off is not asked for again.
        int requests = server.Received.Count;
        AssertTrue(!await fixture.RecheckAsync(), "off");
        AssertEqual(requests, server.Received.Count, "no request");

        // A refused command is no lost connection, so its reason stays visible.
        server.CurrentScene = Privacy;
        await fixture.SetAsync(false);
        fixture.AssertVideo(ProtectionState.Unavailable, ObsDetailCodes.PreviousSceneUnknown);
        AssertTrue(!await fixture.RecheckAsync(), "refused");
        fixture.AssertVideo(ProtectionState.Unavailable, ObsDetailCodes.PreviousSceneUnknown);
    }

    private static async Task Host_NoticesObsExitWhileProtectionIsOff()
    {
        var server = new MockObsServer();
        await using ObsSetupTests.HostFixture host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, Privacy);
        AssertEqual(ProtectionState.AttentionRequired, host.Policy.Status.PictureState(), "connected");
        await server.DisposeAsync();
        await WaitForVideoAsync(host, ProtectionState.Unavailable, "OBS exit");
    }

    private static async Task Host_RecoversAfterLongTransitionAndReturn()
    {
        await using var server = new MockObsServer { TransitionDuration = TimeSpan.FromSeconds(2.5) };
        await using ObsSetupTests.HostFixture host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, Privacy);
        AssertEqual(ProtectionState.Unknown, await host.SetVideoAsync(true), "transition still running");
        await WaitForVideoAsync(host, ProtectionState.Protected, "transition finished");

        server.TransitionDuration = TimeSpan.Zero;
        await server.SwitchSceneAsync("Camera");
        await WaitForVideoAsync(host, ProtectionState.AttentionRequired, "left the privacy scene");
        await server.SwitchSceneAsync(Privacy);
        await WaitForVideoAsync(host, ProtectionState.Protected, "returned to the privacy scene");

        // After the user turned protection off, the same scene change must not show it as protected.
        await host.SetVideoAsync(false);
        await server.SwitchSceneAsync(Privacy);
        await Task.Delay(500);
        AssertEqual(ProtectionState.AttentionRequired, host.Policy.Status.PictureState(), "stays off");
    }

    private static async Task Provider_CameraInPrivacySceneIsNeverProtected()
    {
        ObsSceneItem Input(string kind, bool enabled = true) => new("Source", kind, false, enabled);
        ObsSceneItem Nested(string name, bool isGroup = false, bool enabled = true) => new(name, null, isGroup, enabled);
        await using var server = new MockObsServer();
        server.SceneItems["Group"] = [Input("dshow_input")];
        server.SceneItems["Nested"] = [Nested("Group", isGroup: true), Nested("Privacy")];
        server.SceneItems["Overlay"] = [Input("image_source"), Nested("Overlay")];
        await using var fixture = await Fixture.StartAsync(server.Port);
        foreach (var (items, detail) in new (ObsSceneItem[], string)[]
        {
            ([], ObsDetailCodes.ProgramSceneVerified),
            ([Input("text_gdiplus_v3"), Input("image_source"), Input("slideshow_v2")], ObsDetailCodes.ProgramSceneVerified),
            ([Nested("Overlay")], ObsDetailCodes.ProgramSceneVerified),
            ([Input("dshow_input", enabled: false)], ObsDetailCodes.ProgramSceneVerified),
            ([Nested("Nested", enabled: false)], ObsDetailCodes.ProgramSceneVerified),
            ([Input("some_plugin_v2"), Input("image_source")], ObsDetailCodes.PrivacySceneUnverified),
            ([Input("dshow_input"), Input("some_plugin")], ObsDetailCodes.PrivacySceneHasSource),
            ([Nested("Nested")], ObsDetailCodes.PrivacySceneHasSource),
            ([Input("browser_source"), Input("dshow_input")], ObsDetailCodes.PrivacySceneHasSource),
        })
        {
            server.SceneItems[Privacy] = items;
            await fixture.SetAsync(true);
            fixture.AssertChannel(MediaChannel.Camera, Expected(detail), detail);
        }

        // Each channel is judged only by what can show it.
        const string Fine = ObsDetailCodes.ProgramSceneVerified, Bad = ObsDetailCodes.PrivacySceneHasSource;
        foreach (var (kind, camera, screen) in new[]
        {
            ("dshow_input", Bad, Fine), ("decklink-input", Bad, Fine), ("monitor_capture", Fine, Bad), ("window_capture", Fine, Bad),
            ("game_capture", Fine, Bad), ("browser_source", Fine, Bad), ("ffmpeg_source", Fine, Bad), ("vlc_source", Fine, Bad),
            ("some_plugin_v2", ObsDetailCodes.PrivacySceneUnverified, ObsDetailCodes.PrivacySceneUnverified),
        })
        {
            server.SceneItems[Privacy] = [Input(kind)];
            await fixture.SetAsync(true);
            fixture.AssertChannel(MediaChannel.Camera, Expected(camera), camera);
            fixture.AssertChannel(MediaChannel.Screen, Expected(screen), screen);
        }

        await fixture.SetAsync(false);
        fixture.AssertVideo(ProtectionState.AttentionRequired, DisabledByUser);
    }

    private static ProtectionState Expected(string detail) => detail switch
    {
        ObsDetailCodes.ProgramSceneVerified => ProtectionState.Protected,
        ObsDetailCodes.PrivacySceneHasSource => ProtectionState.AttentionRequired,
        _ => ProtectionState.Unknown,
    };

    private static async Task Host_NoticesCameraAddedToPrivacyScene()
    {
        await using var server = new MockObsServer();
        await using ObsSetupTests.HostFixture host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, Privacy);
        AssertEqual(ProtectionState.Protected, await host.SetVideoAsync(true), "protected");

        // Let the recheck caused by our own switch finish, so that only the item event can find the camera.
        await Task.Delay(300);
        var camera = new ObsSceneItem("Cam", "dshow_input", false, true);
        await server.ChangeItemsAsync(Privacy, "SceneItemCreated", camera);
        await WaitForVideoAsync(host, ProtectionState.AttentionRequired, "camera added");
        ObsSaveResult result = await host.Setup.SaveAsync(server.Port, null, Privacy);
        AssertEqual("obs_privacy_scene_has_source:camera", result.ContentProblems.Single(), "warned when saving");

        await server.ChangeItemsAsync(Privacy, "SceneItemEnableStateChanged", camera with { IsEnabled = false });
        await WaitForVideoAsync(host, ProtectionState.Protected, "camera hidden");
        await server.ChangeItemsAsync(Privacy, "SceneItemEnableStateChanged", camera);
        await WaitForVideoAsync(host, ProtectionState.AttentionRequired, "camera shown");
        await server.ChangeItemsAsync(Privacy, "SceneItemRemoved");
        await WaitForVideoAsync(host, ProtectionState.Protected, "camera removed");
    }

    private static ObsSceneItem Source(int id, string name, string kind, bool enabled = true) =>
        new(name, kind, false, enabled, id);

    private static string Visible(MockObsServer server, string scene) =>
        string.Join(',', server.SceneItems[scene].Where(item => item.IsEnabled).Select(item => item.SourceName));

    private static MockObsServer CreateSceneWithSources()
    {
        var server = new MockObsServer();
        server.SceneItems["Camera"] =
        [
            Source(1, "Cam", "dshow_input"),
            Source(2, "Screen", "monitor_capture"),
            Source(3, "Hidden window", "window_capture", enabled: false),
            Source(4, "Logo", "image_source"),
            Source(5, "Mic", "wasapi_input_capture"),
            new ObsSceneItem("Group", null, true, true, 6),
        ];
        // The same number in another container is another item.
        server.SceneItems["Group"] = [Source(1, "Game", "game_capture"), Source(2, "Title", "text_gdiplus_v3")];
        return server;
    }

    private static async Task Hide_HidesVerifiesAndShowsOnlyItsOwnSources()
    {
        await using MockObsServer server = CreateSceneWithSources();
        await using var fixture = await Fixture.StartAsync(server.Port, ObsVideoMethod.HideSources);
        fixture.AssertVideo(ProtectionState.AttentionRequired, ObsDetailCodes.SourceVisible);
        AssertEqual("Cam,Screen,Logo,Mic,Group", Visible(server, "Camera"), "starting hides nothing");

        await fixture.SetAsync(true);
        fixture.AssertVideo(ProtectionState.Protected, ObsDetailCodes.SourcesHidden);
        AssertEqual("Logo,Mic,Group", Visible(server, "Camera"), "camera and screen hidden");
        AssertEqual("Title", Visible(server, "Group"), "capture in a group hidden");
        AssertEqual("Camera", server.CurrentScene, "scene not switched");
        await fixture.SetAsync(true);

        await fixture.SetAsync(false);
        fixture.AssertVideo(ProtectionState.AttentionRequired, DisabledByUser);
        AssertEqual("Cam,Screen,Logo,Mic,Group", Visible(server, "Camera"), "what the user hid stays hidden");
        AssertEqual("Game,Title", Visible(server, "Group"), "group restored");

        // Hidden by the user, or before CueBlind was restarted: never shown.
        server.SceneItems["Camera"] = [Source(1, "Cam", "dshow_input", enabled: false)];
        await fixture.SetAsync(true);
        fixture.AssertVideo(ProtectionState.Protected, ObsDetailCodes.SourcesHidden);
        await fixture.SetAsync(false);
        fixture.AssertChannel(MediaChannel.Camera, ProtectionState.Unavailable, ObsDetailCodes.SourcesLeftHidden);
        fixture.AssertChannel(MediaChannel.Screen, ProtectionState.AttentionRequired, DisabledByUser);
        AssertEqual("", Visible(server, "Camera"), "camera not exposed");
    }

    private static async Task Video_LeavesWhatTheUserExcluded()
    {
        await using MockObsServer server = CreateSceneWithSources();
        server.Inputs["Game"] = ("game_capture", null);
        server.Inputs["Screen"] = ("monitor_capture", null);
        await using ObsSetupTests.HostFixture host = await ObsSetupTests.HostFixture.StartAsync();
        Task<ObsSaveResult> Save(ObsVideoMethod method, params string[] names) => host.Setup.SaveAsync(
            server.Port, MockObsServer.Password, Privacy, videoMethod: method, keepVisible: names);
        void AssertDetail(string detail) => AssertTrue(
            host.Policy.Status.Details.Contains(ObsDetailCodes.For(MediaChannel.Screen, detail)), detail);

        ObsSaveResult saved = await Save(ObsVideoMethod.HideSources, "Game");
        AssertEqual(0, saved.NothingToProtect.Count, "camera and screen to hide");
        AssertEqual(ProtectionState.Protected, await host.SetVideoAsync(true), "protected");
        AssertDetail(ObsDetailCodes.SourcesExcluded);
        AssertEqual("Logo,Mic,Group", Visible(server, "Camera"), "others hidden");
        AssertEqual("Game,Title", Visible(server, "Group"), "excluded source still visible");

        // Added in OBS later: not excluded.
        await Task.Delay(300);
        await server.ChangeItemsAsync(
            "Group", "SceneItemCreated", Source(1, "Game", "game_capture"), Source(3, "New cam", "dshow_input"));
        await WaitForVideoAsync(host, ProtectionState.AttentionRequired, "new camera");
        await host.SetVideoAsync(true);
        AssertEqual("Game", Visible(server, "Group"), "new camera hidden");

        // Excluded while it was hidden: still shown again.
        await Save(ObsVideoMethod.HideSources, "Game", "Cam");
        await host.SetVideoAsync(false);
        AssertEqual("Cam,Screen,Logo,Mic,Group", Visible(server, "Camera"), "restored");
        AssertEqual("Game,New cam", Visible(server, "Group"), "group restored");

        await AssertDetailAsync(
            ObsDetailCodes.NoSourceSelected, () => Save(ObsVideoMethod.HideSources, "Game", "Screen", "Webcam"));
        AssertEqual("Game,Cam", string.Join(',', host.Setup.LoadSettings()!.KeepVisible), "previous choice kept");

        // The privacy scene may show an avatar, but still no camera.
        server.SceneItems[Privacy] = [Source(1, "Game", "game_capture")];
        saved = await Save(ObsVideoMethod.SwitchScene);
        AssertEqual("obs_privacy_scene_has_source:screen", saved.ContentProblems.Single(), "not excluded");
        saved = await Save(ObsVideoMethod.SwitchScene, "Game");
        AssertTrue(saved.ContentProblems.Count == 0, "allowed by the user");
        AssertEqual(ProtectionState.Protected, await host.SetVideoAsync(true), "protected with the avatar");
        AssertDetail(ObsDetailCodes.SourcesExcluded);
        server.SceneItems[Privacy] = [Source(1, "Game", "game_capture"), Source(2, "Cam", "dshow_input")];
        AssertEqual(ProtectionState.AttentionRequired, await host.SetVideoAsync(true), "camera in the privacy scene");
    }

    private static async Task AssertDetailAsync(string detail, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (ObsSetupException ex)
        {
            AssertEqual(detail, ex.Detail, "detail");
            return;
        }

        AssertTrue(false, $"expected {detail}");
    }

    private static async Task Hide_FollowsTheSceneAndKeepsItsRecord()
    {
        await using MockObsServer server = CreateSceneWithSources();
        server.Scenes.Add("Game");
        server.SceneItems["Game"] = [Source(1, "Cam", "dshow_input")];
        await using ObsSetupTests.HostFixture host = await ObsSetupTests.HostFixture.StartAsync();
        ObsSaveResult saved = await host.Setup.SaveAsync(
            server.Port, MockObsServer.Password, "", videoMethod: ObsVideoMethod.HideSources);
        AssertEqual(0, saved.NothingToProtect.Count, "camera and screen to hide");
        AssertEqual(ProtectionState.Protected, await host.SetVideoAsync(true), "protected without a privacy scene");

        await Task.Delay(300);
        await server.SwitchSceneAsync("Game");
        await WaitForVideoAsync(host, ProtectionState.AttentionRequired, "camera of another scene");
        AssertEqual("Cam", Visible(server, "Game"), "a recheck never hides anything");
        AssertEqual(ProtectionState.Protected, await host.SetVideoAsync(true), "protected again");
        await server.ChangeItemsAsync("Game", "SceneItemEnableStateChanged", Source(1, "Cam", "dshow_input"));
        await WaitForVideoAsync(host, ProtectionState.AttentionRequired, "camera shown by the user");
        await host.SetVideoAsync(true);

        // Both scenes are restored. A removed scene and a reused number are left alone.
        server.SceneItems["Camera"] = [Source(1, "Other", "dshow_input", enabled: false), .. server.SceneItems["Camera"][1..]];
        server.RemovedScenes.Add("Group");
        await host.SetVideoAsync(false);
        AssertEqual("Cam", Visible(server, "Game"), "current scene restored");
        AssertEqual("Screen,Logo,Mic,Group", Visible(server, "Camera"), "earlier scene restored, other source not shown");
        AssertEqual("Title", Visible(server, "Group"), "missing group skipped");
    }

    private static async Task Hide_UncertainOrIgnoredIsNeverProtected()
    {
        await using MockObsServer server = CreateSceneWithSources();
        await using var fixture = await Fixture.StartAsync(server.Port, ObsVideoMethod.HideSources);
        server.StudioMode = true;
        await fixture.SetAsync(true);
        fixture.AssertVideo(ProtectionState.Unknown, ObsDetailCodes.StudioModeUnsupported);
        server.StudioMode = false;
        server.TransitionOverride = "Stinger";
        await fixture.SetAsync(true);
        fixture.AssertVideo(ProtectionState.Unknown, ObsDetailCodes.TransitionOverrideUnsupported);
        server.TransitionOverride = null;

        // OBS says yes but does nothing.
        await fixture.SetAsync(false);
        server.OnRequest = (socket, request) => MockObsServer.SendTextAsync(
            socket,
            (string)request["requestType"]! == "SetSceneItemEnabled"
                ? MockObsServer.Response(request, true, 100)
                : server.Answer(request));
        await fixture.SetAsync(true);
        fixture.AssertVideo(ProtectionState.AttentionRequired, ObsDetailCodes.SourceVisible);

        fixture.WriteSettings($$"""{"port":{{server.Port}},"privacyScene":""}""");
        await fixture.RestartConnectionAsync(server);
        fixture.AssertVideo(ProtectionState.Unavailable, ObsDetailCodes.SettingsInvalid);
        foreach (string invalid in new[] { "\"videoMethod\":7", "\"keepVisible\":null", "\"keepVisible\":[null]", "\"keepAudible\":[\"\"]" })
        {
            fixture.WriteSettings($$"""{"port":{{server.Port}},"privacyScene":"Privacy",{{invalid}}}""");
            await fixture.RestartConnectionAsync(server);
            fixture.AssertVideo(ProtectionState.Unavailable, ObsDetailCodes.SettingsInvalid);
        }
    }

    private static async Task WaitForVideoAsync(ObsSetupTests.HostFixture host, ProtectionState expected, string context)
    {
        var elapsed = Stopwatch.StartNew();
        while (host.Policy.Status.PictureState() != expected)
        {
            AssertTrue(elapsed.Elapsed < Prompt, $"{context}: still {host.Policy.Status.PictureState()}");
            await Task.Delay(10);
        }
    }

    private static async Task Provider_ReconnectsAfterObsRestart()
    {
        var first = new MockObsServer();
        await using var fixture = await Fixture.StartAsync(first.Port);
        await fixture.SetAsync(true);
        await first.DisposeAsync();

        await using var second = new MockObsServer(first.Port);
        await fixture.SetAsync(true);
        fixture.AssertVideo(ProtectionState.Protected, ObsDetailCodes.ProgramSceneVerified);
        AssertEqual(Privacy, second.CurrentScene, "new OBS process switched");
    }

    private static async Task Provider_SetupProblemsAreReportedWithoutQuarantine()
    {
        await using (var server = new MockObsServer())
        await using (var fixture = await Fixture.StartAsync(server.Port))
        {
            fixture.Credentials.Password = null;
            await fixture.RestartConnectionAsync(server);
            await fixture.SetAsync(true);
            fixture.AssertVideo(ProtectionState.Unavailable, ObsDetailCodes.PasswordMissing);

            fixture.Credentials.Password = "wrong";
            await fixture.SetAsync(true);
            fixture.AssertVideo(ProtectionState.Unavailable, ObsDetailCodes.AuthenticationFailed);

            fixture.WriteSettings("""{"port":70000,"privacyScene":"Privacy"}""");
            await fixture.SetAsync(true);
            fixture.AssertVideo(ProtectionState.Unavailable, ObsDetailCodes.SettingsInvalid);

            fixture.WriteSettings(Fixture.Settings(server.Port, "Missing"));
            fixture.Credentials.Password = MockObsServer.Password;
            await fixture.SetAsync(true);
            fixture.AssertVideo(ProtectionState.Unavailable, ObsDetailCodes.SceneNotFound);
            AssertEqual("Camera", server.CurrentScene, "no scene switched by failures");
        }

        int closedPort;
        await using (var server = new MockObsServer())
        {
            closedPort = server.Port;
        }

        await using var offline = await Fixture.StartAsync(closedPort);
        offline.AssertVideo(ProtectionState.Unavailable, ObsDetailCodes.NotReachable);
        await offline.SetAsync(true);
        offline.AssertVideo(ProtectionState.Unavailable, ObsDetailCodes.NotReachable);

        // Starting OBS and trying again is enough; the channel was never blocked.
        await using var started = new MockObsServer(closedPort);
        await offline.SetAsync(true);
        offline.AssertVideo(ProtectionState.Protected, ObsDetailCodes.ProgramSceneVerified);
    }

    private static async Task Provider_SilentObsStaysWithinTimeLimits()
    {
        await using var server = new MockObsServer();
        await using var fixture = await Fixture.StartAsync(server.Port);
        server.OnRequest = (_, _) => Task.CompletedTask;
        var elapsed = Stopwatch.StartNew();
        await fixture.SetAsync(true);
        AssertTrue(elapsed.Elapsed < TimeSpan.FromSeconds(2.5), "bounded");
        fixture.AssertVideo(ProtectionState.Unavailable, ObsDetailCodes.TimedOut);

        server.OnRequest = null;
        await fixture.SetAsync(true);
        fixture.AssertVideo(ProtectionState.Protected, ObsDetailCodes.ProgramSceneVerified);
    }

    private static async Task Provider_NeverGuessesSceneOrTarget()
    {
        await using var server = new MockObsServer { CurrentScene = Privacy };
        await using var fixture = await Fixture.StartAsync(server.Port);
        await fixture.SetAsync(false);
        fixture.AssertVideo(ProtectionState.Unavailable, ObsDetailCodes.PreviousSceneUnknown);
        AssertEqual(Privacy, server.CurrentScene, "privacy scene kept");

        server.CurrentScene = "Camera";
        await fixture.Coordinator.ApplyAsync(
            MediaChannel.Camera,
            ProtectionTarget.Create("other", "zoom", "camera", MediaChannel.Camera),
            enableProtection: true);
        fixture.AssertVideo(ProtectionState.Unavailable, ObsDetailCodes.TargetUnsupported);
        AssertEqual("Camera", server.CurrentScene, "unsupported target ignored");
    }

    private static async Task Provider_StoppingKeepsPrivacyScene()
    {
        await using var server = new MockObsServer();
        await using var fixture = await Fixture.StartAsync(server.Port);
        await fixture.SetAsync(true);
        await fixture.Coordinator.StopAsync();
        AssertEqual(Privacy, server.CurrentScene, "camera not exposed by stopping");
        fixture.AssertVideo(ProtectionState.Unavailable, ProtectionProviderDetailCodes.Stopped);
    }

    private static Task CredentialStore_RoundTripsInWindows()
    {
        // Uses its own entry, never the product entry, and always removes it.
        var store = new WindowsObsCredentialStore("CueBlind.Tests/" + Guid.NewGuid().ToString("N"));
        try
        {
            AssertTrue(store.ReadPassword() is null, "missing entry");
            store.DeletePassword();
            store.SavePassword("first");
            store.SavePassword("비밀 \"test\" 😀");
            AssertEqual("비밀 \"test\" 😀", store.ReadPassword(), "round trip and overwrite");
        }
        finally
        {
            store.DeletePassword();
        }

        AssertTrue(store.ReadPassword() is null, "deleted");
        return Task.CompletedTask;
    }

    private static Task Settings_AreStrict()
    {
        using var workspace = new Workspace();
        string path = Path.Combine(workspace.Root, "obs.json");
        var store = new ObsSettingsStore(path);
        AssertEqual(ObsSettingsStatus.Missing, store.TryLoad(out _), "missing");
        File.WriteAllText(path, Fixture.Settings(4455, "보호 장면"));
        AssertEqual(ObsSettingsStatus.Loaded, store.TryLoad(out ObsSettings? settings), "loaded");
        AssertEqual("보호 장면", settings!.PrivacyScene, "scene");
        AssertTrue(!settings.MuteMicrophones, "older settings never turn on audio protection");

        foreach (string invalid in new[]
        {
            "", "null", "[]", """{"port":4455}""", """{"port":0,"privacyScene":"a"}""",
            """{"port":4455,"privacyScene":"\ud800"}""",
            """{"port":4455,"privacyScene":""}""", """{"port":4455,"privacyScene":null}""",
            """{"port":4455,"privacyScene":"a","password":"b"}""",
            """{"port":4455,"port":4456,"privacyScene":"a"}""",
            """{"port":4455,"privacyScene":"a","host":"example.com"}""",
            """{"port":4455,"privacyScene":"a","muteMicrophones":"yes"}""",
            Fixture.Settings(4455, new string('a', 70000)),
        })
        {
            File.WriteAllText(path, invalid);
            AssertEqual(ObsSettingsStatus.Invalid, store.TryLoad(out _), invalid.Length > 80 ? "too large" : invalid);
        }

        return Task.CompletedTask;
    }

    private static async Task Host_UsesProviderOnlyWhenConfigured()
    {
        await using var server = new MockObsServer();
        using var workspace = new Workspace();
        string log = Path.Combine(workspace.Root, "agent.log");
        foreach (bool configured in new[] { false, true })
        {
            if (configured)
            {
                File.WriteAllText(Path.Combine(workspace.Root, "obs.json"), Fixture.Settings(server.Port, Privacy));
            }

            string pipeName = "CueBlind.Obs.HostTest." + Guid.NewGuid().ToString("N");
            AgentHostRuntime runtime = AgentHostRuntime.Create(
                AgentRuntimeOptions.Create(Path.Combine(workspace.Root, "settings.json"), log),
                services =>
                {
                    services.AddSingleton<IObsCredentialStore>(new FakeCredentials());
                    services.AddObsProtection();
                    services.AddSingleton(provider => new NamedPipeAgentServer(
                        provider.GetRequiredService<IPolicyExecutionService>(),
                        provider.GetRequiredService<ISafeAgentLogger>(),
                        provider.GetRequiredService<ProtectionProviderCoordinator>(),
                        pipeName));
                });
            try
            {
                await runtime.StartAsync();
                IPolicyExecutionService policy = runtime.Services.GetRequiredService<IPolicyExecutionService>();
                string expected = configured
                    ? ObsDetailCodes.For(MediaChannel.Camera, ObsDetailCodes.PrivacySceneInactive)
                    : ProtectionProviderDetailCodes.NotConfigured(MediaChannel.Camera);
                AssertTrue(policy.Status.Details.Contains(expected), $"configured={configured}: {expected}");
                AssertEqual(0, policy.Policy.Allowlist.Targets.Count, "no target registered automatically");
            }
            finally
            {
                await runtime.StopAsync();
            }
        }

        string text = File.ReadAllText(log);
        AssertTrue(!text.Contains("agent.host.stop_failed", StringComparison.Ordinal), "clean stop");
        AssertTrue(!text.Contains("dispose_failed", StringComparison.Ordinal), "clean dispose");
        AssertTrue(
            !text.Contains(MockObsServer.Password, StringComparison.Ordinal)
                && !text.Contains(Privacy, StringComparison.Ordinal),
            "no password or scene name in the log");
        AssertEqual("Camera", server.CurrentScene, "starting the agent never switches");
    }

    private static Task Presenter_ExplainsEveryObsDetail()
    {
        foreach (var field in typeof(ObsDetailCodes).GetFields())
        {
            string code = (string)field.GetRawConstantValue()!;
            AssertTrue(
                new[] { MediaChannel.Audio, MediaChannel.Camera }.Any(channel => ProtectionStatusPresenter
                    .DescribeChannel(ProtectionState.Unknown, [code], channel).Note is not null),
                $"{code} explained");
        }

        // Both channels report into one list.
        string inactive = ObsDetailCodes.For(MediaChannel.Camera, ObsDetailCodes.PrivacySceneInactive);
        string[] details =
            [ObsDetailCodes.MicrophonesMuted, ObsDetailCodes.For(MediaChannel.Screen, ObsDetailCodes.SourceVisible), inactive];
        AssertEqual(
            ProtectionStatusPresenter.DescribeObsDetail(inactive),
            ProtectionStatusPresenter.DescribeChannel(ProtectionState.AttentionRequired, details, MediaChannel.Camera).Note,
            "the camera shows its own detail");
        AssertEqual(
            new ChannelStatus("오디오", ProtectionStatusPresenter.DescribeState(ProtectionState.Protected), null, OverlayTone.Protected),
            ProtectionStatusPresenter.DescribeChannel(
                ProtectionState.Protected, [ObsDetailCodes.TimedOut, ObsDetailCodes.ProgramSceneVerified], MediaChannel.Audio),
            "a problem of the video channel is not shown for protected audio");

        return Task.CompletedTask;
    }

    private static bool IsSwitch(JsonObject request) =>
        (string)request["requestType"]! == "SetCurrentProgramScene";

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly Workspace _workspace = new();
        private readonly CompositeProtectionStatusProvider _status = new();

        private Fixture(int port, ObsVideoMethod method)
        {
            AssertTrue(
                new ObsSettingsStore(SettingsPath).TrySave(
                    new ObsSettings { Port = port, PrivacyScene = Privacy, VideoMethod = method }),
                "settings written");
            var restore = new ObsRestoreStore(Path.Combine(_workspace.Root, "obs-restore.json"));
            Coordinator = new ProtectionProviderCoordinator(
                Targets.Select(target => new ObsVideoProtectionProvider(
                    target.Channel, new ObsSettingsStore(SettingsPath), Credentials, restore)),
                _status,
                new NullLogger());
        }

        public FakeCredentials Credentials { get; } = new();

        public ProtectionProviderCoordinator Coordinator { get; }

        private string SettingsPath => Path.Combine(_workspace.Root, "obs.json");

        public static async Task<Fixture> StartAsync(int port, ObsVideoMethod method = ObsVideoMethod.SwitchScene)
        {
            var fixture = new Fixture(port, method);
            await fixture.Coordinator.StartAsync();
            return fixture;
        }

        public static string Settings(int port, string scene) =>
            new JsonObject { ["port"] = port, ["privacyScene"] = scene }.ToJsonString();

        public void WriteSettings(string json) => File.WriteAllText(SettingsPath, json);

        /// <param name="only">Null changes camera and screen, as the shortcut does.</param>
        public Task SetAsync(bool enabled, MediaChannel? only = null) =>
            Task.WhenAll(Targets.Where(target => only is null || target.Channel == only).Select(target => Coordinator.ApplyAsync(target.Channel, target, enabled).AsTask()));

        /// <summary>Whether something changed, which is the same for both here.</summary>
        public async Task<bool> RecheckAsync()
        {
            bool camera = await Coordinator.RecheckChannelAsync(MediaChannel.Camera);
            AssertEqual(camera, await Coordinator.RecheckChannelAsync(MediaChannel.Screen), "camera and screen");
            return camera;
        }

        public async Task RestartConnectionAsync(MockObsServer server)
        {
            server.KillConnection();
            await Coordinator.RefreshPictureAsync();
        }

        public void AssertVideo(ProtectionState state, string detail)
        {
            AssertChannel(MediaChannel.Camera, state, detail);
            AssertChannel(MediaChannel.Screen, state, detail);
        }

        public void AssertReported(string detail) => AssertTrue(_status.GetStatus().Details.Contains(detail), detail);

        /// <param name="detail">Without the channel, which only some details carry.</param>
        public void AssertChannel(MediaChannel channel, ProtectionState state, string detail)
        {
            ProtectionStatus status = _status.GetStatus();
            string[] accepted =
            [
                detail, ObsDetailCodes.For(channel, detail), $"{ProtectionProviderDetailCodes.GetName(channel)}_{detail}",
            ];
            AssertTrue(
                status[channel].State == state && status.Details.Any(accepted.Contains),
                $"{channel}: expected {state}/{detail}, got {status[channel].State}/{string.Join(',', status.Details)}");
        }

        public async ValueTask DisposeAsync()
        {
            await Coordinator.DisposeAsync();
            _workspace.Dispose();
        }
    }

    internal sealed class NullLogger : ISafeAgentLogger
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

    private sealed class Workspace : IDisposable
    {
        public Workspace()
        {
            Root = Path.Combine(Path.GetTempPath(), "CueBlind-Obs-Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
