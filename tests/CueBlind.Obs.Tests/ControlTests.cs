using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using CueBlind.Agent.Logging;
using CueBlind.Agent.Modules.Obs;
using CueBlind.Agent.Providers;
using CueBlind.Agent.Services;
using CueBlind.Agent.Settings;
using CueBlind.Agent.UI;
using CueBlind.Contracts.Ipc;
using CueBlind.Contracts.Policy;
using CueBlind.Contracts.Protection;
using Microsoft.Extensions.DependencyInjection;
using static CueBlind.Obs.Tests.Program;

namespace CueBlind.Obs.Tests;

/// <summary>The shortcut, automatic protection and their settings, with the real providers and a mock OBS.</summary>
internal static class ControlTests
{
    private static readonly TimeSpan ReleaseDelay = TimeSpan.FromMilliseconds(250);

    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return (nameof(Toggle_TurnsEverythingOnAndOff), Toggle_TurnsEverythingOnAndOff);
        yield return (nameof(Automatic_ProtectsAndReleasesAfterLeaving), Automatic_ProtectsAndReleasesAfterLeaving);
        yield return (nameof(Automatic_IsOnUnlessTheUserTurnsItOff), Automatic_IsOnUnlessTheUserTurnsItOff);
        yield return (nameof(Automatic_FollowsWhatStartsLater), Automatic_FollowsWhatStartsLater);
        yield return (nameof(Automatic_RemindsOnceWhenItIsOff), Automatic_RemindsOnceWhenItIsOff);
        yield return (nameof(TurnOff_NeverTurnsALostProtectionOnFirst), TurnOff_NeverTurnsALostProtectionOnFirst);
        yield return (nameof(Automatic_NeverOverridesTheUser), Automatic_NeverOverridesTheUser);
        yield return (nameof(User_WinsWhileProtectionIsStillApplied), User_WinsWhileProtectionIsStillApplied);
        yield return (nameof(Automatic_ProtectsTheNextSite), Automatic_ProtectsTheNextSite);
        yield return (nameof(Automatic_EndsWhileAGameHidesChrome), Automatic_EndsWhileAGameHidesChrome);
        yield return (nameof(BrowserCover_NeedsAWindowThatHidesAll), BrowserCover_NeedsAWindowThatHidesAll);
        yield return (nameof(Browsers_AreFoundAndSuggested), Browsers_AreFoundAndSuggested);
        yield return (nameof(BrowserConnections_RememberWhatTheExtensionTold), BrowserConnections_RememberWhatTheExtensionTold);
        yield return (nameof(BrowserRows_NameTheOneThingLeftToDo), BrowserRows_NameTheOneThingLeftToDo);
        yield return (nameof(Automatic_EndsWhenTheReportsStop), Automatic_EndsWhenTheReportsStop);
        yield return (nameof(Automatic_IsRememberedAfterARestart), Automatic_IsRememberedAfterARestart);
        yield return (nameof(Automatic_ReleaseWaitsForObs), Automatic_ReleaseWaitsForObs);
        yield return (nameof(Preferences_AreStrictAndPersist), Preferences_AreStrictAndPersist);
        yield return (nameof(Hotkey_AllowsAtMostTwoKeys), Hotkey_AllowsAtMostTwoKeys);
        yield return (nameof(ControlSettings_SaveOnlyWhatWorks), ControlSettings_SaveOnlyWhatWorks);
        yield return (nameof(Overlay_StaysInTheChosenPart), Overlay_StaysInTheChosenPart);
        yield return (nameof(Overlay_ChecksOnlyWhenEveryLineIsProtected), Overlay_ChecksOnlyWhenEveryLineIsProtected);
        yield return (nameof(Hotkey_IsRegisteredInWindows), Hotkey_IsRegisteredInWindows);
    }

    internal static SensitiveContextDetection Page(bool sensitive, string origin = "https://example.com") =>
        SensitiveContextDetection.Create(origin, new SensitiveContextSignals(false, sensitive, false));

    private static async Task Toggle_TurnsEverythingOnAndOff()
    {
        await using var server = new MockObsServer();
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        using ProtectionControl control = Create(host, new AgentPreferences());
        var notices = new List<ProtectionNotice>();
        control.Notified += notices.Add;

        await control.ToggleAsync();
        AssertEqual(0, notices.Single().Channels.Count, "nothing is set up");
        AssertTrue(ProtectionStatusPresenter.DescribeNotice(notices[0]).Single().Text.Contains("OBS 설정"), "setup explained");

        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy", muteMicrophones: true);
        notices.Clear();
        await control.ToggleAsync();
        AssertEqual(ProtectionState.Protected, host.Policy.Status.Overall, "both channels on");
        AssertEqual(2, notices.Count, "progress and result");
        AssertTrue(notices[0].Status is null, "nothing is claimed before the result");
        AssertEqual(
            "카메라 보호 중 (확인됨) Protected, 화면 보호 중 (확인됨) Protected, 오디오 보호 중 (확인됨) Protected",
            Describe(notices[1]),
            "result");

        // Partly lost: the shortcut protects again instead of turning the rest off.
        server.CurrentScene = "Camera";
        await host.Services.GetRequiredService<ProtectionProviderCoordinator>().RefreshPictureAsync();
        host.Policy.RefreshStatus();
        await control.ToggleAsync();
        AssertEqual(ProtectionState.Protected, host.Policy.Status.Overall, "protected again");

        await control.ToggleAsync();
        AssertEqual("Camera", server.CurrentScene, "scene restored");
        AssertEqual(false, server.Inputs["Mic"].Muted, "microphone restored");
        AssertEqual(
            "카메라 꺼짐 Neutral, 화면 꺼짐 Neutral, 오디오 꺼짐 Neutral",
            Describe(notices[^1]),
            "off");
    }

    internal static string Describe(ProtectionNotice notice) => string.Join(
        ", ",
        ProtectionStatusPresenter.DescribeNotice(notice).Select(line => $"{line.Name} {line.Text} {line.Tone}"));

    private static async Task Automatic_ProtectsAndReleasesAfterLeaving()
    {
        foreach (ObsVideoMethod method in Enum.GetValues<ObsVideoMethod>())
        {
            await using var server = new MockObsServer();
            server.SceneItems["Camera"] = [new ObsSceneItem("Cam", "dshow_input", false, true, 1)];
            await using var host = await ObsSetupTests.HostFixture.StartAsync();
            await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy", true, method);
            using ProtectionControl control = Create(host, new AgentPreferences { AutoProtectAudio = false });

            await control.HandleDetectionAsync(Page(sensitive: true));
            AssertEqual(ProtectionState.Protected, host.Policy.Status.PictureState(), $"{method}: protected");
            AssertEqual(false, server.Inputs["Mic"].Muted, "audio was not allowed");
            bool switches = method == ObsVideoMethod.SwitchScene;
            AssertEqual(switches ? "Privacy" : "Camera", server.CurrentScene, $"{method}: scene");
            AssertEqual(switches, server.SceneItems["Camera"][0].IsEnabled, $"{method}: source");

            // The next step of the login follows before the delay ends.
            await control.HandleDetectionAsync(Page(sensitive: false));
            await control.HandleDetectionAsync(Page(sensitive: true));
            await Task.Delay(ReleaseDelay * 2);
            AssertEqual(ProtectionState.Protected, host.Policy.Status.PictureState(), $"{method}: kept between steps");

            await control.HandleDetectionAsync(Page(sensitive: false));
            AssertEqual(ProtectionState.Protected, host.Policy.Status.PictureState(), $"{method}: not released at once");
            await WaitAsync(() => !host.Policy.Policy.IsPictureEnabled() && server.CurrentScene == "Camera"
                && server.SceneItems["Camera"][0].IsEnabled, $"{method}: released");
        }
    }

    private static async Task Automatic_IsOnUnlessTheUserTurnsItOff()
    {
        await using var server = new MockObsServer();
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy", muteMicrophones: true);
        using (ProtectionControl off = Create(host, new AgentPreferences { AutoProtectCamera = false, AutoProtectScreen = false, AutoProtectAudio = false }))
        {
            await off.HandleDetectionAsync(Page(sensitive: true));
            AssertEqual("Camera", server.CurrentScene, "scene untouched");
            AssertEqual(false, server.Inputs["Mic"].Muted, "microphone untouched");
        }

        using (ProtectionControl standard = Create(host, new AgentPreferences()))
        {
            await standard.HandleDetectionAsync(Page(sensitive: true));
            AssertEqual("Privacy", server.CurrentScene, "video without any setting");
            AssertEqual(true, server.Inputs["Mic"].Muted, "audio without any setting");
            await standard.HandleDetectionAsync(Page(sensitive: false));
            await WaitAsync(() => server.CurrentScene == "Camera" && server.Inputs["Mic"].Muted == false, "released");
        }

        // Without automatic release the protection stays until the user ends it.
        using ProtectionControl keeping = Create(
            host, new AgentPreferences { AutoProtectAudio = false, AutoRelease = false });
        await keeping.HandleDetectionAsync(Page(sensitive: true));
        await keeping.HandleDetectionAsync(Page(sensitive: false));
        await Task.Delay(ReleaseDelay * 2);
        AssertEqual("Privacy", server.CurrentScene, "kept");
    }

    private static async Task Automatic_FollowsWhatStartsLater()
    {
        // Closed and opened again below, like OBS.
        var server = new MockObsServer();
        int port = server.Port;
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy");
        var coordinator = host.Services.GetRequiredService<ProtectionProviderCoordinator>();
        async Task RefreshAsync()
        {
            await coordinator.RefreshPictureAsync();
            host.Policy.RefreshStatus();
        }

        bool isRunning = false;
        var store = new PreferencesStore(Path.Combine(host.Root, "later.json"));
        using ProtectionControl control = Create(host, store, () => isRunning);
        var notices = new List<ProtectionNotice>();
        control.Notified += notices.Add;

        // OBS is closed: nothing to protect and nothing to tell the user.
        await server.DisposeAsync();
        await RefreshAsync();
        AssertEqual(ProtectionState.Unavailable, host.Policy.Status.PictureState(), "OBS cannot be reached");
        await control.HandleDetectionAsync(Page(sensitive: true));
        AssertTrue(notices.Count == 0 && !host.Policy.Policy.IsPictureEnabled(), "quiet while OBS is closed");

        // OBS runs, but CueBlind cannot reach it: told once, not with every report.
        isRunning = true;
        await control.HandleDetectionAsync(Page(sensitive: true));
        AssertTrue(notices[^1].Status is { Camera.State: not ProtectionState.Protected, Screen.State: not ProtectionState.Protected }, "failure shown");
        int shown = notices.Count;
        await control.HandleDetectionAsync(Page(sensitive: true));
        AssertEqual(shown, notices.Count, "not again");

        await using var restarted = new MockObsServer(port);
        await control.HandleDetectionAsync(Page(sensitive: true));
        AssertEqual("Privacy", restarted.CurrentScene, "protected with the next report");
        AssertEqual(ProtectionState.Protected, notices[^1].Status!.PictureState(), "shown");

        // What the user changes in OBS meanwhile stays.
        shown = notices.Count;
        restarted.CurrentScene = "Camera";
        await RefreshAsync();
        await control.HandleDetectionAsync(Page(sensitive: true));
        AssertEqual("Camera", restarted.CurrentScene, "not taken back");
        AssertEqual(shown, notices.Count, "quiet");
        await control.HandleDetectionAsync(Page(sensitive: false));
        await WaitAsync(() => !host.Policy.Policy.IsPictureEnabled(), "released");

        // Automatic protection is turned on while the page is open.
        AssertTrue(store.TrySave(new AgentPreferences { AutoProtectCamera = false, AutoProtectScreen = false, AutoProtectAudio = false }), "off");
        await RefreshAsync();
        await control.HandleDetectionAsync(Page(sensitive: true));
        AssertEqual("Camera", restarted.CurrentScene, "off");
        AssertTrue(store.TrySave(new AgentPreferences()), "on");
        await control.HandleDetectionAsync(Page(sensitive: true));
        AssertEqual("Privacy", restarted.CurrentScene, "on at once");
    }

    private static async Task Automatic_RemindsOnceWhenItIsOff()
    {
        // Closed below to check what happens without OBS.
        var server = new MockObsServer();
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        var preferences = new AgentPreferences
        {
            Hotkey = new Hotkey(ModifierKeys.None, Key.F8), AutoProtectCamera = false, AutoProtectScreen = false, AutoProtectAudio = false,
        };
        using ProtectionControl control = Create(host, preferences);
        var notices = new List<ProtectionNotice>();
        control.Notified += notices.Add;
        var coordinator = host.Services.GetRequiredService<ProtectionProviderCoordinator>();
        async Task VisitAsync()
        {
            await coordinator.RefreshPictureAsync();
            host.Policy.RefreshStatus();
            await control.HandleDetectionAsync(Page(sensitive: true));
        }

        async Task LeaveAsync()
        {
            await control.HandleDetectionAsync(Page(sensitive: false));
            await Task.Delay(ReleaseDelay * 2);
        }

        await VisitAsync();
        AssertEqual(0, notices.Count, "nothing is set up");
        await LeaveAsync();

        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy");
        await VisitAsync();
        AssertTrue(notices.Single().IsReminder, "reminded");
        AssertEqual("Camera", server.CurrentScene, "nothing changed");
        string text = string.Join(' ', ProtectionStatusPresenter.DescribeNotice(notices[0], preferences.Hotkey).Select(line => line.Text));
        AssertTrue(text.Contains("꺼져 있습니다", StringComparison.Ordinal) && text.Contains("F8", StringComparison.Ordinal), text);
        text = string.Join(' ', ProtectionStatusPresenter.DescribeNotice(notices[0]).Select(line => line.Text));
        AssertTrue(text.Contains("아이콘", StringComparison.Ordinal), text);

        // The next step of the same login, then a new visit.
        await control.HandleDetectionAsync(Page(sensitive: false));
        await VisitAsync();
        AssertEqual(1, notices.Count, "once for each visit");
        await LeaveAsync();
        await VisitAsync();
        AssertEqual(2, notices.Count, "next visit");
        await LeaveAsync();

        await control.ToggleAsync();
        notices.Clear();
        await VisitAsync();
        AssertEqual(0, notices.Count, "protection is on");
        await LeaveAsync();
        await control.ToggleAsync();
        notices.Clear();
        await server.DisposeAsync();
        await VisitAsync();
        AssertEqual(0, notices.Count, "OBS is not running");
    }

    private static async Task TurnOff_NeverTurnsALostProtectionOnFirst()
    {
        await using var server = new MockObsServer();
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy", muteMicrophones: true);
        using ProtectionControl control = Create(host, new AgentPreferences());
        AssertTrue(!control.IsAnyEnabled, "nothing to turn off");
        await control.ToggleAsync();
        AssertTrue(control.IsAnyEnabled && !control.TogglesOn, "on");

        server.CurrentScene = "Camera";
        await host.Services.GetRequiredService<ProtectionProviderCoordinator>().RefreshPictureAsync();
        host.Policy.RefreshStatus();
        AssertTrue(control.IsAnyEnabled && control.TogglesOn, "partly lost");
        int before = server.Received.Count;
        await control.TurnOffAsync();
        AssertTrue(!control.IsAnyEnabled, "off");
        AssertEqual("Camera", server.CurrentScene, "scene of the user kept");
        AssertEqual(false, server.Inputs["Mic"].Muted, "microphone restored");
        AssertTrue(
            !server.Received.Skip(before).Any(request => request.ToJsonString().Contains("\"Privacy\"", StringComparison.Ordinal)
                && request.ToJsonString().Contains("SetCurrentProgramScene", StringComparison.Ordinal)),
            "never switched to the privacy scene");
    }

    private static async Task User_WinsWhileProtectionIsStillApplied()
    {
        await using var server = new MockObsServer { TransitionDuration = TimeSpan.FromMilliseconds(400) };
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy");
        using ProtectionControl control = Create(host, new AgentPreferences());

        Task protecting = control.HandleDetectionAsync(Page(sensitive: true));
        await WaitAsync(() => server.CurrentScene == "Privacy", "switching");
        ProtectionStatus status = await control.SetPictureAsync(host.Policy.Policy, enabled: false);
        await protecting;
        AssertTrue(!host.Policy.Policy.IsPictureEnabled(), "off as chosen");
        AssertEqual("Camera", server.CurrentScene, "the scene follows the choice");
        AssertTrue(status.PictureState() != ProtectionState.Protected, "never shown as protected");
        AssertEqual(ProtectionState.AttentionRequired, host.Policy.Status.PictureState(), "off");
    }

    private static async Task Automatic_ProtectsTheNextSite()
    {
        const string Other = "https://other.example";
        await using var server = new MockObsServer();
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy");
        using ProtectionControl control = Create(host, new AgentPreferences());

        // Turned off on one site, for example on the other monitor. It stays off there, but not on the next site.
        await control.HandleDetectionAsync(Page(sensitive: true));
        await control.SetPictureAsync(host.Policy.Policy, enabled: false);
        await control.HandleDetectionAsync(Page(sensitive: true));
        AssertEqual("Camera", server.CurrentScene, "the user's choice");
        await control.HandleDetectionAsync(Page(sensitive: true, Other));
        AssertEqual("Privacy", server.CurrentScene, "next site");

        // Leaving one of them keeps the other one protected, and leaving both releases.
        await control.HandleDetectionAsync(Page(sensitive: false));
        await Task.Delay(ReleaseDelay * 2);
        AssertEqual("Privacy", server.CurrentScene, "one is still open");
        var notices = new List<ProtectionNotice>();
        control.Notified += notices.Add;
        await control.HandleDetectionAsync(Page(sensitive: false, Other));
        await WaitAsync(() => server.CurrentScene == "Camera" && notices.Count == 2, "released");
        AssertTrue(notices.All(notice => notice.IsRelease) && notices[1].Status is not null, "shown where the page was");

        // Something that was never open cannot release anything.
        await control.HandleDetectionAsync(Page(sensitive: true));
        await control.HandleDetectionAsync(Page(sensitive: false, Other));
        await Task.Delay(ReleaseDelay * 2);
        AssertEqual("Privacy", server.CurrentScene, "kept");
    }

    private static async Task Automatic_EndsWhileAGameHidesChrome()
    {
        await using var server = new MockObsServer();
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy");
        var store = new PreferencesStore(Path.Combine(host.Root, "covered.json"));
        bool covered = false;
        using ProtectionControl control = Create(host, store, () => true, isBrowserCovered: () => Volatile.Read(ref covered));
        var notices = new List<ProtectionNotice>();
        control.Notified += notices.Add;

        await control.HandleDetectionAsync(Page(sensitive: true));
        AssertEqual("Privacy", server.CurrentScene, "protected");
        notices.Clear();
        Volatile.Write(ref covered, true);
        await WaitAsync(() => server.CurrentScene == "Camera" && notices.Count == 2, "released behind the game");
        AssertTrue(notices.All(notice => notice.IsRelease), "told as leaving the page");

        // Chrome still reports the page.
        await control.HandleDetectionAsync(Page(sensitive: true));
        AssertEqual("Camera", server.CurrentScene, "stays off behind the game");
        Volatile.Write(ref covered, false);
        await WaitAsync(() => server.CurrentScene == "Privacy", "protected again without a new report");

        // Turned off on the page: visible again is a new visit.
        await control.SetPictureAsync(host.Policy.Policy, enabled: false);
        Volatile.Write(ref covered, true);
        await Task.Delay(ReleaseDelay * 4 + TimeSpan.FromMilliseconds(300));
        AssertEqual("Camera", server.CurrentScene, "still off");
        Volatile.Write(ref covered, false);
        await WaitAsync(() => server.CurrentScene == "Privacy", "protected on the next visit");

        // The user's own protection never ends by itself.
        await control.SetPictureAsync(host.Policy.Policy, enabled: true);
        Volatile.Write(ref covered, true);
        await Task.Delay(ReleaseDelay * 4 + TimeSpan.FromMilliseconds(300));
        AssertEqual("Privacy", server.CurrentScene, "kept for the user");
        await control.SetPictureAsync(host.Policy.Policy, enabled: false);

        // Closed behind the game: the next page starts without the old state.
        await control.HandleDetectionAsync(Page(sensitive: false));
        await Task.Delay(ReleaseDelay * 2 + TimeSpan.FromMilliseconds(300));
        Volatile.Write(ref covered, false);
        await control.HandleDetectionAsync(Page(sensitive: true));
        AssertEqual("Privacy", server.CurrentScene, "next page");

        // Without automatic release nothing changes.
        AssertTrue(store.TrySave(new AgentPreferences { AutoRelease = false }), "saved");
        Volatile.Write(ref covered, true);
        await Task.Delay(ReleaseDelay * 4 + TimeSpan.FromMilliseconds(300));
        AssertEqual("Privacy", server.CurrentScene, "release is off");
    }

    private static Task BrowserCover_NeedsAWindowThatHidesAll()
    {
        Rect one = new(0, 0, 1920, 1080), two = new(1920, 0, 1920, 1080);
        Rect maximized = new(-8, -8, 1936, 1096), small = new(200, 100, 900, 700);
        DesktopWindow Chrome(Rect bounds, bool isMaximized = false) => new(bounds, true, isMaximized, true, true);
        DesktopWindow Game(Rect bounds, bool isOpaque = true) => new(bounds, false, false, false, isOpaque);
        DesktopWindow Program(Rect bounds) => new(bounds, false, false, true, true);
        void Check(bool expected, string name, params DesktopWindow[] windows) =>
            AssertEqual(expected, BrowserCover.IsBrowserCovered(windows, [one, two]), name);

        Check(true, "small window", Game(one), Chrome(small));
        Check(true, "maximized window, although its border reaches the next monitor", Game(one), Chrome(maximized, true));
        Check(true, "other programs in between", Program(two), Game(one), Program(small), Chrome(small));
        Check(true, "two windows, both hidden", Game(one), Program(two), Chrome(small), Chrome(new Rect(2000, 100, 900, 700)));
        Check(false, "Chrome in front", Chrome(small), Game(one));
        Check(false, "Chrome on the other monitor", Game(two), Chrome(small));
        Check(false, "Chrome on both monitors", Game(one), Chrome(new Rect(1500, 100, 900, 700)));
        Check(false, "one of two windows visible", Game(one), Chrome(small), Chrome(new Rect(2000, 100, 900, 700)));
        Check(false, "see-through overlay", Game(one, isOpaque: false), Chrome(small));
        Check(false, "a window without a frame that does not fill the monitor", Game(new Rect(0, 0, 1920, 1000)), Chrome(small));
        Check(false, "a program that hides only a part", Program(new Rect(0, 0, 900, 1080)), Chrome(small));
        Check(false, "no Chrome window", Game(one));
        Check(false, "Firefox next to the game, Chrome behind it", Chrome(new Rect(2000, 100, 900, 700)), Game(one), Chrome(small));

        // Firefox counts only when its extension has started the host.
        RunningProcess[] processes =
        [
            new(10, 1, "firefox.exe"), new(11, 10, "firefox.exe"), new(12, 1, "firefox.exe"), new(20, 1, "chrome.exe"),
            new(30, 20, "CueBlind.NativeHost.exe"), new(31, 12, "cueblind.nativehost.exe"),
        ];
        AssertTrue(!BrowserCover.HasStartedNativeHost(processes, 10), "Firefox is open without the extension");
        AssertTrue(BrowserCover.HasStartedNativeHost(processes, 12), "another Firefox with it");
        AssertTrue(BrowserCover.HasStartedNativeHost([], 10), "in doubt it may show a page");
        AssertTrue(
            BrowserCover.HasStartedNativeHost([.. processes, new(40, 1, "whale.exe"), new(41, 40, "cmd.exe"), new(42, 41, "CueBlind.NativeHost.exe")], 40),
            "older Chromium starts it through a command prompt");

        BrowserCover.IsBrowserCovered(); // Works with the windows of this computer.
        return Task.CompletedTask;
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Local));

        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }

    private static Task BrowserConnections_RememberWhatTheExtensionTold()
    {
        string folder = Path.Combine(Path.GetTempPath(), "CueBlind-Browsers", Guid.NewGuid().ToString("N"));
        string path = Path.Combine(folder, "browsers.json");
        SupportedBrowser Get(string id) => InstalledBrowsers.All.Single(browser => browser.Id == id);
        SupportedBrowser[] installed = [Get("edge"), Get("chrome")];
        RunningProcess[] running =
        [
            new(10, 1, "firefox.exe"), new(11, 10, "CueBlind.NativeHost.exe"),
            new(20, 1, "msedge.exe"), new(21, 20, "CueBlind.NativeHost.exe"),
            new(30, 1, "node.exe"), new(31, 30, "CueBlind.NativeHost.exe"),
        ];
        RunningProcess[] now = running;
        var time = new ManualTime();
        BrowserConnections Create(string minimum = "0.11.2") =>
            new(path, new ObsVideoProviderTests.NullLogger(), new Version(0, 13, 0), minimum, () => now, time);
        string Show(BrowserConnections connections) => string.Join(", ", connections.GetLinks(installed)
            .Select(link => $"{link.Browser.Id} {link.State} {link.Version} {link.PageAccess}".TrimEnd()));
        try
        {
            BrowserConnections connections = Create();
            int changed = 0;
            connections.Changed += () => changed++;
            AssertEqual("edge Connected, chrome Never, firefox Connected", Show(connections), "a host runs, but nothing was told yet");

            connections.Report(11, new ExtensionInfo("0.13.0", "0.12.0", true));
            connections.Report(21, null);
            connections.Report(31, new ExtensionInfo("0.13.0"));
            connections.Report(99, new ExtensionInfo("0.13.0"));
            AssertEqual("edge Connected, chrome Never, firefox Connected 0.13.0 True", Show(connections), "other programs are left out");
            AssertEqual(2, changed, "one for each browser");

            // The popup asks again and again.
            DateTime written = File.GetLastWriteTimeUtc(path);
            connections.Report(11, new ExtensionInfo("0.13.0", "0.12.0", true));
            connections.Report(11, new ExtensionInfo("0.13.0", "0.12.0"));
            AssertEqual((2, written), (changed, File.GetLastWriteTimeUtc(path)), "nothing new");
            connections.Report(11, new ExtensionInfo("0.13.0", "0.12.0", false));
            AssertEqual((3, true), (changed, Show(connections).EndsWith("False", StringComparison.Ordinal)), "automatic protection was turned off");

            // Closed, and CueBlind was started again.
            now = [];
            AssertEqual("edge NotNow, chrome Never, firefox NotNow 0.13.0 False", Show(Create()), "remembered");
            AssertEqual(time.Now, Create().GetLinks(installed)[0].LastSeen!.Value.ToLocalTime(), "when");
            string content = File.ReadAllText(path);
            AssertTrue(!content.Contains("http", StringComparison.Ordinal), "never a page");

            now = running;
            AssertEqual(
                "edge ExtensionOutdated, chrome Never, firefox Connected 0.13.0 False",
                Show(Create("0.12.0")),
                "silent, so 0.11.2 or older");
            connections.Report(11, new ExtensionInfo("0.14.0", "0.14.0", true));
            BrowserLink link = Create().GetLinks(installed)[2];
            AssertEqual((BrowserLinkState.ProgramOutdated, new Version(0, 14, 0)), (link.State, link.NeededProgram!), "needs a newer program");

            foreach (string broken in new[] { "", "[]", "{", "{\"firefox\":null}", "{\"other\":{}}", "{\"firefox\":{\"Extension\":\"x\",\"Seen\":\"2026-12-26T00:00:00Z\"}}" })
            {
                File.WriteAllText(path, broken);
                AssertEqual("edge Connected, chrome Never, firefox Connected", Show(Create()), broken);
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        return Task.CompletedTask;
    }

    private static Task BrowserRows_NameTheOneThingLeftToDo()
    {
        var browser = new SupportedBrowser("firefox", "Firefox", "firefox.exe");
        DateTime now = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Local);
        var updates = new UpdateStatus(UpdateStage.UpToDate);
        BrowserRow Describe(BrowserLink link, UpdateStatus? update = null) => BrowserViewModel.Describe(link, update ?? updates, now);
        BrowserLink Link(BrowserLinkState state, string? version = "0.13.0", int daysAgo = 0, bool? access = true, Version? needed = null) =>
            new(browser, state, version, new DateTimeOffset(now.AddDays(-daysAgo)), access, needed);

        BrowserRow connected = Describe(Link(BrowserLinkState.Connected));
        AssertEqual(("연결됨", "확장 0.13.0", OverlayTone.Protected, (string?)null), (connected.State, connected.Note, connected.Tone, connected.ButtonText), "nothing left to do");
        BrowserRow off = Describe(Link(BrowserLinkState.Connected, access: false));
        AssertTrue(off.Tone == OverlayTone.Warning && off.Note!.Contains("자동 보호가 꺼져"), "connected alone protects nothing");
        AssertEqual("확장 0.11.2 이하", Describe(Link(BrowserLinkState.Connected, version: null, access: null)).Note, "does not tell its version");
        AssertEqual(null, Describe(new BrowserLink(browser, BrowserLinkState.Connected)).Note, "not heard of yet");

        foreach ((int days, string expected) in new[]
        {
            (0, "마지막 확인: 오늘 0.13.0"), (1, "마지막 확인: 어제 0.13.0"),
            (6, "마지막 확인: 12월 20일 0.13.0"), (400, "마지막 확인: 2025년 11월 21일 0.13.0"),
        })
        {
            BrowserRow closed = Describe(Link(BrowserLinkState.NotNow, daysAgo: days));
            AssertEqual(("지금은 연결 안 됨", expected, OverlayTone.Neutral, (string?)null), (closed.State, closed.Note, closed.Tone, closed.ButtonText), "closed browser");
        }

        AssertEqual((BrowserAction.Connect, "연결하기"), Do(Describe(new BrowserLink(browser, BrowserLinkState.Never))), "never connected");
        AssertEqual((BrowserAction.ShowExtensionUpdate, "업데이트 방법 보기"), Do(Describe(Link(BrowserLinkState.ExtensionOutdated))), "old extension");

        // Sent to an update only when GitHub has one that is new enough.
        BrowserLink old = Link(BrowserLinkState.ProgramOutdated, "0.15.0", needed: new Version(0, 14, 0));
        AvailableUpdate Release(int minor) => new(new Version(0, minor, 0), new Uri("https://github.com/"), "", 1);
        foreach ((UpdateStatus status, BrowserAction action, bool canAct, string note) in new[]
        {
            (new UpdateStatus(UpdateStage.Available, Release(14)), BrowserAction.InstallProgramUpdate, true, "새 버전(0.14.0)이 나와 있습니다"),
            (new UpdateStatus(UpdateStage.Blocked, Release(15)), BrowserAction.InstallProgramUpdate, true, "새 버전(0.15.0)이 나와 있습니다"),
            (new UpdateStatus(UpdateStage.Downloading, Release(14)), BrowserAction.InstallProgramUpdate, false, "새 버전(0.14.0)이 나와 있습니다"),
            (new UpdateStatus(UpdateStage.Available, Release(13)), BrowserAction.CheckForProgramUpdate, true, "아직 그 버전이 나오지 않았습니다"),
            (new UpdateStatus(UpdateStage.UpToDate), BrowserAction.CheckForProgramUpdate, true, "아직 그 버전이 나오지 않았습니다"),
            (new UpdateStatus(UpdateStage.CheckFailed), BrowserAction.CheckForProgramUpdate, true, "확인하지 못했습니다"),
            (new UpdateStatus(UpdateStage.Checking), BrowserAction.CheckForProgramUpdate, false, "확인하는 중"),
            (new UpdateStatus(UpdateStage.NotChecked), BrowserAction.CheckForProgramUpdate, true, "0.14.0 이상이 필요합니다."),
        })
        {
            BrowserRow row = Describe(old, status);
            AssertEqual((action, action == BrowserAction.InstallProgramUpdate ? "CueBlind 업데이트" : "새 버전 확인"), Do(row), status.ToString());
            AssertTrue(row.CanAct == canAct && row.Note!.Contains(note), $"{status}: {row.Note}");
        }

        AssertEqual("Firefox: CueBlind 업데이트 필요", BrowserViewModel.Summarize([Link(BrowserLinkState.Connected), old]), "a problem first");
        AssertEqual("연결한 브라우저: Firefox", BrowserViewModel.Summarize([Link(BrowserLinkState.NotNow)]), "connected before");
        AssertTrue(BrowserViewModel.Summarize([]).Contains("연결해 주세요"), "none");
        return Task.CompletedTask;

        static (BrowserAction, string?) Do(BrowserRow row) => (row.Action, row.ButtonText);
    }

    private static Task Browsers_AreFoundAndSuggested()
    {
        const string Edge = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";
        const string Firefox = @"C:\Program Files\Mozilla Firefox\firefox.exe";
        const string Whale = @"C:\Program Files\Naver\Naver Whale\Application\whale.exe";
        const string Opera = @"C:\Users\someone\AppData\Local\Programs\Opera\Launcher.exe";
        string Ids(string?[] commands, string? standard, Func<string, bool>? exists = null) => string.Join(
            ',', InstalledBrowsers.Find(commands, standard, exists ?? (_ => true)).Select(found => found.Browser.Id));

        string?[] commands = [$"\"{Firefox}\"", $"\"{Edge}\"", $"\"{Whale}\"", $"\"{Edge}\"", @"C:\Program Files\Internet Explorer\iexplore.exe", null, ""];
        AssertEqual("edge,whale,firefox", Ids(commands, null), "each once, others left out");
        AssertEqual("whale,edge,firefox", Ids(commands, $"\"{Whale}\" -- \"%1\""), "the default browser first");
        AssertEqual("edge,whale,firefox", Ids(commands, @"C:\Tools\reader.exe %1"), "a default browser without support");
        AssertEqual("firefox", Ids([], $"\"{Firefox}\" -osint -url \"%1\""), "only known as the default browser");
        AssertEqual("edge,firefox", Ids(commands, $"\"{Whale}\"", path => path != Whale), "left in the registry after it was removed");
        AssertEqual("opera", Ids([$"\"{Opera}\"", @"C:\Games\Launcher.exe"], null), "launcher of Opera, not of a game");
        AssertEqual("", Ids(["firefox.exe", "\"", "\"\"", "\"C:\\Temp\\firefox.exe.bat\""], null), "nothing that is not clearly the program");

        var found = InstalledBrowsers.Find(commands, $"\"{Firefox}\"", _ => true);
        AssertEqual(
            "file:///C:/Program%20Files/CueBlind/browser-guide.html#browser=firefox&installed=firefox,edge,whale",
            InstalledBrowsers.GetGuideAddress(@"C:\Program Files\CueBlind\browser-guide.html", found, "firefox"),
            "the guide opens with the suggestion");
        AssertEqual("file:///C:/a/browser-guide.html", InstalledBrowsers.GetGuideAddress(@"C:\a\browser-guide.html", [], null), "nothing found");
        AssertEqual(
            "file:///C:/a/browser-guide.html#browser=opera&part=more",
            InstalledBrowsers.GetGuideAddress(@"C:\a\browser-guide.html", [], "opera", GuidePart.More),
            "connecting again");

        InstalledBrowsers.Find(); // Works with the browsers of this computer.
        return Task.CompletedTask;
    }

    private static async Task Automatic_EndsWhenTheReportsStop()
    {
        const string Other = "https://other.example";
        TimeSpan interval = TimeSpan.FromMilliseconds(500);
        await using var server = new MockObsServer();
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy");
        var store = new PreferencesStore(Path.Combine(host.Root, "reports.json"));
        using ProtectionControl control = Create(host, store, () => true, interval);

        // Reported once, as by the check in the popup: nothing says when the page is left.
        await control.HandleDetectionAsync(Page(sensitive: true));
        await Task.Delay(interval * 4);
        AssertEqual("Privacy", server.CurrentScene, "kept");

        // It does not keep the protection of the next page on.
        await control.HandleDetectionAsync(Page(sensitive: true, Other));
        await control.HandleDetectionAsync(Page(sensitive: false, Other));
        await WaitAsync(() => server.CurrentScene == "Camera", "released");

        // Repeated by an open page until Chrome is ended.
        for (int i = 0; i < 5; i++)
        {
            await control.HandleDetectionAsync(Page(sensitive: true));
            AssertEqual("Privacy", server.CurrentScene, "protected while it is reported");
            await Task.Delay(interval);
        }

        AssertEqual("Privacy", server.CurrentScene, "one missing report is not enough");
        await WaitAsync(() => server.CurrentScene == "Camera", "released without a report");
    }

    private static async Task Automatic_IsRememberedAfterARestart()
    {
        TimeSpan interval = TimeSpan.FromMilliseconds(300);
        await using var server = new MockObsServer();
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy", muteMicrophones: true);
        var preferences = new PreferencesStore(Path.Combine(host.Root, "restart.json"));
        string path = Path.Combine(host.Root, "restart-automatic.json");
        ProtectionControl Start() => Create(host, preferences, () => true, interval, new AutomaticProtectionStore(
            path, host.Services.GetRequiredService<ISafeAgentLogger>()));
        ProtectionTarget Camera() => host.Policy.Policy.Allowlist.Targets.Single(target => target.Channel == MediaChannel.Camera);
        async Task StopAsync(ProtectionControl control)
        {
            control.Dispose();
            await host.RestartAsync();
            AssertEqual("Privacy", server.CurrentScene, "not exposed by the restart");
        }

        // The page was left meanwhile, for example because Windows was restarted.
        ProtectionControl control = Start();
        await control.HandleDetectionAsync(Page(sensitive: true));
        AssertTrue(File.Exists(path) && !File.ReadAllText(path).Contains("example", StringComparison.Ordinal), "remembered");
        await StopAsync(control);
        control = Start();
        AssertEqual("Privacy", server.CurrentScene, "an open page gets time to report");
        await WaitAsync(() => server.CurrentScene == "Camera" && server.Inputs["Mic"].Muted == false, "released");
        AssertTrue(!File.Exists(path), "nothing left to remember");

        // The page is still open: protected until it is left.
        await control.HandleDetectionAsync(Page(sensitive: true));
        await StopAsync(control);
        control = Start();
        await control.HandleDetectionAsync(Page(sensitive: true));
        await Task.Delay(interval * 5);
        AssertEqual("Privacy", server.CurrentScene, "still open");
        await control.HandleDetectionAsync(Page(sensitive: false));
        await WaitAsync(() => server.CurrentScene == "Camera", "left");

        // What the user turned on is never turned off, also not after the restart.
        await control.HandleDetectionAsync(Page(sensitive: true));
        await control.SetAsync(Camera(), enabled: true);
        await StopAsync(control);
        control = Start();
        await WaitAsync(() => server.Inputs["Mic"].Muted == false, "automatic part released");
        AssertEqual("Privacy", server.CurrentScene, "the user's part is kept");
        control.Dispose();

        // An unreadable record leaves the decision to the user.
        foreach (string record in new[] { "{", "null", "[null]", "[\"Camera\",\"Other\"]", "[\"Camera\",\"Camera\"]", "[\"Video\"]", "[1]" })
        {
            File.WriteAllText(path, record);
            using ProtectionControl unsure = Start();
            await Task.Delay(interval * 4);
            AssertEqual("Privacy", server.CurrentScene, record);
        }
    }

    private static async Task Automatic_ReleaseWaitsForObs()
    {
        // Closed and opened again below, like OBS, which keeps the hidden sources.
        var server = new MockObsServer();
        int port = server.Port;
        server.SceneItems["Camera"] = [new ObsSceneItem("Cam", "dshow_input", false, true, 1)];
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(port, MockObsServer.Password, "", videoMethod: ObsVideoMethod.HideSources);
        var preferences = new PreferencesStore(Path.Combine(host.Root, "waiting.json"));
        using ProtectionControl control = Create(host, preferences, () => true, TimeSpan.FromMilliseconds(200));
        var coordinator = host.Services.GetRequiredService<ProtectionProviderCoordinator>();
        async Task RefreshAsync()
        {
            await coordinator.RefreshPictureAsync();
            host.Policy.RefreshStatus();
        }

        await control.HandleDetectionAsync(Page(sensitive: true));
        AssertTrue(!server.SceneItems["Camera"][0].IsEnabled, "hidden");
        await server.DisposeAsync();
        await RefreshAsync();
        AssertEqual(ProtectionState.Unavailable, host.Policy.Status.PictureState(), "OBS closed");
        await control.HandleDetectionAsync(Page(sensitive: false));
        await Task.Delay(ReleaseDelay * 3);
        AssertTrue(host.Policy.Policy.IsPictureEnabled(), "still to be undone");

        await using var restarted = new MockObsServer(port);
        restarted.SceneItems["Camera"] = [new ObsSceneItem("Cam", "dshow_input", false, false, 1)];
        await RefreshAsync();
        await WaitAsync(() => restarted.SceneItems["Camera"][0].IsEnabled && !host.Policy.Policy.IsPictureEnabled(), "undone");
    }

    private static async Task Automatic_NeverOverridesTheUser()
    {
        await using var server = new MockObsServer();
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy");
        using ProtectionControl control = Create(host, new AgentPreferences { AutoProtectAudio = false });

        // Turned on by the user before the page: leaving the page keeps it.
        await control.SetPictureAsync(host.Policy.Policy, enabled: true);
        await control.HandleDetectionAsync(Page(sensitive: true));
        await control.HandleDetectionAsync(Page(sensitive: false));
        await Task.Delay(ReleaseDelay * 2);
        AssertEqual("Privacy", server.CurrentScene, "the user's protection is kept");
        await control.SetPictureAsync(host.Policy.Policy, enabled: false);

        // Turned off by the user on the page: the next step of the login does not turn it on again.
        await control.HandleDetectionAsync(Page(sensitive: true));
        AssertEqual("Privacy", server.CurrentScene, "automatic");
        await control.SetPictureAsync(host.Policy.Policy, enabled: false);
        await control.HandleDetectionAsync(Page(sensitive: false));
        await control.HandleDetectionAsync(Page(sensitive: true));
        AssertEqual("Camera", server.CurrentScene, "the user's choice is kept on this page");

        // A later visit is protected again.
        await control.HandleDetectionAsync(Page(sensitive: false));
        await Task.Delay(ReleaseDelay * 2);
        await control.HandleDetectionAsync(Page(sensitive: true));
        AssertEqual("Privacy", server.CurrentScene, "next visit");

        // Turned on by the user on the page: it becomes the user's.
        await control.SetPictureAsync(host.Policy.Policy, enabled: true);
        await control.HandleDetectionAsync(Page(sensitive: false));
        await Task.Delay(ReleaseDelay * 2);
        AssertEqual("Privacy", server.CurrentScene, "not released");
    }

    private static Task Preferences_AreStrictAndPersist()
    {
        string path = Path.Combine(Path.GetTempPath(), "CueBlind-Obs-Tests", Guid.NewGuid().ToString("N"), "preferences.json");
        try
        {
            var store = new PreferencesStore(path);
            AssertEqual(new AgentPreferences(), store.Current, "defaults");
            AssertTrue(store.Current is { Hotkey: null, AutoProtectCamera: true, AutoProtectScreen: true, AutoProtectAudio: true }, "automatic by default");
            var chosen = new AgentPreferences
            {
                Hotkey = new Hotkey(ModifierKeys.Control, Key.F8),
                OverlayPosition = OverlayPosition.BottomRight,
                OverlayMonitor = @"\\.\DISPLAY2",
                AutoProtectCamera = false,
                AutoProtectScreen = false,
                AutoRelease = false,
            };
            AssertTrue(store.TrySave(chosen), "saved");
            AssertEqual(chosen, new PreferencesStore(path).Current, "loaded again");
            string saved = File.ReadAllText(path);
            foreach (string invalid in new[]
            {
                "", "null", "[]", "{", """{"unknown":1}""", """{"overlayEdge":9}""", """{"overlayEdge":"Middle"}""",
                """{"overlayMonitor":"\ud800"}""",
                """{"hotkey":{"modifier":"None","key":"A"}}""", """{"hotkey":{"modifier":"Windows","key":"F8"}}""",
                """{"autoProtectVideo":true,"autoProtectVideo":true}""",
                """{"version":1,"autoProtectVideo":false}""", """{"version":3,"autoProtectVideo":false}""",
            })
            {
                File.WriteAllText(path, invalid);
                AssertEqual(new AgentPreferences(), new PreferencesStore(path).Current, $"'{invalid}' gives the defaults");
            }

            // Written by versions that knew only the four sides.
            foreach (OverlayPosition side in new[] { OverlayPosition.Left, OverlayPosition.Right, OverlayPosition.Top, OverlayPosition.Bottom })
            {
                File.WriteAllText(path, $$"""{"hotkey":null,"overlayEdge":"{{side}}","autoRelease":true}""");
                AssertEqual(side, new PreferencesStore(path).Current.OverlayPosition, "earlier choice kept");
            }

            // Written before automatic protection was on by default: turned on once, everything else is kept.
            File.WriteAllText(
                path,
                """{"hotkey":{"modifier":"None","key":"F8"},"overlayEdge":"BottomRight","autoProtectVideo":false,"autoProtectAudio":false,"autoRelease":false}""");
            var updated = new PreferencesStore(path);
            AssertEqual(
                new AgentPreferences
                {
                    Hotkey = new Hotkey(ModifierKeys.None, Key.F8), OverlayPosition = OverlayPosition.BottomRight, AutoRelease = false,
                },
                updated.Current,
                "updated");
            AssertTrue(updated.TrySave(updated.Current with { AutoProtectAudio = false }), "turned off by the user");
            AssertTrue(
                new PreferencesStore(path).Current is { AutoProtectCamera: true, AutoProtectScreen: true, AutoProtectAudio: false },
                "the later choice is kept");

            File.Delete(path);
            Directory.CreateDirectory(path);
            AssertTrue(!store.TrySave(new AgentPreferences()), "failure reported");
            AssertEqual(chosen, store.Current, "previous values kept");
            AssertEqual(0, Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp").Length, "no temporary files left");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }

        return Task.CompletedTask;
    }

    private static Task Hotkey_AllowsAtMostTwoKeys()
    {
        foreach ((ModifierKeys modifier, Key key, string? text) in new (ModifierKeys, Key, string?)[]
        {
            (ModifierKeys.None, Key.F8, "F8"),
            (ModifierKeys.Shift, Key.F9, "Shift + F9"),
            (ModifierKeys.Control, Key.D1, "Ctrl + 1"),
            (ModifierKeys.Alt, Key.K, "Alt + K"),
            (ModifierKeys.None, Key.A, null),
            (ModifierKeys.Shift, Key.A, null),
            (ModifierKeys.None, Key.F12, null),
            (ModifierKeys.Control, Key.C, null),
            (ModifierKeys.Control, Key.V, null),
            (ModifierKeys.Alt, Key.F4, null),
            (ModifierKeys.Alt, Key.Tab, null),
            (ModifierKeys.Windows, Key.K, null),
            (ModifierKeys.Control | ModifierKeys.Alt, Key.K, null),
        })
        {
            var hotkey = new Hotkey(modifier, key);
            AssertEqual(text is not null, hotkey.IsAllowed, $"{modifier} {key}");
            if (text is not null)
            {
                AssertEqual(text, hotkey.ToString(), "name");
            }
        }

        return Task.CompletedTask;
    }

    private static async Task ControlSettings_SaveOnlyWhatWorks()
    {
        await using var server = new MockObsServer();
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        PreferencesStore preferences = host.Services.GetRequiredService<PreferencesStore>();
        bool available = false;
        var model = new ControlSettingsViewModel(preferences, host.Policy, host.Services.GetRequiredService<AutoStart>(), _ => available);
        model.ChooseHotkey(ModifierKeys.Control, Key.LeftCtrl);
        AssertEqual("없음", model.HotkeyText, "a modifier alone is no choice yet");
        model.ChooseHotkey(ModifierKeys.Control, Key.C);
        AssertTrue(model.HotkeyText == "없음" && model.Message.Contains("쓸 수 없습니다"), "refused with a reason");
        model.ChooseHotkey(ModifierKeys.Control, Key.F8);
        AssertEqual("Ctrl + F8", model.HotkeyText, "chosen");

        AssertTrue(!model.Save() && model.Message.Contains("다른 프로그램"), "in use elsewhere");
        AssertTrue(preferences.Current.Hotkey is null, "nothing saved");

        available = true;
        AssertTrue(model is { AutoProtectCamera: true, AutoProtectScreen: true, AutoProtectAudio: true }, "automatic by default");
        model.AutoProtectAudio = false;
        model.SelectedPosition = model.Positions.Single(choice => choice.Position == OverlayPosition.TopRight);
        AssertTrue(model.Save() && model.Message.Contains("OBS 설정"), "saved, but OBS is not set up");
        AssertEqual(ProtectionMode.Automatic, host.Policy.Policy.Mode, "mode shown in the window");
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy");
        AssertTrue(model.Save() && model.Message.Contains("팝업"), "the browser part is explained");

        var reopened = new ControlSettingsViewModel(preferences, host.Policy, host.Services.GetRequiredService<AutoStart>(), _ => true);
        AssertTrue(reopened is { HotkeyText: "Ctrl + F8", AutoProtectCamera: true, AutoProtectScreen: true, SelectedPosition.Name: "오른쪽 위" }, "shown again");
        AssertTrue(reopened.SelectedMonitor.Device is null, "the monitor in use by default");
        DisplayMonitor[] monitors =
        [
            new(@"\\.\DISPLAY1", true, new Rect(0, 0, 1920, 1080)), new(@"\\.\DISPLAY2", false, new Rect(1920, 0, 1920, 1080)),
        ];
        ControlSettingsViewModel OpenWith(params DisplayMonitor[] connected) => new(
            preferences, host.Policy, host.Services.GetRequiredService<AutoStart>(), _ => true, connected);
        ControlSettingsViewModel both = OpenWith(monitors);
        AssertEqual(
            "지금 쓰는 모니터 (자동),모니터 1 (주 모니터),모니터 2",
            string.Join(',', both.Monitors.Select(choice => choice.Name)),
            "monitors");
        both.SelectedMonitor = both.Monitors[2];
        AssertTrue(both.Save() && preferences.Current.OverlayMonitor == monitors[1].Device, "monitor saved");
        AssertEqual("모니터 2", OpenWith(monitors).SelectedMonitor.Name, "monitor shown again");
        AssertEqual("모니터 2 (연결 안 됨)", OpenWith(monitors[0]).SelectedMonitor.Name, "a missing monitor stays chosen");
        AssertTrue(DisplayMonitor.Find("missing") is { IsPrimary: true }, "the primary monitor is used meanwhile");
        reopened.ClearHotkey();
        reopened.AutoProtectCamera = false;
        reopened.AutoProtectScreen = false;
        AssertTrue(reopened.Save(), "cleared");
        AssertEqual(ProtectionMode.Manual, host.Policy.Policy.Mode, "manual again");
        AssertTrue(preferences.Current.Hotkey is null, "no shortcut");
    }

    private static Task Overlay_StaysInTheChosenPart()
    {
        var area = new Rect(100, 50, 1920, 1040);
        var size = new Size(300, 60);
        double[] x = [124, 910, 1696];
        double[] y = [74, 540, 1006];
        OverlayPosition[] positions = Enum.GetValues<OverlayPosition>();
        AssertEqual(9, positions.Length, "three by three");
        for (int index = 0; index < positions.Length; index++)
        {
            AssertEqual(
                new Point(x[index % 3], y[index / 3]),
                StatusOverlay.GetPosition(area, size, positions[index]),
                positions[index].ToString());
        }

        return Task.CompletedTask;
    }

    private static Task Overlay_ChecksOnlyWhenEveryLineIsProtected()
    {
        foreach ((OverlayTone[] tones, OverlayTone expected) in new (OverlayTone[], OverlayTone)[]
        {
            ([OverlayTone.Protected, OverlayTone.Protected], OverlayTone.Protected),
            ([OverlayTone.Protected], OverlayTone.Protected),
            ([OverlayTone.Neutral, OverlayTone.Neutral], OverlayTone.Neutral),
            ([OverlayTone.Protected, OverlayTone.Neutral], OverlayTone.Warning),
            ([OverlayTone.Protected, OverlayTone.Warning], OverlayTone.Warning),
            ([OverlayTone.Neutral, OverlayTone.Warning], OverlayTone.Warning),
        })
        {
            AssertEqual(
                expected,
                StatusOverlay.GetTone([.. tones.Select(tone => new StatusLine("영상", "", tone))]),
                string.Join('+', tones));
        }

        return Task.CompletedTask;
    }

    private static async Task Hotkey_IsRegisteredInWindows()
    {
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                // Unlikely to be used by a real program or keyboard.
                var hotkey = new Hotkey(ModifierKeys.Alt, Key.F23);
                using var first = new HotkeyRegistration();
                using var second = new HotkeyRegistration();
                AssertTrue(first.TrySet(hotkey), "registered");
                AssertTrue(!second.TrySet(hotkey), "a used shortcut is reported");
                AssertTrue(first.TrySet(null), "removed");
                AssertTrue(second.TrySet(hotkey), "free again");
                AssertTrue(!second.TrySet(new Hotkey(ModifierKeys.None, Key.A)), "a plain letter is never taken");

                // Checking another shortcut in the settings window never ends the saved one.
                var store = new PreferencesStore(Path.Combine(host.Root, "shortcut.json"));
                AssertTrue(store.TrySave(new AgentPreferences { Hotkey = hotkey }), "saved");
                using ProtectionControl control = Create(host, store, () => true);
                using var shortcut = new ShortcutController(
                    control, store, host.Services.GetRequiredService<ISafeAgentLogger>());
                AssertTrue(shortcut.Resume() && !first.TrySet(hotkey), "in use");
                AssertTrue(shortcut.IsAvailable(new Hotkey(ModifierKeys.Alt, Key.F22)), "free");
                AssertTrue(!first.TrySet(hotkey), "still in use");
                shortcut.Pause();
                AssertTrue(shortcut.IsAvailable(hotkey) && first.TrySet(hotkey), "only paused while a new one is typed");
                done.SetResult();
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task;
    }

    internal static ProtectionControl Create(ObsSetupTests.HostFixture host, AgentPreferences preferences)
    {
        var store = new PreferencesStore(Path.Combine(host.Root, "test-preferences.json"));
        AssertTrue(store.TrySave(preferences), "preferences written");
        return Create(host, store, () => true);
    }

    private static ProtectionControl Create(ObsSetupTests.HostFixture host, PreferencesStore store, Func<bool> isObsRunning, TimeSpan? repeatInterval = null, AutomaticProtectionStore? automaticStore = null, Func<bool>? isBrowserCovered = null)
    {
        return new ProtectionControl(
            host.Policy,
            host.Services.GetRequiredService<ProtectionProviderCoordinator>(),
            host.Services.GetRequiredService<ISafeAgentLogger>(),
            store,
            ReleaseDelay,
            isObsRunning,
            repeatInterval,
            automaticStore,
            isBrowserCovered ?? (() => false));
    }

    internal static async Task WaitAsync(Func<bool> condition, string context)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            AssertTrue(elapsed.Elapsed < TimeSpan.FromSeconds(5), context);
            await Task.Delay(10);
        }
    }
}
