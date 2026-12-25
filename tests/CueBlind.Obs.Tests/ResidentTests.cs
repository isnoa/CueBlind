using System.IO;
using System.IO.Pipes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CueBlind.Agent;
using CueBlind.Agent.Modules.Obs;
using CueBlind.Agent.Providers;
using CueBlind.Agent.Runtime;
using CueBlind.Agent.Services;
using CueBlind.Agent.Settings;
using CueBlind.Agent.UI;
using CueBlind.Contracts.Ipc;
using CueBlind.Contracts.Protection;
using CueBlind.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using static CueBlind.Obs.Tests.Program;

namespace CueBlind.Obs.Tests;

/// <summary>Closing, ending and restarting CueBlind while protection is on, and starting it with Windows.</summary>
internal static class ResidentTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return (nameof(Restart_UndoesWhatCueBlindDid), Restart_UndoesWhatCueBlindDid);
        yield return (nameof(Restart_NeverUndoesWhatTheUserDid), Restart_NeverUndoesWhatTheUserDid);
        yield return (nameof(Popup_IsToldWhatIsTurnedOff), Popup_IsToldWhatIsTurnedOff);
        yield return (nameof(Restore_RecordIsStrictAndOptional), Restore_RecordIsStrictAndOptional);
        yield return (nameof(Tray_KeepsRunningWhenTheWindowIsClosed), Tray_KeepsRunningWhenTheWindowIsClosed);
        yield return (nameof(Overlay_IsPreparedWithoutBeingShown), Overlay_IsPreparedWithoutBeingShown);
        yield return (nameof(Tray_TextNeverClaimsMoreThanTheStatus), Tray_TextNeverClaimsMoreThanTheStatus);
        yield return (nameof(SecondStart_OpensTheRunningWindow), SecondStart_OpensTheRunningWindow);
        yield return (nameof(AutoStart_IsOffUntilChosenAndRemovable), AutoStart_IsOffUntilChosenAndRemovable);
    }

    private static ObsSceneItem Camera(bool enabled = true) => new("Cam", "dshow_input", false, enabled, 1);

    private static async Task Restart_UndoesWhatCueBlindDid()
    {
        foreach (ObsVideoMethod method in Enum.GetValues<ObsVideoMethod>())
        {
            await using var server = new MockObsServer();
            server.SceneItems["Camera"] = [Camera()];
            await using var host = await ObsSetupTests.HostFixture.StartAsync();
            await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy", true, method);
            AssertTrue(!File.Exists(host.RestorePath), $"{method}: no record without protection");
            await host.SetAudioAsync(true);
            AssertEqual(ProtectionState.Protected, await host.SetVideoAsync(true), $"{method}: protected");

            await host.RestartAsync();
            AssertTrue(server.Inputs["Mic"].Muted == true, $"{method}: still muted after the restart");
            AssertEqual(ProtectionState.Protected, host.Policy.Status.Overall, $"{method}: confirmed again after the restart");

            await host.SetAudioAsync(false);
            ProtectionState off = await host.SetVideoAsync(false);
            AssertEqual(ProtectionState.AttentionRequired, off, $"{method}: off");
            AssertEqual(false, server.Inputs["Mic"].Muted, $"{method}: microphone restored");
            AssertEqual("Camera", server.CurrentScene, $"{method}: scene restored");
            AssertTrue(server.SceneItems["Camera"][0].IsEnabled, $"{method}: camera restored");
            AssertTrue(!File.Exists(host.RestorePath), $"{method}: no names left on the disk");
        }
    }

    /// <summary>The popup knows only the answer, so it has to say what is off and what was lost.</summary>
    private static async Task Popup_IsToldWhatIsTurnedOff()
    {
        await using var server = new MockObsServer();
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy", muteMicrophones: true);
        const string AudioOff = "audio_protection_disabled_by_user";
        const string PictureOff = "camera_protection_disabled_by_user,screen_protection_disabled_by_user";
        AssertEqual($"{AudioOff},{PictureOff}", await AskAsync(), "saved, but never turned on");
        await host.RestartAsync();
        AssertEqual($"{AudioOff},{PictureOff}", await AskAsync(), "started again");

        AssertEqual(ProtectionState.Protected, await host.SetVideoAsync(true), "video on");
        AssertEqual($"{ObsDetailCodes.ProgramSceneVerified}:camera,{ObsDetailCodes.ProgramSceneVerified}:screen,{AudioOff}", await AskAsync(), "only the microphone is off");
        await server.SwitchSceneAsync("Camera");
        await ControlTests.WaitAsync(() => host.Policy.Status.PictureState() == ProtectionState.AttentionRequired, "lost");
        AssertTrue(!(await AskAsync()).Contains("camera_protection_disabled_by_user", StringComparison.Ordinal), "a lost protection is never called off");

        async Task<string> AskAsync()
        {
            using var client = new NamedPipeClientStream(".", host.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(5000);
            await TransportFraming.WriteFrameAsync(client, ProtocolCodec.Serialize(ProtectionQueryMessage.Create("popup")));
            var answer = (ProtectionStatusMessage)ProtocolCodec.Parse((await TransportFraming.ReadFrameAsync(client))!).Message!;
            return string.Join(',', answer.Details.Order(StringComparer.Ordinal).OrderBy(detail => detail.EndsWith("_by_user", StringComparison.Ordinal)));
        }
    }

    private static async Task Restart_NeverUndoesWhatTheUserDid()
    {
        await using var server = new MockObsServer();
        server.SceneItems["Camera"] = [Camera()];
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "", true, ObsVideoMethod.HideSources);
        await host.SetAudioAsync(true);
        await host.SetVideoAsync(true);

        // The user shows and unmutes everything while CueBlind is closed, and hides it again afterwards.
        await host.RestartAsync(whileStopped: () =>
        {
            server.SceneItems["Camera"] = [Camera()];
            server.Inputs["Mic"] = (server.Inputs["Mic"].Kind, false);
        });
        AssertTrue(host.Policy.Status.Overall != ProtectionState.Protected, "not protected any more");
        AssertTrue(!File.ReadAllText(host.RestorePath).Contains("Cam\"", StringComparison.Ordinal), "camera is the user's now");
        server.SceneItems["Camera"] = [Camera(enabled: false)];
        server.Inputs["Mic"] = (server.Inputs["Mic"].Kind, true);
        await host.SetAudioAsync(false);
        await host.SetVideoAsync(false);
        AssertTrue(!server.SceneItems["Camera"][0].IsEnabled, "camera hidden by the user is not shown");
        AssertEqual(true, server.Inputs["Mic"].Muted, "microphone muted by the user is not turned on");
        AssertEqual(false, server.Inputs["Webcam"].Muted, "what CueBlind muted is restored");
        AssertTrue(!File.Exists(host.RestorePath), "nothing left to undo");
    }

    private static async Task Restore_RecordIsStrictAndOptional()
    {
        await using var server = new MockObsServer();
        server.SceneItems["Camera"] = [Camera(enabled: false)];
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "", videoMethod: ObsVideoMethod.HideSources);
        const string Item = """{"container":"Camera","isGroup":false,"id":1,"source":"Cam"}""";
        foreach ((string record, string reason) in new[]
        {
            ("{", "broken"),
            ("null", "empty"),
            ($$"""{"port":{{server.Port}},"previousScene":"\ud800","hiddenItems":[{{Item}}]}""", "no text"),
            ($$"""{"port":{{server.Port}},"hiddenItems":null}""", "missing list"),
            ($$"""{"port":{{server.Port}},"hiddenItems":[null]}""", "missing item"),
            ($$"""{"port":{{server.Port}},"hiddenItems":[{{Item}}],"extra":1}""", "unknown content"),
            ($$"""{"port":{{server.Port + 1}},"hiddenItems":[{{Item}}]}""", "another OBS"),
        })
        {
            await host.RestartAsync(whileStopped: () => File.WriteAllText(host.RestorePath, record));
            await host.SetVideoAsync(false);
            AssertTrue(!server.SceneItems["Camera"][0].IsEnabled, $"{reason}: camera not exposed");
        }

        // A disk problem must not prevent protection, and it can still be undone until CueBlind is closed.
        server.SceneItems["Camera"] = [Camera()];
        File.Delete(host.RestorePath);
        Directory.CreateDirectory(host.RestorePath);
        AssertEqual(ProtectionState.Protected, await host.SetVideoAsync(true), "protected without a file");
        await host.SetVideoAsync(false);
        AssertTrue(server.SceneItems["Camera"][0].IsEnabled, "restored without a file");
        AssertEqual(0, Directory.GetFiles(host.Root, "*.tmp").Length, "no temporary files left");
        Directory.Delete(host.RestorePath);

        // Removing the settings removes the names as well.
        await host.SetVideoAsync(true);
        AssertTrue(File.Exists(host.RestorePath), "recorded");
        await host.Setup.RemoveAsync();
        AssertTrue(!File.Exists(host.RestorePath), "removed with the settings");
        AssertTrue(!server.SceneItems["Camera"][0].IsEnabled, "camera not exposed");
    }

    private static async Task Overlay_IsPreparedWithoutBeingShown()
    {
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        await RunOnUiThreadAsync(async () =>
        {
            ShortcutController shortcut = host.Services.GetRequiredService<ShortcutController>();
            shortcut.Start();
            await WaitAsync(() => shortcut.Overlay is not null, "created before the first status");
            StatusOverlay overlay = shortcut.Overlay!;
            AssertTrue(new WindowInteropHelper(overlay).Handle != IntPtr.Zero, "prepared");
            AssertTrue(!overlay.IsVisible && overlay.Text.Length == 0, "nothing shown");

            shortcut.Show("시험", OverlayTone.Neutral);
            AssertTrue(ReferenceEquals(overlay, shortcut.Overlay) && overlay.IsVisible, "shown");
            AssertTrue(overlay.ActualWidth > 60 && overlay.ActualHeight > 60, "sized to its text");
            shortcut.Dispose();
        });
    }

    private static async Task Tray_KeepsRunningWhenTheWindowIsClosed()
    {
        await using var server = new MockObsServer();
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy");
        await RunOnUiThreadAsync(async () =>
        {
            MainWindow window = host.Services.GetRequiredService<MainWindow>();
            ShortcutController shortcut = host.Services.GetRequiredService<ShortcutController>();
            shortcut.Start();
            TrayController tray = host.Services.GetRequiredService<TrayController>();
            // Camera and screen are turned on separately. A change of the scene before both are done would be undone.
            int finished = 0;
            host.Services.GetRequiredService<ProtectionControl>().Notified +=
                notice => finished += notice.Status is null ? 0 : 1;
            int exits = 0;
            AssertTrue(tray.Start(window, () => exits++), "Windows accepted the icon");
            tray.Open();
            AssertTrue(window.IsVisible, "opened");
            window.Close();
            AssertTrue(!window.IsVisible && exits == 0, "only hidden");
            AssertTrue(shortcut.Overlay!.Text.Contains("계속 실행", StringComparison.Ordinal), "explained once");
            tray.Open();
            AssertTrue(window.IsVisible, "opened again");

            MenuItem[] items = [.. tray.CreateMenu().Items.OfType<MenuItem>()];
            AssertEqual("CueBlind 열기(_O),보호 켜기(_P),CueBlind 종료(_X)", string.Join(',', items.Select(item => item.Header)), "menu");
            items[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WaitAsync(
                () => finished == 1 && host.Policy.Status.PictureState() == ProtectionState.Protected,
                "protected from the menu");
            items = [.. tray.CreateMenu().Items.OfType<MenuItem>()];
            AssertEqual("보호 끄기(_P)", items[1].Header, "the menu follows the status");
            AssertEqual(3, items.Length, "one entry while everything is protected");

            await server.SwitchSceneAsync("Camera");
            await WaitAsync(() => host.Policy.Status.PictureState() == ProtectionState.AttentionRequired, "lost");
            items = [.. tray.CreateMenu().Items.OfType<MenuItem>()];
            AssertEqual(
                "CueBlind 열기(_O),보호 켜기(_P),보호 끄기(_F),CueBlind 종료(_X)",
                string.Join(',', items.Select(item => item.Header)),
                "both are offered when part of it is lost");
            items[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WaitAsync(
                () => finished == 2 && host.Policy.Status.PictureState() == ProtectionState.Protected,
                "protected again");
            await server.SwitchSceneAsync("Camera");
            await WaitAsync(() => host.Policy.Status.PictureState() == ProtectionState.AttentionRequired, "lost again");
            items = [.. tray.CreateMenu().Items.OfType<MenuItem>()];
            items[2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WaitAsync(() => !host.Policy.Policy.IsPictureEnabled(), "turned off directly");
            AssertEqual("Camera", server.CurrentScene, "the user's scene");
            items = [.. tray.CreateMenu().Items.OfType<MenuItem>()];
            items[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WaitAsync(() => host.Policy.Status.PictureState() == ProtectionState.Protected, "on once more");
            items = [.. tray.CreateMenu().Items.OfType<MenuItem>()];
            items[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WaitAsync(() => server.CurrentScene == "Camera" && host.Services.GetRequiredService<ProtectionControl>().TogglesOn, "off");
            items[2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            AssertEqual(1, exits, "ended without a question while protection is off");

            // Without the icon nobody could open the window again, so closing works as usual.
            tray.Dispose();
            window.Close();
            AssertTrue(PresentationSource.FromVisual(window) is null, "really closed");
            shortcut.Dispose();
        });
    }

    private static async Task Tray_TextNeverClaimsMoreThanTheStatus()
    {
        await using var server = new MockObsServer();
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        string Text() => ProtectionStatusPresenter.DescribeTray(host.Policy.Policy, host.Policy.Status)
            .Replace(Environment.NewLine, "|", StringComparison.Ordinal);
        AssertTrue(Text().Contains("OBS 설정", StringComparison.Ordinal), "not set up");
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy", muteMicrophones: true);
        AssertEqual("CueBlind|카메라: 꺼짐|화면: 꺼짐|오디오: 꺼짐", Text(), "never turned on");
        await host.SetVideoAsync(true);
        AssertEqual("CueBlind|카메라: 보호 중 (확인됨)|화면: 보호 중 (확인됨)|오디오: 꺼짐", Text(), "one channel");
        server.CurrentScene = "Camera";
        await host.Services.GetRequiredService<ProtectionProviderCoordinator>().RefreshPictureAsync();
        host.Policy.RefreshStatus();
        AssertEqual("CueBlind|카메라: 사용자 확인 필요|화면: 사용자 확인 필요|오디오: 꺼짐", Text(), "lost");

        // Windows cuts longer texts off, and the three icons must differ without color.
        AssertTrue(Text().Length < 128, "fits");
        var images = new HashSet<string>();
        foreach (OverlayTone tone in Enum.GetValues<OverlayTone>())
        {
            var gray = new FormatConvertedBitmap(TrayIcon.Draw(tone), System.Windows.Media.PixelFormats.BlackWhite, null, 0);
            byte[] pixels = new byte[4 * 32];
            gray.CopyPixels(pixels, 4, 0);
            images.Add(Convert.ToHexString(pixels));
        }

        AssertEqual(3, images.Count, "different without color");
    }

    private static async Task SecondStart_OpensTheRunningWindow()
    {
        string name = "Local\\CueBlind.Test." + Guid.NewGuid().ToString("N");
        AssertTrue(!InstanceActivation.TryRequest(name), "nobody listens");
        int opened = 0;
        using (new InstanceActivation(name, () => Interlocked.Increment(ref opened)))
        {
            for (int i = 1; i <= 2; i++)
            {
                AssertTrue(InstanceActivation.TryRequest(name), "delivered");
                await WaitAsync(() => Volatile.Read(ref opened) == i, "opened");
            }
        }

        AssertTrue(!InstanceActivation.TryRequest(name), "stopped listening");
    }

    private static async Task AutoStart_IsOffUntilChosenAndRemovable()
    {
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        AutoStart autoStart = host.Services.GetRequiredService<AutoStart>();
        PreferencesStore preferences = host.Services.GetRequiredService<PreferencesStore>();
        ControlSettingsViewModel Open() => new(preferences, host.Policy, autoStart, _ => true);
        string run = host.RegistryPath + @"\Run";
        string? Value()
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(run);
            return key?.GetValue("CueBlind") as string;
        }

        ControlSettingsViewModel model = Open();
        AssertTrue(!model.StartWithWindows && model.Save() && Value() is null, "saving other settings registers nothing");
        model.StartWithWindows = true;
        AssertTrue(model.Save(), "saved");
        AssertEqual("\"C:\\Test Folder\\CueBlind.Agent.exe\" --background", Value()!, "quoted path, without a window");
        AssertTrue(Open().StartWithWindows, "shown again");

        // Turned off in Task Manager: CueBlind says so and does not override it.
        string approved = host.RegistryPath + @"\Explorer\StartupApproved\Run";
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(approved))
        {
            key.SetValue("CueBlind", new byte[] { 3, 0, 0, 0 });
        }

        model = Open();
        AssertTrue(!model.StartWithWindows, "blocked by Windows");
        model.StartWithWindows = true;
        AssertTrue(model.Save() && model.Message.Contains("작업 관리자", StringComparison.Ordinal), "explained");
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(approved))
        {
            AssertEqual(3, ((byte[])key.GetValue("CueBlind")!)[0], "not overridden");
            key.SetValue("CueBlind", new byte[] { 2, 0, 0, 0 });
        }

        model = Open();
        model.StartWithWindows = false;
        AssertTrue(model.Save() && Value() is null, "entry removed");

        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(run))
        {
            key.SetValue("CueBlind", "\"C:\\Other\\CueBlind.Agent.exe\" --background");
        }

        AssertTrue(!autoStart.IsEnabled, "another copy is not this one");
    }

    internal static async Task RunOnUiThreadAsync(Func<Task> test)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    await test();
                    done.SetResult();
                }
                catch (Exception ex)
                {
                    done.SetException(ex);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
                }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task;
        thread.Join();
    }

    private static async Task WaitAsync(Func<bool> condition, string context)
    {
        for (int i = 0; !condition(); i++)
        {
            AssertTrue(i < 500, context);
            await Task.Delay(10);
        }
    }
}
