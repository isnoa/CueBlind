using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CueBlind.Agent;
using CueBlind.Agent.Logging;
using CueBlind.Agent.Modules.Obs;
using CueBlind.Agent.Providers;
using CueBlind.Agent.Runtime;
using CueBlind.Agent.Services;
using CueBlind.Agent.Settings;
using CueBlind.Agent.UI;
using CueBlind.Contracts.Policy;
using CueBlind.Contracts.Protection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using static CueBlind.Obs.Tests.Program;

namespace CueBlind.Obs.Tests;

internal static class ObsSetupTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return (nameof(Setup_SavedSettingsWorkWithoutRestart), Setup_SavedSettingsWorkWithoutRestart);
        yield return (nameof(Setup_ChangedSettingsReplaceOpenConnection), Setup_ChangedSettingsReplaceOpenConnection);
        yield return (nameof(Setup_NothingIsSavedWhenObsRejects), Setup_NothingIsSavedWhenObsRejects);
        yield return (nameof(Setup_SaveFailureIsReported), Setup_SaveFailureIsReported);
        yield return (nameof(Setup_NeverLosesWhatHasToBeUndone), Setup_NeverLosesWhatHasToBeUndone);
        yield return (nameof(Setup_RemoveClearsEverythingButKeepsScene), Setup_RemoveClearsEverythingButKeepsScene);
        yield return (nameof(ViewModel_WarnsAndNeverPreselectsScene), ViewModel_WarnsAndNeverPreselectsScene);
        yield return (nameof(ViewModel_ListsWhatCanBeExcluded), ViewModel_ListsWhatCanBeExcluded);
        yield return (nameof(ViewModel_ShowsTheSavedChoicesWhenOpenedAgain), ViewModel_ShowsTheSavedChoicesWhenOpenedAgain);
        yield return (nameof(ViewModel_RejectsInvalidPortWithoutConnecting), ViewModel_RejectsInvalidPortWithoutConnecting);
        yield return (nameof(Windows_LoadAndBind), Windows_LoadAndBind);
    }

    private static async Task Setup_SavedSettingsWorkWithoutRestart()
    {
        await using var server = new MockObsServer();
        await using var host = await HostFixture.StartAsync();
        AssertEqual(0, host.Policy.Policy.Allowlist.Targets.Count, "no target before the user saves");

        ObsSaveResult result = await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy");
        AssertTrue(
            result is
            {
                IsCurrentScene: false, HasTransitionOverride: false, StudioModeEnabled: false,
                ContentProblems.Count: 0, NothingToProtect.Count: 0,
            },
            "no warnings");
        AssertEqual("Camera", server.CurrentScene, "saving never switches the scene");
        AssertTrue(host.Policy.Status.Details.Contains("obs_privacy_scene_inactive:camera"), "status refreshed");
        AssertTrue(!host.Policy.Policy.IsPictureEnabled(), "saving does not turn protection on");

        AssertEqual(ProtectionState.Protected, await host.SetVideoAsync(true), "protected without restart");
        AssertEqual("Privacy", server.CurrentScene, "privacy scene");

        AssertTrue(
            !File.ReadAllText(host.ObsPath).Contains(MockObsServer.Password, StringComparison.Ordinal)
                && !File.ReadAllText(host.SettingsPath).Contains(MockObsServer.Password, StringComparison.Ordinal),
            "password is in no file");
        SettingsLoadResult reloaded = new SettingsStore(host.SettingsPath).Load();
        AssertEqual(
            "obs_camera,obs_screen",
            string.Join(',', reloaded.Settings.Allowlist.Targets.Select(target => target.TargetId).Order()),
            "targets persisted");
        AssertEqual(0, Directory.GetFiles(host.Root, "*.tmp").Length, "no temporary files left");
    }

    private static async Task Setup_ChangedSettingsReplaceOpenConnection()
    {
        await using var first = new MockObsServer();
        await using var second = new MockObsServer { Scenes = { "Break" } };
        await using var host = await HostFixture.StartAsync();
        await host.Setup.SaveAsync(first.Port, MockObsServer.Password, "Privacy");
        await host.SetVideoAsync(true);

        // The stored password is reused when none is typed.
        await host.Setup.SaveAsync(second.Port, null, "Break");
        AssertTrue(host.Policy.Status.PictureState() != ProtectionState.Protected, "old confirmation dropped");
        AssertEqual(2, host.Policy.Policy.Allowlist.Targets.Count, "targets replaced, not duplicated");
        AssertEqual(ProtectionState.Protected, await host.SetVideoAsync(true), "new scene protected");
        AssertEqual("Break", second.CurrentScene, "new OBS switched");
        AssertEqual("Privacy", first.CurrentScene, "old OBS untouched");
    }

    private static async Task Setup_NothingIsSavedWhenObsRejects()
    {
        await using var server = new MockObsServer();
        await using var host = await HostFixture.StartAsync();
        await AssertSetupFailsAsync(
            ObsDetailCodes.PasswordMissing, () => host.Setup.SaveAsync(server.Port, null, "Privacy"));
        await AssertSetupFailsAsync(
            ObsDetailCodes.AuthenticationFailed, () => host.Setup.SaveAsync(server.Port, "wrong", "Privacy"));
        await AssertSetupFailsAsync(
            ObsDetailCodes.SceneNotFound,
            () => host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Missing"));
        AssertTrue(host.Credentials.Password is null, "password not stored");
        AssertTrue(!File.Exists(host.ObsPath), "settings not stored");
        AssertEqual(0, host.Policy.Policy.Allowlist.Targets.Count, "target not registered");
    }

    private static async Task Setup_SaveFailureIsReported()
    {
        await using var server = new MockObsServer();
        await using var host = await HostFixture.StartAsync();
        Directory.CreateDirectory(host.ObsPath);
        await AssertSetupFailsAsync(
            ObsDetailCodes.SettingsSaveFailed,
            () => host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy"));
        AssertEqual(0, host.Policy.Policy.Allowlist.Targets.Count, "target not registered");
        AssertEqual(0, Directory.GetFiles(host.Root, "obs.json*.tmp").Length, "no temporary files left");
        Directory.Delete(host.ObsPath);
    }

    private static async Task Setup_NeverLosesWhatHasToBeUndone()
    {
        await using var server = new MockObsServer();
        await using var host = await HostFixture.StartAsync();
        Task<ObsSaveResult> SaveAsync(string scene, bool audio, ObsVideoMethod method) =>
            host.Setup.SaveAsync(server.Port, MockObsServer.Password, scene, audio, method);

        await SaveAsync("Privacy", true, ObsVideoMethod.SwitchScene);
        await host.SetAudioAsync(true);
        await AssertSetupFailsAsync(
            ObsDetailCodes.ProtectionActive, () => SaveAsync("Privacy", false, ObsVideoMethod.SwitchScene));
        await host.SetAudioAsync(false);
        AssertTrue(server.Inputs.Values.All(input => input.Muted != true), "microphones restored");
        await SaveAsync("Privacy", false, ObsVideoMethod.SwitchScene);

        await host.SetVideoAsync(true);
        await AssertSetupFailsAsync(
            ObsDetailCodes.ProtectionActive, () => SaveAsync("Privacy", false, ObsVideoMethod.HideSources));
        await AssertSetupFailsAsync(
            ObsDetailCodes.ProtectionActive, () => SaveAsync("Camera", false, ObsVideoMethod.SwitchScene));
        // Anything else can still be changed while protection is on.
        await SaveAsync("Privacy", true, ObsVideoMethod.SwitchScene);
        await host.SetVideoAsync(false);
        AssertEqual("Camera", server.CurrentScene, "scene restored");
        await SaveAsync("", true, ObsVideoMethod.HideSources);
    }

    private static async Task Setup_RemoveClearsEverythingButKeepsScene()
    {
        await using var server = new MockObsServer();
        await using var host = await HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy");
        await host.SetVideoAsync(true);

        await host.Setup.RemoveAsync();
        AssertEqual("Privacy", server.CurrentScene, "camera not exposed");
        AssertTrue(host.Credentials.Password is null, "password removed");
        AssertTrue(!File.Exists(host.ObsPath), "settings removed");
        AssertEqual(0, host.Policy.Policy.Allowlist.Targets.Count, "target removed");
        AssertTrue(!host.Policy.Policy.IsPictureEnabled(), "selection off");
        AssertEqual(ProtectionState.Unavailable, host.Policy.Status.PictureState(), "not shown as protected");
        AssertTrue(
            host.Policy.Status.Details.Contains(ProtectionProviderDetailCodes.NotConfigured(MediaChannel.Camera)),
            "not configured");
        await host.Setup.RemoveAsync();
    }

    private static async Task ViewModel_WarnsAndNeverPreselectsScene()
    {
        await using var server = new MockObsServer();
        await using var host = await HostFixture.StartAsync();
        var model = new ObsSettingsViewModel(host.Setup) { PortText = server.Port.ToString() };
        AssertTrue(!model.CanSave && !model.CanRemove && model.IsIdle, "nothing to save or remove");

        await model.LoadScenesAsync("wrong");
        AssertEqual(ProtectionStatusPresenter.DescribeObsDetail(ObsDetailCodes.AuthenticationFailed), model.Message, "reason");
        AssertTrue(model.IsIdle, "usable after a failure");

        await model.LoadScenesAsync(MockObsServer.Password);
        AssertTrue(model.Scenes.SequenceEqual(server.Scenes), "scenes listed");
        AssertTrue(model.SelectedScene is null && !model.CanSave, "user must choose");

        model.SelectedScene = "Camera";
        server.TransitionOverride = "Stinger";
        server.StudioMode = true;
        await model.SaveAsync(MockObsServer.Password);
        AssertEqual(4, model.Message.Split(Environment.NewLine).Length, "saved with three warnings");
        AssertTrue(model.CanRemove, "can remove after saving");

        var reopened = new ObsSettingsViewModel(host.Setup);
        AssertEqual("Camera", reopened.SelectedScene, "saved scene shown");
        AssertEqual(server.Port.ToString(), reopened.PortText, "saved port shown");
        server.Scenes.Remove("Camera");
        await reopened.LoadScenesAsync("");
        AssertTrue(reopened.SelectedScene is null, "deleted scene is no longer selected");

        await reopened.RemoveAsync();
        AssertTrue(!reopened.CanRemove && reopened.Scenes.Count == 0, "cleared");
    }

    private static async Task ViewModel_ListsWhatCanBeExcluded()
    {
        await using var server = new MockObsServer();
        server.SceneItems["Camera"] =
            [new ObsSceneItem("Webcam", "dshow_input", false, true, 1), new ObsSceneItem("Display", "monitor_capture", false, true, 2)];
        server.Inputs["Avatar"] = ("game_capture", null);
        server.Inputs["Display"] = ("monitor_capture", null);
        await using var host = await HostFixture.StartAsync();
        static string Show(IEnumerable<SourceChoice> choices) => string.Join(
            ", ", choices.OrderBy(choice => choice.Name).Select(choice => $"{choice.Name}/{choice.Kind}/{choice.IsProtected}"));

        var model = new ObsSettingsViewModel(host.Setup) { PortText = server.Port.ToString(), HideSources = true, MuteMicrophones = true };
        AssertEqual(0, model.CameraSources.Count + model.ScreenSources.Count + model.AudioSources.Count, "nothing known yet");
        await model.LoadScenesAsync(MockObsServer.Password);
        AssertEqual("Webcam/카메라/True", Show(model.CameraSources), "everything is protected by default");
        AssertEqual("Avatar/게임 캡처/True, Display/화면 캡처/True", Show(model.ScreenSources), "screen");
        AssertEqual("Mic/마이크/True, Webcam/카메라/True", Show(model.AudioSources), "no computer sound");

        model.ScreenSources.Single(choice => choice.Name == "Avatar").IsProtected = false;
        model.AudioSources.Single(choice => choice.Name == "Webcam").IsProtected = false;
        await model.SaveAsync(MockObsServer.Password);
        AssertTrue(
            model.Message.StartsWith("저장했습니다.", StringComparison.Ordinal) && !model.Message.Contains(Environment.NewLine),
            "nothing but the result when there is nothing to warn about");
        AssertEqual("Avatar/게임 캡처/False, Display/화면 캡처/True", Show(model.ScreenSources), "the list shows what was saved");

        // Another scene collection: the choice stays, and what is new is protected.
        server.Inputs.Remove("Avatar", out _);
        server.Inputs["Hand cam"] = ("dshow_input", false);
        var reopened = new ObsSettingsViewModel(host.Setup);
        AssertEqual("Avatar/막지 않음/False", Show(reopened.ScreenSources), "saved exceptions");
        await reopened.LoadScenesAsync("");
        AssertEqual("Avatar/지금 OBS에 없음/False, Hand cam/카메라/True, Webcam/카메라/True", Show(reopened.CameraSources), "camera");
        AssertEqual("Avatar/지금 OBS에 없음/False, Display/화면 캡처/True", Show(reopened.ScreenSources), "what is gone may be either");
        AssertEqual("Hand cam/카메라/True, Mic/마이크/True, Webcam/카메라/False", Show(reopened.AudioSources), "audio");

        foreach (SourceChoice choice in reopened.CameraSources.Concat(reopened.ScreenSources))
        {
            choice.IsProtected = false;
        }

        await reopened.SaveAsync("");
        AssertTrue(
            reopened.Message.StartsWith("저장하지 못했습니다.", StringComparison.Ordinal) && reopened.Message.Contains("하나 이상"),
            "protection without a source is not saved");
        AssertEqual("Avatar", string.Join(',', host.Setup.LoadSettings()!.KeepVisible), "previous choice kept");
        await reopened.RemoveAsync();
        AssertEqual(0, reopened.CameraSources.Count + reopened.ScreenSources.Count + reopened.AudioSources.Count, "removed");
    }

    private static async Task ViewModel_ShowsTheSavedChoicesWhenOpenedAgain()
    {
        var server = new MockObsServer();
        server.Inputs["Avatar"] = ("game_capture", null);
        server.Inputs["Display"] = ("monitor_capture", null);
        await using var host = await HostFixture.StartAsync();
        static string Show(IEnumerable<SourceChoice> choices) => string.Join(
            ", ", choices.OrderBy(choice => choice.Name).Select(choice => $"{choice.Name}/{choice.IsProtected}"));

        var first = new ObsSettingsViewModel(host.Setup) { PortText = server.Port.ToString() };
        await first.ShowSavedAsync();
        AssertEqual(0, server.Connections, "OBS is not asked before the user set it up");

        // Saved without loading the lists first.
        first.HideSources = true;
        first.MuteMicrophones = true;
        await first.SaveAsync(MockObsServer.Password);
        AssertEqual("Avatar/True, Display/True", Show(first.ScreenSources), "listed after saving");
        first.ScreenSources.Single(choice => choice.Name == "Avatar").IsProtected = false;
        await first.SaveAsync("");

        var reopened = new ObsSettingsViewModel(host.Setup);
        await reopened.ShowSavedAsync();
        AssertEqual("Webcam/True", Show(reopened.CameraSources), "camera as saved");
        AssertEqual("Avatar/False, Display/True", Show(reopened.ScreenSources), "screen as saved");
        AssertEqual("Mic/True, Webcam/True", Show(reopened.AudioSources), "audio as saved");
        AssertTrue(reopened.Message.Length == 0 && reopened.IsIdle, "nothing to say");

        await server.DisposeAsync();
        var offline = new ObsSettingsViewModel(host.Setup);
        await offline.ShowSavedAsync();
        AssertTrue(offline.Message.EndsWith("저장한 설정은 그대로입니다.", StringComparison.Ordinal), "OBS closed");
        AssertEqual("Avatar/False", Show(offline.ScreenSources), "the exceptions are still known");
        AssertTrue(offline.EmptyListHint.StartsWith("지금은 모두 막습니다.", StringComparison.Ordinal), "empty audio list explained");
        AssertTrue(offline.IsIdle && offline.CanSave, "usable");

        SourceChoice avatar = offline.ScreenSources.Single();
        var changed = new List<string?>();
        avatar.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        AssertEqual("막지 않음", avatar.Kind, "saved as left out");
        avatar.IsProtected = true;
        AssertTrue(avatar.Kind.Length == 0 && changed.Contains(nameof(SourceChoice.Kind)), "no longer said once it is checked");
        await offline.SaveAsync("");
        AssertEqual(
            "저장하지 못했습니다. " + ProtectionStatusPresenter.DescribeObsDetail(ObsDetailCodes.NotReachable),
            offline.Message,
            "told that nothing was saved");
        AssertEqual("Avatar", string.Join(',', host.Setup.LoadSettings()!.KeepVisible), "nothing saved without OBS");
    }

    private static async Task ViewModel_RejectsInvalidPortWithoutConnecting()
    {
        await using var server = new MockObsServer();
        await using var host = await HostFixture.StartAsync();
        var model = new ObsSettingsViewModel(host.Setup);
        AssertEqual("4455", model.PortText, "OBS default");
        foreach (string port in new[] { "", "0", "65536", "-1", "44a", " 4455", "99999999999" })
        {
            model.PortText = port;
            await model.LoadScenesAsync(MockObsServer.Password);
            AssertTrue(model.Message.StartsWith("포트는", StringComparison.Ordinal), $"'{port}' rejected");
        }

        AssertEqual(0, server.Connections, "never connected");
    }

    private static async Task Windows_LoadAndBind()
    {
        await using var server = new MockObsServer();
        await using var host = await HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy");
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var main = host.Services.GetRequiredService<MainWindow>();
                AssertTrue(((Button)main.FindName("ObsSettingsButton")).IsEnabled, "settings button enabled");
                ObsSettingsWindow window = host.Services.GetRequiredService<Func<ObsSettingsWindow>>()();
                var content = (FrameworkElement)window.Content;
                content.Measure(new Size(480, 800));
                content.Arrange(new Rect(content.DesiredSize));
                content.UpdateLayout();
                AssertEqual(server.Port.ToString(), ((TextBox)window.FindName("PortBox")).Text, "port bound");
                AssertEqual("Privacy", (string)((ComboBox)window.FindName("SceneBox")).SelectedItem, "scene bound");
                var mute = (CheckBox)window.FindName("MuteBox");
                AssertTrue(mute.IsChecked == false, "audio protection is off by default");
                mute.IsChecked = true;
                AssertTrue(((ObsSettingsViewModel)window.DataContext).MuteMicrophones, "mute choice bound");
                AssertTrue(((RadioButton)window.FindName("SwitchSceneButton")).IsChecked == true, "scene method by default");
                ((RadioButton)window.FindName("HideSourcesButton")).IsChecked = true;
                AssertTrue(((ObsSettingsViewModel)window.DataContext).HideSources, "method bound");
                AssertTrue(!((ComboBox)window.FindName("SceneBox")).IsEnabled, "no scene needed to hide sources");
                foreach (string box in new[] { "CameraBox", "ScreenBox" })
                {
                    AssertTrue(((CheckBox)window.FindName(box)).IsChecked == true, $"{box}: protected by default");
                    ((CheckBox)window.FindName(box)).IsChecked = false;
                }

                AssertTrue(
                    window.DataContext is ObsSettingsViewModel { ProtectCamera: false, ProtectScreen: false }, "choices bound");
                var password = (PasswordBox)window.FindName("PasswordInput");
                var mark = (TextBlock)window.FindName("StoredPasswordMark");
                AssertEqual("", password.Password, "stored password never shown");
                AssertTrue(mark.Visibility == Visibility.Visible && mark.Text.All(sign => sign == '*'), "but marked as saved");
                password.Password = "new";
                AssertTrue(mark.Visibility == Visibility.Collapsed, "no mark over a typed password");
                password.Clear();
                AssertTrue(mark.Visibility == Visibility.Visible, "marked again");
                window.Close();
                ObsSettingsWindow again = host.Services.GetRequiredService<Func<ObsSettingsWindow>>()();
                again.Left = -9000;
                again.ShowActivated = false;
                again.Show();
                AssertTrue(((RadioButton)again.FindName("SwitchSceneButton")).IsChecked == true, "method shown each time it is opened");
                again.Close();
                AssertTrue(((Button)main.FindName("ControlSettingsButton")).IsEnabled, "shortcut button enabled");
                ControlSettingsWindow control = host.Services.GetRequiredService<Func<ControlSettingsWindow>>()();
                var controlContent = (FrameworkElement)control.Content;
                controlContent.Measure(new Size(480, 800));
                controlContent.Arrange(new Rect(controlContent.DesiredSize));
                controlContent.UpdateLayout();
                AssertEqual("없음", ((TextBox)control.FindName("HotkeyBox")).Text, "no shortcut by default");
                var positions = (ListBox)control.FindName("PositionBox");
                AssertEqual("위", ((PositionChoice)positions.SelectedItem).Name, "position bound");
                AssertEqual(
                    "왼쪽 위, 위, 오른쪽 위, 왼쪽, 가운데, 오른쪽, 왼쪽 아래, 아래, 오른쪽 아래",
                    string.Join(", ", positions.Items.Cast<PositionChoice>().Select(choice =>
                        AutomationProperties.GetName(positions.ItemContainerGenerator.ContainerFromItem(choice)))),
                    "nine named parts");
                foreach (string box in new[] { "AutoCameraBox", "AutoScreenBox", "AutoAudioBox" })
                {
                    AssertTrue(((CheckBox)control.FindName(box)).IsChecked == true, "automatic by default");
                }

                control.Close();
                AssertTrue(((Button)main.FindName("BrowserButton")).IsEnabled, "browser button enabled");
                BrowserWindow browsers = host.Services.GetRequiredService<Func<BrowserWindow>>()();
                browsers.Left = -9000;
                browsers.ShowActivated = false;
                browsers.Show();
                browsers.UpdateLayout();
                var list = (ItemsControl)browsers.FindName("List");
                AssertEqual(((BrowserViewModel)browsers.DataContext).Rows.Count, list.Items.Count, "browsers bound");
                browsers.Close();
                main.Close();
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

    private static async Task AssertSetupFailsAsync(string detail, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (ObsSetupException ex)
        {
            AssertEqual(detail, ex.Detail, "failure detail");
            return;
        }

        throw new InvalidDataException($"expected {detail}, but the call succeeded");
    }

    internal sealed class HostFixture : IAsyncDisposable
    {
        private AgentHostRuntime _runtime;

        private HostFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "CueBlind-Obs-Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            _runtime = CreateRuntime();
        }

        private AgentHostRuntime CreateRuntime()
        {
            return AgentHostRuntime.Create(
                AgentRuntimeOptions.Create(SettingsPath, Path.Combine(Root, "agent.log")),
                services =>
                {
                    services.AddSingleton<IObsCredentialStore>(Credentials);
                    services.AddObsProtection();
                    services.AddSingleton(new AutoStart(@"C:\Test Folder\CueBlind.Agent.exe", RegistryPath));
                    services.AddSingleton(provider => new NamedPipeAgentServer(
                        provider.GetRequiredService<IPolicyExecutionService>(),
                        provider.GetRequiredService<ISafeAgentLogger>(),
                        provider.GetRequiredService<ProtectionProviderCoordinator>(),
                        PipeName));
                });
        }

        public string Root { get; }

        public string PipeName => "CueBlind.Obs.SetupTest." + Path.GetFileName(Root);

        public string SettingsPath => Path.Combine(Root, "settings.json");

        public string ObsPath => Path.Combine(Root, "obs.json");

        public string RestorePath => Path.Combine(Root, "obs-restore.json");

        /// <summary>Never the key Windows reads.</summary>
        public string RegistryPath => @"Software\CueBlind.Tests\" + Path.GetFileName(Root);

        public FakeCredentials Credentials { get; } = new() { Password = null };

        public IServiceProvider Services => _runtime.Services;

        public ObsSetupService Setup => Services.GetRequiredService<ObsSetupService>();

        public IPolicyExecutionService Policy => Services.GetRequiredService<IPolicyExecutionService>();

        public static async Task<HostFixture> StartAsync()
        {
            var fixture = new HostFixture();
            await fixture._runtime.StartAsync();
            return fixture;
        }

        /// <summary>Closes CueBlind and starts it again with the same files.</summary>
        public async Task RestartAsync(Action? whileStopped = null)
        {
            await _runtime.StopAsync();
            whileStopped?.Invoke();
            _runtime = CreateRuntime();
            await _runtime.StartAsync();
        }

        public async Task<ProtectionState> SetVideoAsync(bool enabled) =>
            (await Task.WhenAll(SetCameraAsync(enabled), SetScreenAsync(enabled)))
                .FirstOrDefault(state => state != ProtectionState.Protected, ProtectionState.Protected);

        public async Task<ProtectionState> SetCameraAsync(bool enabled) =>
            (await SetAsync(ObsSetupService.CameraTargetId, enabled)).Camera.State;

        public async Task<ProtectionState> SetScreenAsync(bool enabled) =>
            (await SetAsync(ObsSetupService.ScreenTargetId, enabled)).Screen.State;

        public async Task<ProtectionState> SetAudioAsync(bool enabled) =>
            (await SetAsync(ObsSetupService.AudioTargetId, enabled)).Audio.State;

        /// <summary>Uses the registered target, as the pipe server does for a popup request.</summary>
        private async Task<ProtectionStatus> SetAsync(string targetId, bool enabled)
        {
            AssertTrue(Policy.Policy.Allowlist.TryGet(targetId, out ProtectionTarget? target), "target registered");
            Policy.SetChannelSelection(target!.Channel, enabled);
            ProtectionStatus status = await Services.GetRequiredService<ProtectionProviderCoordinator>()
                .ApplyAsync(target.Channel, target, enabled);
            Policy.RefreshStatus();
            return status;
        }

        public async ValueTask DisposeAsync()
        {
            await _runtime.StopAsync();
            Directory.Delete(Root, recursive: true);
            Registry.CurrentUser.DeleteSubKeyTree(RegistryPath, throwOnMissingSubKey: false);
        }
    }
}
