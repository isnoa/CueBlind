using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows.Input;
using CueBlind.Agent.Logging;
using CueBlind.Agent.Providers;
using CueBlind.Agent.Runtime;
using CueBlind.Agent.Services;
using CueBlind.Agent.Settings;
using CueBlind.Agent.UI;
using CueBlind.Contracts.Ipc;
using CueBlind.Contracts.Policy;
using CueBlind.Contracts.Protection;
using CueBlind.NativeHost;
using CueBlind.NativeHost.Pipe;
using CueBlind.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CueBlind.Agent.Tests;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--hold-mutex")
        {
            return RunMutexHolder(args[1]);
        }

        if (args.Length == 2 && args[0] == "--pipe-server")
        {
            return await RunPipeServerChildAsync(args[1]);
        }

        var tests = new List<(string Name, Func<Task> Run)>
        {
            (nameof(SettingsStore_MissingFileUsesDefaults), SettingsStore_MissingFileUsesDefaults),
            (nameof(SettingsStore_SaveAndLoadRoundTrip), SettingsStore_SaveAndLoadRoundTrip),
            (nameof(SettingsStore_InvalidAndUnsupportedFilesUseDefaultsWithoutOverwrite), SettingsStore_InvalidAndUnsupportedFilesUseDefaultsWithoutOverwrite),
            (nameof(SettingsStore_UpgradesTheVideoChoice), SettingsStore_UpgradesTheVideoChoice),
            (nameof(SettingsStore_OversizedAndIoErrorFilesUseDefaults), SettingsStore_OversizedAndIoErrorFilesUseDefaults),
            (nameof(SettingsStore_SaveIoErrorIsHandled), SettingsStore_SaveIoErrorIsHandled),
            (nameof(PolicyService_UnreadableSettingsAreNeverReplaced), PolicyService_UnreadableSettingsAreNeverReplaced),
            (nameof(SingleInstanceGuard_BlocksDuplicateAndReleasesOnDispose), SingleInstanceGuard_BlocksDuplicateAndReleasesOnDispose),
            (nameof(SingleInstanceGuard_CrossProcessDuplicateAndAbandonedRecovery), SingleInstanceGuard_CrossProcessDuplicateAndAbandonedRecovery),
            (nameof(SafeLogging_NeverWritesSecretsOrExceptionMessages), SafeLogging_NeverWritesSecretsOrExceptionMessages),
            (nameof(SafeLogging_RotatesLogFileAtSizeLimit), SafeLogging_RotatesLogFileAtSizeLimit),
            (nameof(HostRuntime_StartStopLifecycleAndUiState), HostRuntime_StartStopLifecycleAndUiState),
            (nameof(HostRuntime_ServiceInitializationFailureIsLoggedAndSurfaced), HostRuntime_ServiceInitializationFailureIsLoggedAndSurfaced),
            (nameof(PolicyExecutionService_SeparatesPolicyRequestFromActualStatus), PolicyExecutionService_SeparatesPolicyRequestFromActualStatus),
            (nameof(PolicyExecutionService_FutureVersionFileIsNotOverwritten), PolicyExecutionService_FutureVersionFileIsNotOverwritten),
            (nameof(PolicyExecutionService_RefreshStatusFailureDowngradesSafely), PolicyExecutionService_RefreshStatusFailureDowngradesSafely),
            (nameof(PolicyExecutionService_IndependentChannelStatusAndUiLabels), PolicyExecutionService_IndependentChannelStatusAndUiLabels),
            (nameof(PolicyExecutionService_FailingStatusProviderFailsInitialization), PolicyExecutionService_FailingStatusProviderFailsInitialization),
            (nameof(ProtectionStatusPresenter_DistinguishesAllStatesAndExplicitDisabledChannels), ProtectionStatusPresenter_DistinguishesAllStatesAndExplicitDisabledChannels),
            (nameof(NamedPipeAgentServer_PipeNameUsesSidSessionAndSchemaVersion), NamedPipeAgentServer_PipeNameUsesSidSessionAndSchemaVersion),
            (nameof(NamedPipeAgentServer_AclOnlyAllowsCurrentUser), NamedPipeAgentServer_AclOnlyAllowsCurrentUser),
            (nameof(NamedPipeAgentServer_HandlesValidRequestAndStopsCleanly), NamedPipeAgentServer_HandlesValidRequestAndStopsCleanly),
            (nameof(NamedPipeAgentServer_RejectsInvalidDirectionAndMalformedMessages), NamedPipeAgentServer_RejectsInvalidDirectionAndMalformedMessages),
            (nameof(NamedPipeAgentServer_ProtectionSetUsesPolicyServiceAndProviderStatus), NamedPipeAgentServer_ProtectionSetUsesPolicyServiceAndProviderStatus),
            (nameof(NamedPipeAgentServer_DefaultSettingsRejectProtectionSetAndKeepAllowlistEmpty), NamedPipeAgentServer_DefaultSettingsRejectProtectionSetAndKeepAllowlistEmpty),
            (nameof(NamedPipeAgentServer_TellsAnOldExtensionToUpdate), NamedPipeAgentServer_TellsAnOldExtensionToUpdate),
            (nameof(NamedPipeAgentServer_RejectsChannelMismatchForRegisteredTarget), NamedPipeAgentServer_RejectsChannelMismatchForRegisteredTarget),
            (nameof(NamedPipeAgentServer_RejectsDuplicateAndSupportsConcurrentConnections), NamedPipeAgentServer_RejectsDuplicateAndSupportsConcurrentConnections),
            (nameof(NamedPipeAgentServer_StopsWithMultipleActiveConnectionsAndRestarts), NamedPipeAgentServer_StopsWithMultipleActiveConnectionsAndRestarts),
            (nameof(NamedPipeAgentServer_StopWithCancelledWaitTokenStillCleansUpAndRestarts), NamedPipeAgentServer_StopWithCancelledWaitTokenStillCleansUpAndRestarts),
            (nameof(NamedPipeAgentServer_ConcurrentStopCallsShareSingleShutdown), NamedPipeAgentServer_ConcurrentStopCallsShareSingleShutdown),
            (nameof(NamedPipeAgentServer_ConcurrentStopAndDisposeAsyncWaitForShutdown), NamedPipeAgentServer_ConcurrentStopAndDisposeAsyncWaitForShutdown),
            (nameof(NamedPipeAgentServer_ConcurrentDisposeCallsWaitForShutdown), NamedPipeAgentServer_ConcurrentDisposeCallsWaitForShutdown),
            (nameof(NamedPipeAgentServer_StopCleanupExceptionStillReleasesResourcesAndAllowsRestart), NamedPipeAgentServer_StopCleanupExceptionStillReleasesResourcesAndAllowsRestart),
            (nameof(WindowsNamedPipeServerFactory_CreatesCurrentUserPipeAndRejectsDuplicateFirstInstance), WindowsNamedPipeServerFactory_CreatesCurrentUserPipeAndRejectsDuplicateFirstInstance),
            (nameof(WindowsNamedPipeServerFactory_RejectsInvalidArgumentsAndNullSecurity), WindowsNamedPipeServerFactory_RejectsInvalidArgumentsAndNullSecurity),
            (nameof(WindowsNamedPipeServerFactory_NativeSecurityAttributesLayoutIsCorrect), WindowsNamedPipeServerFactory_NativeSecurityAttributesLayoutIsCorrect),
            (nameof(WindowsNamedPipeAgentServer_CrossProcessRoundTripAndRestart), WindowsNamedPipeAgentServer_CrossProcessRoundTripAndRestart),
            (nameof(HostRuntime_PipeServerHostedServiceStartsAndStops), HostRuntime_PipeServerHostedServiceStartsAndStops),
            (nameof(HostRuntime_ProtectionSetThroughCoordinatorAndFakeProvider), HostRuntime_ProtectionSetThroughCoordinatorAndFakeProvider),
            (nameof(NamedPipeAgentServer_ProtectionSetRejectsAutomaticModeBeforeProvider), NamedPipeAgentServer_ProtectionSetRejectsAutomaticModeBeforeProvider),
            (nameof(NamedPipeAgentServer_ProtectionSetApplyFailureIsFailClosed), NamedPipeAgentServer_ProtectionSetApplyFailureIsFailClosed),
            (nameof(NamedPipeAgentServer_ProtectionSetVerifyFailureIsFailClosed), NamedPipeAgentServer_ProtectionSetVerifyFailureIsFailClosed),
            (nameof(NamedPipeAgentServer_ProtectionSetTimeoutQuarantinesChannel), NamedPipeAgentServer_ProtectionSetTimeoutQuarantinesChannel),
            (nameof(NamedPipeAgentServer_ProtectionSetDeactivationIsAppliedAndVerified), NamedPipeAgentServer_ProtectionSetDeactivationIsAppliedAndVerified),
            (nameof(NamedPipeAgentServer_UnconfirmedDeactivationNeverKeepsProtected), NamedPipeAgentServer_UnconfirmedDeactivationNeverKeepsProtected),
            (nameof(NamedPipeAgentServer_FailedDeactivationIsFailClosed), NamedPipeAgentServer_FailedDeactivationIsFailClosed),
            (nameof(NamedPipeAgentServer_ProtectionSetRejectsUnregisteredAndMismatchBeforeProvider), NamedPipeAgentServer_ProtectionSetRejectsUnregisteredAndMismatchBeforeProvider),
            (nameof(NamedPipeAgentServer_ConcurrentChannelSelectionsAreNotLost), NamedPipeAgentServer_ConcurrentChannelSelectionsAreNotLost),
            (nameof(NamedPipeAgentServer_NewRequestRecoversQuarantineAfterTimedOutApplyEnds), NamedPipeAgentServer_NewRequestRecoversQuarantineAfterTimedOutApplyEnds),
        };

        tests.AddRange(ProviderCoreTests.GetTests());
        int failed = 0;
        foreach (var (name, run) in tests)
        {
            try
            {
                await run();
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        Console.WriteLine($"{tests.Count - failed} passed, {failed} failed, {tests.Count} total");
        return failed == 0 ? 0 : 1;
    }

    private static Task SettingsStore_MissingFileUsesDefaults()
    {
        using var workspace = new TempWorkspace();
        var store = new SettingsStore(Path.Combine(workspace.Path, "settings.json"));
        SettingsLoadResult result = store.Load();

        AssertEqual(SettingsLoadStatus.Missing, result.Status, "missing status");
        AssertEqual(ProtectionMode.Manual, result.Settings.Mode, "default mode");
        AssertTrue(!result.Settings.AudioProtectionEnabled, "default audio off");
        AssertTrue(!result.Settings.CameraProtectionEnabled, "default video off");
        AssertEqual(0, result.Settings.Allowlist.Targets.Count, "default allowlist empty");
        AssertTrue(!File.Exists(store.SettingsPath), "missing file is not created by load");
        return Task.CompletedTask;
    }

    private static Task SettingsStore_SaveAndLoadRoundTrip()
    {
        using var workspace = new TempWorkspace();
        string path = Path.Combine(workspace.Path, "nested", "settings.json");
        var store = new SettingsStore(path);
        ProtectionAllowlist allowlist = ProtectionAllowlist.Create(
        [
            ProtectionTarget.Create("obs_profile", "obs64.exe", "obs.scene.privacy", MediaChannel.Audio),
            ProtectionTarget.Create("obs_video", "obs64.exe", "obs.filter.video_privacy", MediaChannel.Camera),
        ]);
        AgentSettings settings = AgentSettings.Create(
            ProtectionMode.Automatic,
            cameraProtectionEnabled: false,
            screenProtectionEnabled: false,
            audioProtectionEnabled: true,
            allowlist);

        SettingsSaveResult save = store.TrySave(settings);
        AssertEqual(SettingsSaveStatus.Saved, save.Status, "save status");
        AssertTrue(File.Exists(path), "settings file created");

        SettingsLoadResult load = store.Load();
        AssertEqual(SettingsLoadStatus.Loaded, load.Status, "load status");
        AssertEqual(settings.Version, load.Settings.Version, "version preserved");
        AssertEqual(settings.Mode, load.Settings.Mode, "mode preserved");
        AssertEqual(settings.AudioProtectionEnabled, load.Settings.AudioProtectionEnabled, "audio preserved");
        AssertEqual(settings.CameraProtectionEnabled, load.Settings.CameraProtectionEnabled, "video preserved");
        AssertEqual(2, load.Settings.Allowlist.Targets.Count, "allowlist count preserved");
        AssertTrue(
            settings.Allowlist.Targets.SequenceEqual(load.Settings.Allowlist.Targets),
            "allowlist entries preserved");

        string json = File.ReadAllText(path);
        AssertTrue(json.Contains("\"settingsVersion\": 2", StringComparison.Ordinal), "version stored");
        AssertTrue(!json.Contains("password", StringComparison.OrdinalIgnoreCase), "no password field stored");
        AssertTrue(!json.Contains("token", StringComparison.OrdinalIgnoreCase), "no token field stored");
        return Task.CompletedTask;
    }

    private static Task SettingsStore_InvalidAndUnsupportedFilesUseDefaultsWithoutOverwrite()
    {
        using var workspace = new TempWorkspace();
        string path = Path.Combine(workspace.Path, "settings.json");
        var store = new SettingsStore(path);

        string[] invalidContents =
        {
            "{not-json",
            """{"settingsVersion":1,"protectionMode":"manual","audioProtectionEnabled":true,"videoProtectionEnabled":false,"allowedTargets":[],"password":"secret"}""",
            """{"settingsVersion":1,"protectionMode":"\ud800","audioProtectionEnabled":true,"videoProtectionEnabled":false,"allowedTargets":[]}""",
            """{"settingsVersion":1,"protectionMode":"manual","audioProtectionEnabled":"true","videoProtectionEnabled":false,"allowedTargets":[]}""",
            """{"settingsVersion":1,"protectionMode":"manual","audioProtectionEnabled":true,"videoProtectionEnabled":false,"allowedTargets":[],"allowedTargets":[]}""",
            """{"settingsVersion":1,"protectionMode":"manual","audioProtectionEnabled":true,"videoProtectionEnabled":false,"allowedTargets":[{"targetId":"a","applicationId":"app","mediaPath":"path","channel":"audio"},{"targetId":"a","applicationId":"app2","mediaPath":"path2","channel":"audio"}]}""",
        };

        foreach (string content in invalidContents)
        {
            File.WriteAllText(path, content);
            SettingsLoadResult result = store.Load();
            AssertEqual(SettingsLoadStatus.Invalid, result.Status, "invalid settings status");
            AssertEqual(AgentSettings.Default, result.Settings, "invalid settings fallback");
            AssertEqual(content, File.ReadAllText(path), "invalid file preserved");
        }

        string futureContent =
            """{"settingsVersion":3,"protectionMode":"automatic","audioProtectionEnabled":true,"videoProtectionEnabled":true,"allowedTargets":[]}""";
        File.WriteAllText(path, futureContent);
        SettingsLoadResult future = store.Load();
        AssertEqual(SettingsLoadStatus.UnsupportedVersion, future.Status, "future version status");
        AssertEqual(AgentSettings.Default, future.Settings, "future version fallback");
        AssertEqual(futureContent, File.ReadAllText(path), "future file preserved");
        return Task.CompletedTask;
    }

    private static Task SettingsStore_UpgradesTheVideoChoice()
    {
        using var workspace = new TempWorkspace();
        var store = new SettingsStore(Path.Combine(workspace.Path, "settings.json"));
        foreach (bool video in new[] { true, false })
        {
            File.WriteAllText(
                store.SettingsPath,
                $$"""{"settingsVersion":1,"protectionMode":"automatic","audioProtectionEnabled":{{(video ? "false" : "true")}},"videoProtectionEnabled":{{(video ? "true" : "false")}},"allowedTargets":[{"targetId":"obs_profile","applicationId":"obs64.exe","mediaPath":"obs.program_scene","channel":"video"},{"targetId":"obs_microphones","applicationId":"obs64.exe","mediaPath":"obs.microphones","channel":"audio"}]}""");
            SettingsLoadResult result = store.Load();
            AssertEqual(SettingsLoadStatus.Loaded, result.Status, "earlier version read");
            AssertEqual(video, result.Settings.CameraProtectionEnabled, "the choice counts for the camera");
            AssertEqual(video, result.Settings.ScreenProtectionEnabled, "and for the screen");
            AssertEqual(!video, result.Settings.AudioProtectionEnabled, "audio unchanged");
            AssertEqual(
                "obs_camera Camera,obs_microphones Audio,obs_screen Screen",
                string.Join(',', result.Settings.Allowlist.Targets.Select(target => $"{target.TargetId} {target.Channel}").Order()),
                "both can be turned on without setting up OBS again");
            AssertEqual(SettingsSaveStatus.Saved, store.TrySave(result.Settings).Status, "saved in the new form");
            AssertEqual(result.Settings.Allowlist.Targets.Count, store.Load().Settings.Allowlist.Targets.Count, "read again");
        }

        // Fields of one version are not accepted in the other.
        File.WriteAllText(
            store.SettingsPath,
            """{"settingsVersion":2,"protectionMode":"manual","audioProtectionEnabled":true,"videoProtectionEnabled":true,"allowedTargets":[]}""");
        AssertEqual(SettingsLoadStatus.Invalid, store.Load().Status, "mixed versions");
        return Task.CompletedTask;
    }

    private static Task SettingsStore_OversizedAndIoErrorFilesUseDefaults()
    {
        using var workspace = new TempWorkspace();
        string oversizedPath = Path.Combine(workspace.Path, "oversized.json");
        string oversizedContent = new(' ', SettingsStore.MaxSettingsFileBytes + 1);
        File.WriteAllText(oversizedPath, oversizedContent);
        var oversizedStore = new SettingsStore(oversizedPath);
        SettingsLoadResult oversized = oversizedStore.Load();
        AssertEqual(SettingsLoadStatus.Invalid, oversized.Status, "oversized settings rejected");
        AssertEqual(AgentSettings.Default, oversized.Settings, "oversized settings fallback");
        AssertEqual(oversizedContent, File.ReadAllText(oversizedPath), "oversized file preserved");

        string lockedPath = Path.Combine(workspace.Path, "locked.json");
        File.WriteAllText(lockedPath, "{}");
        using (var lockStream = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var lockedStore = new SettingsStore(lockedPath);
            SettingsLoadResult locked = lockedStore.Load();
            AssertEqual(SettingsLoadStatus.IoError, locked.Status, "locked settings file reports IO error");
            AssertEqual(AgentSettings.Default, locked.Settings, "locked settings fallback");
        }

        return Task.CompletedTask;
    }

    private static async Task PolicyService_UnreadableSettingsAreNeverReplaced()
    {
        const string Content =
            """{"settingsVersion":1,"protectionMode":"manual","audioProtectionEnabled":false,"videoProtectionEnabled":true,"allowedTargets":[{"targetId":"a","applicationId":"app","mediaPath":"path","channel":"video"}]}""";
        using var workspace = new TempWorkspace();
        string path = Path.Combine(workspace.Path, "settings.json");
        File.WriteAllText(path, Content);
        var service = new PolicyExecutionService(
            new SettingsStore(path), new UnavailableProtectionStatusProvider(), new RecordingLogger());
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            service.Initialize();
        }

        service.SetMode(ProtectionMode.Automatic);
        AssertEqual(Content, File.ReadAllText(path), "settings that could not be read are kept");

        // A backup or virus scanner holds the file only for a moment.
        var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Task release = Task.Delay(100).ContinueWith(_ => held.Dispose());
        AssertEqual(SettingsLoadStatus.Loaded, new SettingsStore(path).Load().Status, "read again");
        await release;
    }

    private static Task SettingsStore_SaveIoErrorIsHandled()
    {
        using var workspace = new TempWorkspace();
        string directoryPath = Path.Combine(workspace.Path, "directory-as-file");
        Directory.CreateDirectory(directoryPath);
        var store = new SettingsStore(directoryPath);

        SettingsSaveResult result = store.TrySave(AgentSettings.Default);
        AssertEqual(SettingsSaveStatus.IoError, result.Status, "save to directory path fails safely");
        AssertEqual(SettingsSaveStatus.InvalidSettings, store.TrySave(null!).Status, "null settings rejected");
        return Task.CompletedTask;
    }

    private static Task SingleInstanceGuard_BlocksDuplicateAndReleasesOnDispose()
    {
        string name = "Local\\CueBlind.Agent.Test." + Guid.NewGuid().ToString("N");
        using var first = new SingleInstanceGuard(name);
        AssertTrue(first.TryAcquire(), "first acquisition succeeds");
        AssertTrue(first.Acquired, "first guard is acquired");

        using var second = new SingleInstanceGuard(name);
        AssertTrue(!second.TryAcquire(), "duplicate acquisition fails");
        AssertTrue(!second.Acquired, "second guard is not acquired");

        first.Dispose();
        using var third = new SingleInstanceGuard(name);
        AssertTrue(third.TryAcquire(), "acquisition succeeds after release");
        AssertTrue(!third.RecoveredAbandonedMutex, "normal release is not abandoned");
        return Task.CompletedTask;
    }

    private static int RunMutexHolder(string name)
    {
        using var guard = new SingleInstanceGuard(name);
        if (!guard.TryAcquire())
        {
            Console.WriteLine("FAILED");
            return 2;
        }

        Console.WriteLine("ACQUIRED");
        Console.Out.Flush();
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    private static Task SingleInstanceGuard_CrossProcessDuplicateAndAbandonedRecovery()
    {
        string name = "Local\\CueBlind.Agent.CrossProcessTest." + Guid.NewGuid().ToString("N");
        string processPath = Environment.ProcessPath
            ?? throw new TestFailureException("process path unavailable");

        var startInfo = new ProcessStartInfo
        {
            FileName = processPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
        };

        if (string.Equals(
            Path.GetFileNameWithoutExtension(processPath),
            "dotnet",
            StringComparison.OrdinalIgnoreCase))
        {
            startInfo.ArgumentList.Add(typeof(Program).Assembly.Location);
        }

        startInfo.ArgumentList.Add("--hold-mutex");
        startInfo.ArgumentList.Add(name);

        using var child = new Process { StartInfo = startInfo };
        bool childStarted = false;
        try
        {
            childStarted = child.Start();
            AssertTrue(childStarted, "child mutex holder started");
            string? handshake = child.StandardOutput.ReadLine();
            AssertEqual("ACQUIRED", handshake, "child acquired named mutex");

            using var duplicate = new SingleInstanceGuard(name);
            AssertTrue(!duplicate.TryAcquire(), "cross-process duplicate acquisition fails");

            // Keep a handle open so the named mutex object survives the child process termination
            // and retains its abandoned state for the next acquisition attempt.
            using var watcher = new Mutex(initiallyOwned: false, name: name);

            child.Kill(entireProcessTree: true);
            AssertTrue(child.WaitForExit(5000), "child process terminated without releasing mutex");

            using var recovered = new SingleInstanceGuard(name);
            AssertTrue(recovered.TryAcquire(), "mutex reacquired after owner abandoned it");
            AssertTrue(recovered.RecoveredAbandonedMutex, "abandoned mutex recovery detected");
            return Task.CompletedTask;
        }
        finally
        {
            if (childStarted)
            {
                try
                {
                    if (!child.HasExited)
                    {
                        child.Kill(entireProcessTree: true);
                        child.WaitForExit(5000);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    Debug.WriteLine($"CueBlind test child cleanup failed: {ex.GetType().Name}");
                }
            }
        }
    }

    private static async Task SafeLogging_NeverWritesSecretsOrExceptionMessages()
    {
        using var workspace = new TempWorkspace();
        string logPath = Path.Combine(workspace.Path, "logs", "agent.log");
        var provider = new JsonLineFileLoggerProvider(logPath);
        using ILoggerFactory factory = LoggerFactory.Create(builder =>
        {
            builder.ClearProviders();
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(provider);
        });

        ILogger logger = factory.CreateLogger("TestCategory");
        logger.LogError(
            new InvalidOperationException("token=exception-secret"),
            "raw message password={Password}",
            "message-secret");
        var safeLogger = new SafeAgentLogger(factory.CreateLogger<SafeAgentLogger>());
        safeLogger.Info("password=hunter2");
        safeLogger.Info("hunter2");
        safeLogger.Info(new string('a', 65));
        safeLogger.Info(SafeLogEvents.HostStarted);
        safeLogger.Error(SafeLogEvents.HostStartFailed, new InvalidOperationException("token=abc123"));
        factory.Dispose();

        string contents = File.ReadAllText(logPath);
        AssertTrue(!contents.Contains("hunter2", StringComparison.Ordinal), "event secret not logged");
        AssertTrue(!contents.Contains("password=", StringComparison.Ordinal), "raw event code not logged");
        AssertTrue(!contents.Contains("message-secret", StringComparison.Ordinal), "message parameter not logged");
        AssertTrue(!contents.Contains("exception-secret", StringComparison.Ordinal), "exception message not logged");
        AssertTrue(!contents.Contains("abc123", StringComparison.Ordinal), "second exception message not logged");
        AssertTrue(contents.Contains("agent.invalid_event", StringComparison.Ordinal), "invalid event normalized");
        AssertTrue(!contents.Contains(new string('a', 65), StringComparison.Ordinal), "oversized event code not logged");
        AssertTrue(contents.Contains("agent.host.started", StringComparison.Ordinal), "safe event logged");
        AssertTrue(contents.Contains("System.InvalidOperationException", StringComparison.Ordinal), "exception type logged");
        AssertTrue(!contents.Contains("agent.unclassified", StringComparison.Ordinal), "uncontrolled internal log skipped");
        foreach (string eventCode in PipeRejectionEventCodes)
        {
            AssertTrue(SafeLogEvents.IsKnown(eventCode), $"safe rejection event is allowlisted: {eventCode}");
        }
        AssertTrue(!SafeLogEvents.IsKnown("agent.pipe.request_rejected"), "ambiguous legacy rejection event is no longer allowlisted");

        string[] lines = contents.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string line in lines)
        {
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            AssertTrue(root.TryGetProperty("timestampUtc", out _), "structured timestamp");
            AssertTrue(root.TryGetProperty("level", out _), "structured level");
            AssertTrue(root.TryGetProperty("event", out _), "structured event");
            AssertTrue(!root.TryGetProperty("message", out _), "raw message field absent");
        }
    }

    private static Task SafeLogging_RotatesLogFileAtSizeLimit()
    {
        using var workspace = new TempWorkspace();
        string logPath = Path.Combine(workspace.Path, "logs", "agent.log");
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        File.WriteAllBytes(logPath, new byte[JsonLineFileLoggerProvider.MaxLogFileBytes]);

        var provider = new JsonLineFileLoggerProvider(logPath);
        using (ILoggerFactory factory = LoggerFactory.Create(builder =>
        {
            builder.ClearProviders();
            builder.SetMinimumLevel(LogLevel.Information);
            builder.AddProvider(provider);
        }))
        {
            var safeLogger = new SafeAgentLogger(factory.CreateLogger<SafeAgentLogger>());
            safeLogger.Info(SafeLogEvents.HostStarted);
        }

        string rotatedPath = logPath + ".1";
        AssertTrue(File.Exists(rotatedPath), "oversized log rotated");
        AssertEqual(
            JsonLineFileLoggerProvider.MaxLogFileBytes,
            new FileInfo(rotatedPath).Length,
            "rotated file contains previous content");
        AssertTrue(new FileInfo(logPath).Length > 0, "new log file written");
        AssertTrue(
            new FileInfo(logPath).Length < JsonLineFileLoggerProvider.MaxLogFileBytes,
            "new log file is bounded");
        AssertTrue(
            File.ReadAllText(logPath).Contains(SafeLogEvents.HostStarted, StringComparison.Ordinal),
            "new log contains current event");
        return Task.CompletedTask;
    }

    private static async Task HostRuntime_StartStopLifecycleAndUiState()
    {
        using var workspace = new TempWorkspace();
        string settingsPath = Path.Combine(workspace.Path, "settings.json");
        string logPath = Path.Combine(workspace.Path, "logs", "agent.log");
        AgentRuntimeOptions options = AgentRuntimeOptions.Create(settingsPath, logPath);

        (AgentHostRuntime runtime, _) = CreateHostRuntimeWithUniquePipe(options);
        await runtime.StartAsync();

        IPolicyExecutionService policyService = runtime.Services.GetRequiredService<IPolicyExecutionService>();
        AssertTrue(policyService.IsInitialized, "policy service initialized by host");
        AssertEqual(ProtectionMode.Manual, policyService.Policy.Mode, "default policy mode");
        AssertEqual(ProtectionState.Unavailable, policyService.Status.Overall, "default overall unavailable");
        AssertEqual(ProtectionState.Unavailable, policyService.Status.Audio.State, "default audio unavailable");
        AssertEqual(ProtectionState.Unavailable, policyService.Status.Camera.State, "default video unavailable");
        AssertTrue(
            policyService.Status.Details.Contains(ProtectionProviderDetailCodes.NotConfigured(MediaChannel.Audio)),
            "audio not configured detail");
        AssertTrue(
            policyService.Status.Details.Contains(ProtectionProviderDetailCodes.NotConfigured(MediaChannel.Camera)),
            "video not configured detail");

        AgentStatusViewModel viewModel = runtime.Services.GetRequiredService<AgentStatusViewModel>();
        AssertEqual("단축키: 없음, 자동 보호: 카메라·화면·오디오", viewModel.ControlText, "ui automatic protection");
        AssertEqual("비활성", viewModel.Audio.State, "ui audio explicit disabled");
        AssertEqual("비활성", viewModel.Camera.State, "ui video explicit disabled");
        AssertEqual("설정이 필요합니다", viewModel.Overall.State, "ui asks for the setup first");

        await runtime.StopAsync();
        await runtime.StopAsync();

        string log = File.ReadAllText(logPath);
        AssertTrue(log.Contains("agent.host.starting", StringComparison.Ordinal), "start event logged");
        AssertTrue(log.Contains("agent.host.started", StringComparison.Ordinal), "started event logged");
        AssertTrue(log.Contains("agent.settings.missing_defaults", StringComparison.Ordinal), "missing settings event logged");
        AssertTrue(log.Contains("agent.policy.initialized", StringComparison.Ordinal), "policy init event logged");
        AssertTrue(log.Contains("agent.host.stopping", StringComparison.Ordinal), "stopping event logged");
        AssertTrue(log.Contains("agent.host.stopped", StringComparison.Ordinal), "stopped event logged");
    }

    private static async Task HostRuntime_ServiceInitializationFailureIsLoggedAndSurfaced()
    {
        using var workspace = new TempWorkspace();
        string logPath = Path.Combine(workspace.Path, "logs", "agent.log");
        AgentRuntimeOptions options = AgentRuntimeOptions.Create(
            Path.Combine(workspace.Path, "settings.json"),
            logPath);

        (AgentHostRuntime runtime, _) = CreateHostRuntimeWithUniquePipe(
            options,
            services => services.AddHostedService<FailingHostedService>());

        await AssertThrowsAsync<InvalidOperationException>(
            () => runtime.StartAsync(),
            "failing hosted service surfaces startup failure");
        await runtime.StopAsync();

        string log = File.ReadAllText(logPath);
        AssertTrue(log.Contains("agent.host.start_failed", StringComparison.Ordinal), "startup failure logged");
        AssertTrue(log.Contains("System.InvalidOperationException", StringComparison.Ordinal), "failure type logged");
        AssertTrue(!log.Contains("password=do-not-log", StringComparison.Ordinal), "exception message secret not logged");
    }

    private static Task PolicyExecutionService_SeparatesPolicyRequestFromActualStatus()
    {
        using var workspace = new TempWorkspace();
        string settingsPath = Path.Combine(workspace.Path, "settings.json");
        var store = new SettingsStore(settingsPath);
        ProtectionAllowlist allowlist = ProtectionAllowlist.Create(
        [
            ProtectionTarget.Create("obs_profile", "obs64.exe", "obs.scene.privacy", MediaChannel.Audio),
        ]);
        AgentSettings saved = AgentSettings.Create(
            ProtectionMode.Automatic,
            cameraProtectionEnabled: false,
            screenProtectionEnabled: false,
            audioProtectionEnabled: true,
            allowlist);
        AssertEqual(SettingsSaveStatus.Saved, store.TrySave(saved).Status, "seed settings");

        var logger = new RecordingLogger();
        var service = new PolicyExecutionService(store, new UnavailableProtectionStatusProvider(), logger);
        service.Initialize();

        int stateChangedCount = 0;
        service.StateChanged += (_, _) => stateChangedCount++;

        SensitiveContextDetection detection = SensitiveContextDetection.Create(
            "https://example.test",
            new SensitiveContextSignals(true, true, false));
        PolicyDecision decision = service.EvaluateSensitiveContext(detection, "obs_profile");
        AssertTrue(decision.TargetAllowed, "allowlisted target");
        AssertTrue(decision.AudioProtectionRequested, "automatic audio request");
        AssertTrue(!decision.CameraProtectionRequested, "video remains independent/off");
        AssertEqual(ProtectionState.Unavailable, service.Status.Overall, "policy request does not become protected");
        AssertEqual(ProtectionState.Unavailable, service.Status.Audio.State, "audio request status remains unavailable");

        service.SetChannelSelection(MediaChannel.Camera, true);
        service.SetChannelSelection(MediaChannel.Audio, false);
        AssertTrue(stateChangedCount > 0, "policy change raised state changed");
        AssertTrue(!service.Policy.AudioProtectionEnabled, "audio policy updated independently");
        AssertTrue(service.Policy.CameraProtectionEnabled, "video policy updated independently");
        AssertEqual(ProtectionState.Unavailable, service.Status.Overall, "policy update leaves actual status separate");

        SettingsLoadResult reloaded = store.Load();
        AssertEqual(SettingsLoadStatus.Loaded, reloaded.Status, "persisted settings load");
        AssertEqual(ProtectionMode.Automatic, reloaded.Settings.Mode, "mode persisted");
        AssertTrue(!reloaded.Settings.AudioProtectionEnabled, "audio preference persisted");
        AssertTrue(reloaded.Settings.CameraProtectionEnabled, "video preference persisted");
        AssertTrue(logger.Events.Contains("INFO:" + SafeLogEvents.PolicyUpdated), "policy update logged safely");
        return Task.CompletedTask;
    }

    private static Task PolicyExecutionService_FutureVersionFileIsNotOverwritten()
    {
        using var workspace = new TempWorkspace();
        string settingsPath = Path.Combine(workspace.Path, "settings.json");
        string futureContent =
            """{"settingsVersion":3,"protectionMode":"automatic","audioProtectionEnabled":true,"videoProtectionEnabled":true,"allowedTargets":[]}""";
        File.WriteAllText(settingsPath, futureContent);

        var store = new SettingsStore(settingsPath);
        var logger = new RecordingLogger();
        var service = new PolicyExecutionService(store, new UnavailableProtectionStatusProvider(), logger);
        service.Initialize();
        service.SetChannelSelection(MediaChannel.Camera, false);
        service.SetChannelSelection(MediaChannel.Audio, true);
        service.SetMode(ProtectionMode.Automatic);

        AssertEqual(futureContent, File.ReadAllText(settingsPath), "future version file is not overwritten by policy updates");
        AssertTrue(
            logger.Events.Contains("WARN:" + SafeLogEvents.SettingsSaveBlockedUnsupportedVersion),
            "blocked save is logged safely");

        string invalidContent = "{broken";
        File.WriteAllText(settingsPath, invalidContent);
        var recoveryLogger = new RecordingLogger();
        var recoveryService = new PolicyExecutionService(
            store,
            new UnavailableProtectionStatusProvider(),
            recoveryLogger);
        recoveryService.Initialize();
        recoveryService.SetChannelSelection(MediaChannel.Camera, false);
        recoveryService.SetChannelSelection(MediaChannel.Audio, true);
        SettingsLoadResult recovered = store.Load();
        AssertEqual(SettingsLoadStatus.Loaded, recovered.Status, "corrupt file recovered after explicit policy save");
        AssertTrue(recovered.Settings.AudioProtectionEnabled, "recovered settings contain policy change");
        return Task.CompletedTask;
    }

    private static Task PolicyExecutionService_RefreshStatusFailureDowngradesSafely()
    {
        using var workspace = new TempWorkspace();
        var store = new SettingsStore(Path.Combine(workspace.Path, "settings.json"));
        var protectedStatus = ProtectionStatus.Create(
            ProtectionObservation.Confirmed(ProtectionState.Protected),
            ProtectionObservation.Confirmed(ProtectionState.Protected),
            ProtectionObservation.Confirmed(ProtectionState.Protected),
            Array.Empty<string>());
        var provider = new SwitchableStatusProvider(protectedStatus);
        var logger = new RecordingLogger();
        var service = new PolicyExecutionService(store, provider, logger);
        service.Initialize();
        AssertEqual(ProtectionState.Protected, service.Status.Overall, "initial protected status");

        provider.Fail = true;
        service.RefreshStatus();

        AssertTrue(service.Status.Overall != ProtectionState.Protected, "refreshed status cannot stay protected");
        AssertEqual(ProtectionState.Unavailable, service.Status.Overall, "refresh failure downgrades to unavailable");
        AssertEqual(ProtectionState.Unavailable, service.Status.Audio.State, "audio downgraded");
        AssertEqual(ProtectionState.Unavailable, service.Status.Camera.State, "video downgraded");
        AssertTrue(
            service.Status.Details.Contains("status_refresh_failed", StringComparer.Ordinal),
            "refresh failure detail present");
        AssertTrue(
            logger.Events.Contains("ERROR:" + SafeLogEvents.StatusRefreshFailed),
            "refresh failure logged safely");
        return Task.CompletedTask;
    }

    private static Task PolicyExecutionService_IndependentChannelStatusAndUiLabels()
    {
        using var workspace = new TempWorkspace();
        var store = new SettingsStore(Path.Combine(workspace.Path, "settings.json"));
        var statusProvider = new FixedStatusProvider(
            ProtectionStatus.Create(
                ProtectionObservation.Unconfirmed(ProtectionState.Unavailable),
                ProtectionObservation.Unconfirmed(ProtectionState.Unavailable),
                ProtectionObservation.Confirmed(ProtectionState.Protected),
                ["video_output_unavailable"]));
        var logger = new RecordingLogger();
        var service = new PolicyExecutionService(store, statusProvider, logger);
        service.Initialize();

        AssertEqual(ProtectionState.Protected, service.Status.Audio.State, "audio independent protected");
        AssertEqual(ProtectionState.Unavailable, service.Status.Camera.State, "video independent unavailable");
        AssertEqual(ProtectionState.PartiallyProtected, service.Status.Overall, "overall partially protected");

        var viewModel = new AgentStatusViewModel(
            service, new PreferencesStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "none.json")));
        AssertEqual(new ChannelStatus("오디오", "보호 중 (확인됨)", null, OverlayTone.Protected), viewModel.Audio, "audio protected");
        AssertEqual(new ChannelStatus("카메라", "사용 불가", null, OverlayTone.Warning), viewModel.Camera, "video unavailable");

        int changed = 0;
        viewModel.PropertyChanged += (_, _) => changed++;
        service.SetChannelSelection(MediaChannel.Camera, true);
        service.SetChannelSelection(MediaChannel.Audio, true);
        AssertTrue(changed > 0, "view model refreshes on policy change");
        viewModel.Dispose();
        return Task.CompletedTask;
    }

    private static Task PolicyExecutionService_FailingStatusProviderFailsInitialization()
    {
        using var workspace = new TempWorkspace();
        var store = new SettingsStore(Path.Combine(workspace.Path, "settings.json"));
        var service = new PolicyExecutionService(store, new FailingStatusProvider(), new RecordingLogger());

        AssertThrows<InvalidOperationException>(() => service.Initialize(), "provider failure surfaces");
        AssertTrue(!service.IsInitialized, "service remains uninitialized after failure");
        return Task.CompletedTask;
    }

    private static Task ProtectionStatusPresenter_DistinguishesAllStatesAndExplicitDisabledChannels()
    {
        string[] labels =
        [
            ProtectionStatusPresenter.DescribeState(ProtectionState.Protected),
            ProtectionStatusPresenter.DescribeState(ProtectionState.PartiallyProtected),
            ProtectionStatusPresenter.DescribeState(ProtectionState.AttentionRequired),
            ProtectionStatusPresenter.DescribeState(ProtectionState.Unavailable),
            ProtectionStatusPresenter.DescribeState(ProtectionState.Unknown),
        ];
        AssertEqual(labels.Length, labels.Distinct(StringComparer.Ordinal).Count(), "all states have distinct labels");

        ChannelStatus disabledAudio = ProtectionStatusPresenter.DescribeChannel(
            ProtectionState.Unavailable,
            [ProtectionProviderDetailCodes.NotConfigured(MediaChannel.Audio), ProtectionProviderDetailCodes.NotConfigured(MediaChannel.Camera)],
            MediaChannel.Audio);
        ChannelStatus disabledVideo = ProtectionStatusPresenter.DescribeChannel(
            ProtectionState.Unavailable,
            [ProtectionProviderDetailCodes.NotConfigured(MediaChannel.Audio), ProtectionProviderDetailCodes.NotConfigured(MediaChannel.Camera)],
            MediaChannel.Camera);
        AssertTrue(disabledAudio is { State: "비활성", Note: not null }, "audio explicitly disabled");
        AssertTrue(disabledVideo is { State: "비활성", Note: not null }, "video explicitly disabled");

        ChannelStatus unavailableNotDisabled = ProtectionStatusPresenter.DescribeChannel(
            ProtectionState.Unavailable,
            ["video_output_unavailable"],
            MediaChannel.Camera);
        AssertEqual("사용 불가", unavailableNotDisabled.State, "generic unavailable is distinct from not configured");
        AssertEqual(
            "꺼짐",
            ProtectionStatusPresenter.DescribeChannel(
                ProtectionState.AttentionRequired, ["audio_protection_disabled_by_user"], MediaChannel.Audio).State,
            "audio disabled by user label");
        AssertEqual(
            "사용자 확인 필요",
            ProtectionStatusPresenter.DescribeChannel(
                ProtectionState.AttentionRequired, ["audio_protection_disabled_by_user"], MediaChannel.Camera).State,
            "audio disabled detail does not relabel video");

        // The window: protection that is only turned off is no problem, one that was lost is.
        ProtectionStatus live = ProtectionStatus.Create(
            ProtectionObservation.Unconfirmed(ProtectionState.AttentionRequired),
            ProtectionObservation.Unconfirmed(ProtectionState.AttentionRequired),
            ProtectionObservation.Unconfirmed(ProtectionState.AttentionRequired),
            ["obs_microphone_live", "obs_sources_left_hidden:camera", "obs_sources_not_blocked:screen"]);
        ProtectionPolicy Policy(bool enabled) => ProtectionPolicy.Create(
            ProtectionMode.Manual,
            enabled,
            enabled,
            enabled,
            ProtectionAllowlist.Create(
            [
                ProtectionTarget.Create("obs_microphones", "obs", "microphones", MediaChannel.Audio),
                ProtectionTarget.Create("obs_camera", "obs", "camera", MediaChannel.Camera),
                ProtectionTarget.Create("obs_screen", "obs", "screen", MediaChannel.Screen),
            ]));
        ChannelStatus off = ProtectionStatusPresenter.DescribeOverall(Policy(false), live, new Hotkey(ModifierKeys.None, Key.F8));
        AssertTrue(off is { State: "보호 꺼짐", Tone: OverlayTone.Neutral } && off.Note!.Contains("F8"), "off with the way to turn it on");
        AssertEqual(
            new ChannelStatus("오디오", "꺼짐", null, OverlayTone.Neutral),
            ProtectionStatusPresenter.DescribeChannel(Policy(false), live, MediaChannel.Audio),
            "off needs no reason");
        AssertTrue(
            ProtectionStatusPresenter.DescribeChannel(Policy(false), live, MediaChannel.Camera) is { State: "꺼짐", Note: not null },
            "what the user has to do stays visible");
        AssertEqual(
            new ChannelStatus("화면", "꺼짐", null, OverlayTone.Neutral),
            ProtectionStatusPresenter.DescribeChannel(Policy(false), live, MediaChannel.Screen),
            "each channel shows only its own details");
        AssertTrue(
            ProtectionStatusPresenter.DescribeChannel(Policy(true), live, MediaChannel.Screen)
                is { State: "막지 않음", Note: not null, Tone: OverlayTone.Neutral },
            "what the user lets through is neither protected nor a problem");
        AssertEqual(
            OverlayTone.Warning,
            ProtectionStatusPresenter.DescribeOverall(Policy(true), live, null).Tone,
            "lost protection is a warning");
        AssertTrue(
            ProtectionStatusPresenter.DescribeChannel(Policy(true), live, MediaChannel.Audio) is { State: "사용자 확인 필요", Note: not null },
            "and says why");
        return Task.CompletedTask;
    }

    private static Task NamedPipeAgentServer_PipeNameUsesSidSessionAndSchemaVersion()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier sid = identity.User ?? throw new TestFailureException("current user SID unavailable");
        int sessionId = Process.GetCurrentProcess().SessionId;
        string expected = $"CueBlind.Agent.{sid.Value}.s{sessionId}.v{ProtocolConstants.CurrentSchemaVersion}";

        AssertEqual(expected, NamedPipeAgentServer.ResolveCurrentPipeName(), "current pipe name");
        AssertEqual(
            expected,
            NamedPipeAgentServer.BuildPipeName(sid.Value, sessionId, ProtocolConstants.CurrentSchemaVersion),
            "explicit pipe name");
        AssertThrows<ArgumentException>(
            () => NamedPipeAgentServer.BuildPipeName("", sessionId, 1),
            "empty SID rejected");
        AssertThrows<ArgumentException>(
            () => NamedPipeAgentServer.BuildPipeName("not-a-sid", sessionId, 1),
            "invalid SID rejected");
        AssertThrows<ArgumentOutOfRangeException>(
            () => NamedPipeAgentServer.BuildPipeName(sid.Value, -1, 1),
            "negative session rejected");
        AssertThrows<ArgumentOutOfRangeException>(
            () => NamedPipeAgentServer.BuildPipeName(sid.Value, sessionId, 0),
            "non-positive schema version rejected");
        return Task.CompletedTask;
    }

    private static Task NamedPipeAgentServer_AclOnlyAllowsCurrentUser()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier sid = identity.User ?? throw new TestFailureException("current user SID unavailable");
        PipeSecurity security = NamedPipeAgentServer.CreatePipeSecurityForUser(sid);
        AuthorizationRuleCollection rules = security.GetAccessRules(
            includeExplicit: true,
            includeInherited: true,
            targetType: typeof(SecurityIdentifier));

        AssertEqual(1, rules.Count, "single ACL rule");
        var rule = (PipeAccessRule)rules[0]!;
        AssertTrue(rule.IdentityReference is SecurityIdentifier ruleSid && ruleSid.Equals(sid), "ACL applies to current user SID only");
        AssertEqual(AccessControlType.Allow, rule.AccessControlType, "ACL rule allows");
        AssertTrue((rule.PipeAccessRights & PipeAccessRights.ReadWrite) == PipeAccessRights.ReadWrite, "ACL grants read/write");
        AssertTrue((rule.PipeAccessRights & PipeAccessRights.CreateNewInstance) == PipeAccessRights.CreateNewInstance, "ACL grants create instance");
        IdentityReference? owner = security.GetOwner(typeof(SecurityIdentifier));
        AssertTrue(owner is SecurityIdentifier ownerSid && ownerSid.Equals(sid), "ACL owner is the current user SID");
        return Task.CompletedTask;
    }

    private static async Task NamedPipeAgentServer_HandlesValidRequestAndStopsCleanly()
    {
        using var workspace = new TempWorkspace();
        (PolicyExecutionService service, _, RecordingLogger logger) = CreatePipePolicyService(
            Path.Combine(workspace.Path, "settings.json"));
        string pipeName = UniquePipeName();
        var server = new NamedPipeAgentServer(service, logger, pipeName);
        await server.StartAsync();
        try
        {
            using NamedPipeClientStream client = await ConnectClientAsync(pipeName);
            ProtocolMessage response = await SendAndReceiveAsync(client, CreateSensitiveMessage("req-pipe-1"));

            AssertTrue(response is ProtectionStatusMessage, "status response type");
            var status = (ProtectionStatusMessage)response;
            AssertEqual("req-pipe-1", status.RequestId, "request ID preserved");
            AssertEqual(ProtectionState.Unavailable, status.Overall, "actual provider unavailable");
            AssertEqual(ProtectionState.Unavailable, status.Audio, "audio unavailable");
            AssertEqual(ProtectionState.Unavailable, status.Camera, "video unavailable");
            AssertTrue(status.Details.Contains(ProtectionProviderDetailCodes.NotConfigured(MediaChannel.Audio)), "audio detail");
            AssertTrue(status.Details.Contains(ProtectionProviderDetailCodes.NotConfigured(MediaChannel.Camera)), "video detail");
            AssertEqual(0, CountPipeRejectionEvents(logger), "valid sensitive context request is not rejected");
        }
        finally
        {
            await server.StopAsync();
            await server.DisposeAsync();
        }

        using var restarted = new NamedPipeAgentServer(service, logger, pipeName);
        await restarted.StartAsync();
        await restarted.StopAsync();
    }

    private static async Task NamedPipeAgentServer_RejectsInvalidDirectionAndMalformedMessages()
    {
        using var workspace = new TempWorkspace();
        (PolicyExecutionService service, _, RecordingLogger logger) = CreatePipePolicyService(
            Path.Combine(workspace.Path, "settings.json"));
        string pipeName = UniquePipeName();
        await using var server = new NamedPipeAgentServer(service, logger, pipeName);
        await server.StartAsync();

        using NamedPipeClientStream client = await ConnectClientAsync(pipeName);

        ProtectionStatusMessage wrongDirection = ProtectionStatusMessage.Create(
            "req-wrong-direction",
            ProtectionStatus.Create(
                ProtectionObservation.Unconfirmed(ProtectionState.Unavailable),
                ProtectionObservation.Unconfirmed(ProtectionState.Unavailable),
                ProtectionObservation.Unconfirmed(ProtectionState.Unavailable)));
        ProtocolMessage directionResponse = await SendAndReceiveAsync(client, wrongDirection);
        AssertTrue(directionResponse is ProtocolErrorMessage, "wrong direction rejected");
        var directionError = (ProtocolErrorMessage)directionResponse;
        AssertEqual(ProtocolErrorCode.UnknownMessageType, directionError.Code, "wrong direction error code");
        AssertEqual("req-wrong-direction", directionError.RequestId, "wrong direction request ID preserved");
        AssertTrue(HasPipeRejectionEvent(logger, SafeLogEvents.PipeRequestUnexpectedDirection), "wrong direction logs unexpected_direction");

        await TransportFraming.WriteFrameAsync(client, Encoding.UTF8.GetBytes("{"));
        byte[]? invalidJsonPayload = await TransportFraming.ReadFrameAsync(client);
        AssertTrue(invalidJsonPayload is not null, "invalid JSON error response");
        ProtocolParseResult invalidJsonResult = ProtocolCodec.Parse(invalidJsonPayload);
        AssertTrue(invalidJsonResult.IsSuccess && invalidJsonResult.Message is ProtocolErrorMessage, "invalid JSON error parses");
        var invalidJsonError = (ProtocolErrorMessage)invalidJsonResult.Message!;
        AssertEqual(ProtocolErrorCode.InvalidJson, invalidJsonError.Code, "invalid JSON error code");
        AssertTrue(HasPipeRejectionEvent(logger, SafeLogEvents.PipeRequestProtocolParseFailed), "invalid JSON logs protocol_parse_failed");

        ProtocolMessage afterErrors = await SendAndReceiveAsync(client, CreateSensitiveMessage("req-after-errors"));
        AssertTrue(afterErrors is ProtectionStatusMessage, "connection usable after validation errors");
        AssertEqual("req-after-errors", afterErrors.RequestId, "subsequent response request ID");

        byte[] oversizedPrefix = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(oversizedPrefix, (uint)ProtocolConstants.MaxMessageSizeBytes + 1);
        await client.WriteAsync(oversizedPrefix, CancellationToken.None);
        await client.FlushAsync(CancellationToken.None);
        byte[] closeProbe = new byte[1];
        using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        AssertEqual(0, await client.ReadAsync(closeProbe, closeTimeout.Token), "invalid frame closes the connection");
        AssertTrue(HasPipeRejectionEvent(logger, SafeLogEvents.PipeRequestInvalidFrame), "oversized frame logs invalid_frame");
    }

    private static async Task NamedPipeAgentServer_ProtectionSetUsesPolicyServiceAndProviderStatus()
    {
        using var workspace = new TempWorkspace();
        ProtectionAllowlist allowlist = ProtectionAllowlist.Create(
        [
            ProtectionTarget.Create("obs_profile", "obs64.exe", "obs.scene.privacy", MediaChannel.Audio),
        ]);
        string settingsPath = Path.Combine(workspace.Path, "settings.json");
        var audioProvider = new PipeTestChannelProvider(MediaChannel.Audio, "pipe_audio");
        ConfigureVerifiedAfterApply(audioProvider);

        CoordinatedPipeFixture fixture = await CreateCoordinatedPipeServiceAsync(
            settingsPath,
            allowlist,
            audioProvider: audioProvider);
        await using var coordinator = fixture.Coordinator;
        string pipeName = UniquePipeName();
        await using var server = new NamedPipeAgentServer(
            fixture.Service,
            fixture.Logger,
            fixture.Coordinator,
            pipeName);
        await server.StartAsync();
        using NamedPipeClientStream client = await ConnectClientAsync(pipeName);

        ProtocolMessage setResponse = await SendAndReceiveAsync(
            client,
            ProtectionSetMessage.Create("req-set", "obs_profile", false, false, true, ProtectionSetSource.UserAction));
        AssertTrue(setResponse is ProtectionStatusMessage, "protection.set status response");
        var setStatus = (ProtectionStatusMessage)setResponse;
        AssertEqual("req-set", setStatus.RequestId, "set request ID preserved");
        AssertEqual(ProtectionState.PartiallyProtected, setStatus.Overall, "aggregate with unconfigured video");
        AssertEqual(ProtectionState.Protected, setStatus.Audio, "audio verified protected");
        AssertEqual(ProtectionState.Unavailable, setStatus.Camera, "video remains not configured");
        AssertEqual(1, audioProvider.ApplyCalls, "provider apply invoked once");
        AssertEqual(2, audioProvider.QueryCalls, "startup plus post-apply verify query");
        AssertTrue(fixture.Service.Policy.AudioProtectionEnabled, "audio policy updated");
        AssertTrue(!fixture.Service.Policy.CameraProtectionEnabled, "video policy unchanged");
        AssertEqual(ProtectionState.Protected, fixture.Service.Status.Audio.State, "policy snapshot refreshed");
        SettingsLoadResult reloaded = fixture.Store.Load();
        AssertEqual(SettingsLoadStatus.Loaded, reloaded.Status, "settings persisted");
        AssertTrue(reloaded.Settings.AudioProtectionEnabled, "persisted audio selection");

        byte[] settingsBeforeQuery = File.ReadAllBytes(settingsPath);
        ProtocolMessage queryResponse = await SendAndReceiveAsync(client, ProtectionQueryMessage.Create("req-query"));
        AssertTrue(queryResponse is ProtectionStatusMessage, "query answered with a status");
        var queryStatus = (ProtectionStatusMessage)queryResponse;
        AssertEqual("req-query", queryStatus.RequestId, "query request ID preserved");
        AssertEqual(ProtectionState.Protected, queryStatus.Audio, "query reports the current audio state");
        AssertEqual(ProtectionState.Unavailable, queryStatus.Camera, "query reports the current video state");
        AssertTrue(queryStatus.Details.SequenceEqual(setStatus.Details), "query reports the current details");
        AssertEqual(1, audioProvider.ApplyCalls, "query does not apply protection");
        AssertEqual(2, audioProvider.QueryCalls, "query does not call the provider");
        AssertTrue(fixture.Service.Policy.AudioProtectionEnabled, "query leaves the policy unchanged");
        AssertTrue(settingsBeforeQuery.SequenceEqual(File.ReadAllBytes(settingsPath)), "query leaves the settings file unchanged");

        ProtocolMessage unknownTargetResponse = await SendAndReceiveAsync(
            client,
            ProtectionSetMessage.Create("req-unknown", "unknown_target", true, false, false, ProtectionSetSource.UserAction));
        AssertTrue(unknownTargetResponse is ProtocolErrorMessage, "unknown target rejected");
        var unknownTargetError = (ProtocolErrorMessage)unknownTargetResponse;
        AssertEqual(ProtocolErrorCode.InvalidSchema, unknownTargetError.Code, "unknown target error code");
        AssertEqual("req-unknown", unknownTargetError.RequestId, "unknown target request ID preserved");
        AssertTrue(HasPipeRejectionEvent(fixture.Logger, SafeLogEvents.PipeRequestTargetNotAllowlisted), "unknown target logs target_not_allowlisted");
        AssertTrue(fixture.Service.Policy.AudioProtectionEnabled, "rejected target leaves policy unchanged");
        AssertEqual(1, audioProvider.ApplyCalls, "rejected target does not invoke provider apply");

        ProtocolMessage detectionResponse = await SendAndReceiveAsync(client, CreateSensitiveMessage("req-detect"));
        AssertTrue(detectionResponse is ProtectionStatusMessage, "sensitive context status response");
        AssertEqual(ProtectionState.PartiallyProtected, ((ProtectionStatusMessage)detectionResponse).Overall, "actual provider status only");
    }

    private static async Task NamedPipeAgentServer_DefaultSettingsRejectProtectionSetAndKeepAllowlistEmpty()
    {
        using var workspace = new TempWorkspace();
        string settingsPath = Path.Combine(workspace.Path, "settings.json");
        (PolicyExecutionService service, SettingsStore store, RecordingLogger logger) = CreatePipePolicyService(settingsPath);
        AssertEqual(0, service.Policy.Allowlist.Targets.Count, "default allowlist is empty");

        string pipeName = UniquePipeName();
        await using var server = new NamedPipeAgentServer(service, logger, pipeName);
        await server.StartAsync();
        using NamedPipeClientStream client = await ConnectClientAsync(pipeName);

        ProtocolMessage response = await SendAndReceiveAsync(
            client,
            ProtectionSetMessage.Create("req-default-no-target", "obs_profile", false, false, true, ProtectionSetSource.UserAction));
        AssertTrue(response is ProtocolErrorMessage, "unregistered target is rejected");
        var error = (ProtocolErrorMessage)response;
        AssertEqual(ProtocolErrorCode.InvalidSchema, error.Code, "unregistered target error code");
        AssertEqual("req-default-no-target", error.RequestId, "unregistered target request ID preserved");
        AssertTrue(!service.Policy.AudioProtectionEnabled, "rejected request does not enable audio policy");
        AssertTrue(!service.Policy.CameraProtectionEnabled, "rejected request does not enable video policy");
        AssertEqual(SettingsLoadStatus.Missing, store.Load().Status, "rejected request does not create settings");
        AssertTrue(HasPipeRejectionEvent(logger, SafeLogEvents.PipeRequestTargetNotAllowlisted), "empty allowlist logs target_not_allowlisted");
        AssertEqual(1, CountPipeRejectionEvents(logger), "empty allowlist rejection uses only the target_not_allowlisted event");
    }

    private static async Task NamedPipeAgentServer_TellsAnOldExtensionToUpdate()
    {
        using var workspace = new TempWorkspace();
        (PolicyExecutionService service, _, RecordingLogger logger) =
            CreatePipePolicyService(Path.Combine(workspace.Path, "settings.json"));
        foreach ((string minimum, string? version, bool isOutdated) in new (string, string?, bool)[]
        {
            (ProtocolConstants.MinExtensionVersion, null, false),
            (ProtocolConstants.MinExtensionVersion, "0.12.0", false),
            ("0.13.0", null, true),
            ("0.13.0", "0.12.9", true),
            ("0.13.0", "0.13.0", false),
        })
        {
            string pipeName = UniquePipeName();
            await using var server = new NamedPipeAgentServer(service, logger, pipeName) { MinExtensionVersion = minimum };
            await server.StartAsync();
            using NamedPipeClientStream client = await ConnectClientAsync(pipeName);
            foreach (ProtocolMessage request in new ProtocolMessage[]
            {
                ProtectionQueryMessage.Create("req-query"),
                SensitiveContextDetectedMessage.Create("req-page", new SensitiveContextSignals(true, true, false), "https://example.com"),
            })
            {
                // An answer, not an error: what it reports still counts.
                var status = (ProtectionStatusMessage)await SendAndReceiveAsync(client, request with { Extension = version is null ? null : new ExtensionInfo(version) });
                AssertEqual(request.RequestId, status.RequestId, "answered");
                AssertEqual(isOutdated, status.Details.Contains(ExtensionCompatibility.UpdateRequired), $"{version} for {minimum}");
                AssertEqual(null, status.Extension, "extensions up to 0.11.2 refuse unknown fields");
            }
        }
    }

    private static async Task NamedPipeAgentServer_RejectsChannelMismatchForRegisteredTarget()
    {
        using var workspace = new TempWorkspace();
        ProtectionAllowlist allowlist = ProtectionAllowlist.Create(
        [
            ProtectionTarget.Create("obs_profile", "obs64.exe", "obs.scene.privacy", MediaChannel.Audio),
            ProtectionTarget.Create("obs_video", "obs64.exe", "obs.filter.video_privacy", MediaChannel.Camera),
        ]);
        string settingsPath = Path.Combine(workspace.Path, "settings.json");
        var audioProvider = new PipeTestChannelProvider(MediaChannel.Audio, "pipe_audio");
        var videoProvider = new PipeTestChannelProvider(MediaChannel.Camera, "pipe_video");

        CoordinatedPipeFixture fixture = await CreateCoordinatedPipeServiceAsync(
            settingsPath,
            allowlist,
            audioProvider: audioProvider,
            videoProvider: videoProvider);
        await using var coordinator = fixture.Coordinator;
        string pipeName = UniquePipeName();
        await using var server = new NamedPipeAgentServer(
            fixture.Service,
            fixture.Logger,
            fixture.Coordinator,
            pipeName);
        await server.StartAsync();
        using NamedPipeClientStream client = await ConnectClientAsync(pipeName);

        ProtocolMessage audioAccepted = await SendAndReceiveAsync(
            client,
            ProtectionSetMessage.Create("req-audio-match", "obs_profile", false, false, true, ProtectionSetSource.UserAction));
        AssertTrue(audioAccepted is ProtectionStatusMessage, "audio target accepts audio-only selection");
        AssertTrue(fixture.Service.Policy.AudioProtectionEnabled && !fixture.Service.Policy.CameraProtectionEnabled, "audio selection applied independently");
        AssertEqual(1, audioProvider.ApplyCalls, "audio provider applied");

        ProtocolMessage audioMismatch = await SendAndReceiveAsync(
            client,
            ProtectionSetMessage.Create("req-audio-mismatch", "obs_profile", true, false, true, ProtectionSetSource.UserAction));
        AssertTrue(audioMismatch is ProtocolErrorMessage, "audio target rejects video selection");
        AssertEqual(ProtocolErrorCode.InvalidSchema, ((ProtocolErrorMessage)audioMismatch).Code, "audio target mismatch error code");
        AssertTrue(fixture.Service.Policy.AudioProtectionEnabled && !fixture.Service.Policy.CameraProtectionEnabled, "mismatch leaves policy unchanged");
        AssertEqual(1, audioProvider.ApplyCalls, "mismatch does not invoke provider");

        ProtocolMessage videoMismatch = await SendAndReceiveAsync(
            client,
            ProtectionSetMessage.Create("req-video-mismatch", "obs_video", false, false, true, ProtectionSetSource.UserAction));
        AssertTrue(videoMismatch is ProtocolErrorMessage, "video target rejects audio selection");
        AssertEqual(ProtocolErrorCode.InvalidSchema, ((ProtocolErrorMessage)videoMismatch).Code, "video target mismatch error code");
        AssertTrue(fixture.Service.Policy.AudioProtectionEnabled && !fixture.Service.Policy.CameraProtectionEnabled, "video mismatch leaves policy unchanged");
        AssertEqual(0, videoProvider.ApplyCalls, "video mismatch does not invoke provider");
        AssertEqual(2, fixture.Logger.Events.Count(entry => entry == "WARN:" + SafeLogEvents.PipeRequestChannelMismatch), "channel mismatches log channel_mismatch");
        AssertTrue(!fixture.Logger.Events.Contains("WARN:" + SafeLogEvents.PipeRequestTargetNotAllowlisted), "registered targets do not log target_not_allowlisted");

        ProtocolMessage videoAccepted = await SendAndReceiveAsync(
            client,
            ProtectionSetMessage.Create("req-video-match", "obs_video", true, false, false, ProtectionSetSource.UserAction));
        AssertTrue(videoAccepted is ProtectionStatusMessage, "video target accepts video-only selection");
        AssertTrue(fixture.Service.Policy.AudioProtectionEnabled && fixture.Service.Policy.CameraProtectionEnabled, "video selection preserves audio policy");
        AssertEqual(1, videoProvider.ApplyCalls, "video provider applied");
        SettingsLoadResult reloaded = fixture.Store.Load();
        AssertEqual(SettingsLoadStatus.Loaded, reloaded.Status, "accepted selection persisted");
        AssertTrue(reloaded.Settings.AudioProtectionEnabled, "persisted audio selection preserved");
        AssertTrue(reloaded.Settings.CameraProtectionEnabled, "persisted video selection");
    }

    private static async Task HostRuntime_ProtectionSetThroughCoordinatorAndFakeProvider()
    {
        using var workspace = new TempWorkspace();
        string settingsPath = Path.Combine(workspace.Path, "settings.json");
        string logPath = Path.Combine(workspace.Path, "logs", "agent.log");
        ProtectionAllowlist allowlist = ProtectionAllowlist.Create(
        [
            ProtectionTarget.Create("obs_profile", "obs64.exe", "obs.scene.privacy", MediaChannel.Audio),
        ]);
        var store = new SettingsStore(settingsPath);
        AgentSettings seeded = AgentSettings.Create(
            ProtectionMode.Manual,
            cameraProtectionEnabled: false,
            screenProtectionEnabled: false,
            audioProtectionEnabled: false,
            allowlist);
        AssertEqual(SettingsSaveStatus.Saved, store.TrySave(seeded).Status, "seed host allowlist");
        var audioProvider = new PipeTestChannelProvider(MediaChannel.Audio, "host_audio");
        ConfigureVerifiedAfterApply(audioProvider);

        AgentRuntimeOptions options = AgentRuntimeOptions.Create(settingsPath, logPath);
        (AgentHostRuntime runtime, string pipeName) = CreateHostRuntimeWithUniquePipe(
            options,
            services => services.AddSingleton<IProtectionChannelProvider>(audioProvider));
        try
        {
            await runtime.StartAsync();
            using NamedPipeClientStream client = await ConnectClientAsync(pipeName);
            ProtocolMessage response = await SendAndReceiveAsync(
                client,
                ProtectionSetMessage.Create("req-host-set", "obs_profile", false, false, true, ProtectionSetSource.UserAction));

            AssertTrue(response is ProtectionStatusMessage, "host protection.set returns status");
            var status = (ProtectionStatusMessage)response;
            AssertEqual("req-host-set", status.RequestId, "host request ID preserved");
            AssertEqual(ProtectionState.Protected, status.Audio, "host path verifies audio protected");
            AssertEqual(1, audioProvider.ApplyCalls, "host coordinator invoked provider apply");
            AssertEqual(2, audioProvider.QueryCalls, "host startup and verify queries");
            IPolicyExecutionService policy = runtime.Services.GetRequiredService<IPolicyExecutionService>();
            AssertTrue(policy.Policy.AudioProtectionEnabled, "host policy updated");
            AssertEqual(ProtectionState.Protected, policy.Status.Audio.State, "host policy status refreshed");
        }
        finally
        {
            await runtime.StopAsync();
        }

        string log = File.ReadAllText(logPath);
        AssertTrue(!log.Contains("agent.host.stop_failed", StringComparison.Ordinal), "host stop clean");
        AssertTrue(!log.Contains("agent.provider.dispose_failed", StringComparison.Ordinal), "provider dispose clean");
    }

    private static async Task NamedPipeAgentServer_ProtectionSetRejectsAutomaticModeBeforeProvider()
    {
        using var workspace = new TempWorkspace();
        ProtectionAllowlist allowlist = ProtectionAllowlist.Create(
        [
            ProtectionTarget.Create("obs_profile", "obs64.exe", "obs.scene.privacy", MediaChannel.Audio),
        ]);
        var audioProvider = new PipeTestChannelProvider(MediaChannel.Audio, "pipe_audio");
        CoordinatedPipeFixture fixture = await CreateCoordinatedPipeServiceAsync(
            Path.Combine(workspace.Path, "settings.json"),
            allowlist,
            audioProvider: audioProvider);
        await using var coordinator = fixture.Coordinator;
        string pipeName = UniquePipeName();
        await using var server = new NamedPipeAgentServer(
            fixture.Service,
            fixture.Logger,
            fixture.Coordinator,
            pipeName);
        await server.StartAsync();
        using NamedPipeClientStream client = await ConnectClientAsync(pipeName);

        ProtocolMessage response = await SendAndReceiveAsync(
            client,
            ProtectionSetMessage.Create("req-auto", "obs_profile", false, false, true, ProtectionSetSource.AutomaticMode));

        AssertTrue(response is ProtocolErrorMessage, "automatic_mode rejected");
        AssertEqual(ProtocolErrorCode.InvalidSchema, ((ProtocolErrorMessage)response).Code, "automatic_mode error code");
        AssertEqual(0, audioProvider.ApplyCalls, "automatic_mode does not invoke provider apply");
        AssertEqual(1, audioProvider.QueryCalls, "only startup query occurred");
        AssertTrue(!fixture.Service.Policy.AudioProtectionEnabled, "automatic_mode does not update audio policy");
        AssertTrue(!fixture.Service.Policy.CameraProtectionEnabled, "automatic_mode does not update video policy");
        AssertTrue(
            HasPipeRejectionEvent(fixture.Logger, SafeLogEvents.PipeRequestSourceNotAllowed),
            "automatic_mode logs source_not_allowed");
    }

    private static async Task NamedPipeAgentServer_ProtectionSetApplyFailureIsFailClosed()
    {
        using var workspace = new TempWorkspace();
        ProtectionAllowlist allowlist = ProtectionAllowlist.Create(
        [
            ProtectionTarget.Create("obs_profile", "obs64.exe", "obs.scene.privacy", MediaChannel.Audio),
        ]);
        var audioProvider = new PipeTestChannelProvider(MediaChannel.Audio, "pipe_audio")
        {
            ApplyHandler = (_, _) => ValueTask.FromResult(ProtectionApplyResult.Failed("pipe_apply_failure")),
            QueryHandler = _ => ValueTask.FromResult(ProtectionChannelObservation.Unknown("pipe_initial")),
        };
        CoordinatedPipeFixture fixture = await CreateCoordinatedPipeServiceAsync(
            Path.Combine(workspace.Path, "settings.json"),
            allowlist,
            audioProvider: audioProvider);
        await using var coordinator = fixture.Coordinator;
        string pipeName = UniquePipeName();
        await using var server = new NamedPipeAgentServer(
            fixture.Service,
            fixture.Logger,
            fixture.Coordinator,
            pipeName);
        await server.StartAsync();
        using NamedPipeClientStream client = await ConnectClientAsync(pipeName);

        ProtocolMessage response = await SendAndReceiveAsync(
            client,
            ProtectionSetMessage.Create("req-apply-fail", "obs_profile", false, false, true, ProtectionSetSource.UserAction));

        AssertTrue(response is ProtectionStatusMessage, "apply failure returns status");
        var status = (ProtectionStatusMessage)response;
        AssertEqual("req-apply-fail", status.RequestId, "request ID preserved");
        AssertEqual(ProtectionState.Unavailable, status.Audio, "apply failure is unavailable");
        AssertEqual(ProtectionState.Unavailable, status.Overall, "overall unavailable");
        AssertTrue(status.Details.Contains(ProtectionProviderDetailCodes.ApplyFailed), "apply failure detail present");
        AssertEqual(1, audioProvider.ApplyCalls, "provider apply invoked once");
        AssertEqual(1, audioProvider.QueryCalls, "failed apply does not trigger verify query");
        AssertTrue(fixture.Service.Policy.AudioProtectionEnabled, "policy request retained separately from actual status");
        AssertEqual(ProtectionState.Unavailable, fixture.Service.Status.Audio.State, "service status fail-closed");
    }

    private static async Task NamedPipeAgentServer_ProtectionSetVerifyFailureIsFailClosed()
    {
        using var workspace = new TempWorkspace();
        ProtectionAllowlist allowlist = ProtectionAllowlist.Create(
        [
            ProtectionTarget.Create("obs_profile", "obs64.exe", "obs.scene.privacy", MediaChannel.Audio),
        ]);
        var audioProvider = new PipeTestChannelProvider(MediaChannel.Audio, "pipe_audio")
        {
            ApplyHandler = (_, _) => ValueTask.FromResult(ProtectionApplyResult.Applied),
            QueryHandler = _ => ValueTask.FromResult(
                ProtectionChannelObservation.Unavailable("pipe_verify_failure")),
        };
        CoordinatedPipeFixture fixture = await CreateCoordinatedPipeServiceAsync(
            Path.Combine(workspace.Path, "settings.json"),
            allowlist,
            audioProvider: audioProvider);
        await using var coordinator = fixture.Coordinator;
        string pipeName = UniquePipeName();
        await using var server = new NamedPipeAgentServer(
            fixture.Service,
            fixture.Logger,
            fixture.Coordinator,
            pipeName);
        await server.StartAsync();
        using NamedPipeClientStream client = await ConnectClientAsync(pipeName);

        ProtocolMessage response = await SendAndReceiveAsync(
            client,
            ProtectionSetMessage.Create("req-verify-fail", "obs_profile", false, false, true, ProtectionSetSource.UserAction));

        AssertTrue(response is ProtectionStatusMessage, "verify failure returns status");
        var status = (ProtectionStatusMessage)response;
        AssertEqual(ProtectionState.Unavailable, status.Audio, "verify failure not protected");
        AssertTrue(status.Details.Contains("pipe_verify_failure"), "verify failure detail preserved");
        AssertEqual(1, audioProvider.ApplyCalls, "apply invoked once");
        AssertEqual(2, audioProvider.QueryCalls, "startup and post-apply verify query invoked");
        AssertTrue(fixture.Service.Policy.AudioProtectionEnabled, "policy request recorded");
        AssertEqual(ProtectionState.Unavailable, fixture.Service.Status.Audio.State, "service status not protected");
    }

    private static async Task NamedPipeAgentServer_ProtectionSetTimeoutQuarantinesChannel()
    {
        using var workspace = new TempWorkspace();
        ProtectionAllowlist allowlist = ProtectionAllowlist.Create(
        [
            ProtectionTarget.Create("obs_profile", "obs64.exe", "obs.scene.privacy", MediaChannel.Audio),
        ]);
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var audioProvider = new PipeTestChannelProvider(MediaChannel.Audio, "pipe_audio")
        {
            ApplyHandler = async (_, _) =>
            {
                applyStarted.TrySetResult();
                await releaseApply.Task.ConfigureAwait(false);
                applyReturned.TrySetResult();
                return ProtectionApplyResult.Applied;
            },
            QueryHandler = _ => ValueTask.FromResult(ProtectionChannelObservation.Unknown("pipe_initial")),
        };
        ProtectionProviderOptions options = new()
        {
            TotalBudget = TimeSpan.FromMilliseconds(200),
            ApplyTimeout = TimeSpan.FromMilliseconds(40),
            VerifyTimeout = TimeSpan.FromMilliseconds(40),
            StopTimeout = TimeSpan.FromMilliseconds(500),
        };
        CoordinatedPipeFixture fixture = await CreateCoordinatedPipeServiceAsync(
            Path.Combine(workspace.Path, "settings.json"),
            allowlist,
            audioProvider: audioProvider,
            options: options);
        await using var coordinator = fixture.Coordinator;
        string pipeName = UniquePipeName();
        await using var server = new NamedPipeAgentServer(
            fixture.Service,
            fixture.Logger,
            fixture.Coordinator,
            pipeName);
        await server.StartAsync();
        using NamedPipeClientStream client = await ConnectClientAsync(pipeName);

        Task<ProtocolMessage> firstRequest = SendAndReceiveAsync(
            client,
            ProtectionSetMessage.Create("req-timeout-1", "obs_profile", false, false, true, ProtectionSetSource.UserAction));
        await applyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        ProtocolMessage firstResponse = await firstRequest.WaitAsync(TimeSpan.FromSeconds(5));

        AssertTrue(firstResponse is ProtectionStatusMessage, "timeout returns status");
        var timedOutStatus = (ProtectionStatusMessage)firstResponse;
        AssertEqual(ProtectionState.Unavailable, timedOutStatus.Audio, "timeout unavailable");
        AssertTrue(
            timedOutStatus.Details.Contains(ProtectionProviderDetailCodes.OperationTimedOut),
            "timeout detail present");
        AssertEqual(1, audioProvider.ApplyCalls, "first apply invoked");

        ProtocolMessage secondResponse = await SendAndReceiveAsync(
            client,
            ProtectionSetMessage.Create("req-timeout-2", "obs_profile", false, false, true, ProtectionSetSource.UserAction));
        AssertTrue(secondResponse is ProtectionStatusMessage, "quarantine returns status");
        var quarantinedStatus = (ProtectionStatusMessage)secondResponse;
        AssertEqual(ProtectionState.Unavailable, quarantinedStatus.Audio, "quarantine remains unavailable");
        AssertEqual(1, audioProvider.ApplyCalls, "quarantine blocks second provider apply");
        AssertTrue(
            quarantinedStatus.Details.Contains(ProtectionProviderDetailCodes.OperationTimedOut),
            "quarantine preserves timeout fail-closed detail");
        AssertTrue(
            HasPipeRejectionEvent(fixture.Logger, SafeLogEvents.ProviderActionBlockedQuarantined),
            "quarantine block is logged safely");

        releaseApply.TrySetResult();
        await applyReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task NamedPipeAgentServer_ConcurrentChannelSelectionsAreNotLost()
    {
        using var workspace = new TempWorkspace();
        ProtectionAllowlist allowlist = ProtectionAllowlist.Create(
        [
            ProtectionTarget.Create("obs_profile", "obs64.exe", "obs.scene.privacy", MediaChannel.Audio),
            ProtectionTarget.Create("obs_video", "obs64.exe", "obs.filter.video_privacy", MediaChannel.Camera),
        ]);
        CoordinatedPipeFixture fixture = await CreateCoordinatedPipeServiceAsync(
            Path.Combine(workspace.Path, "settings.json"),
            allowlist);
        await using var coordinator = fixture.Coordinator;
        string pipeName = UniquePipeName();
        await using var server = new NamedPipeAgentServer(
            fixture.Service,
            fixture.Logger,
            fixture.Coordinator,
            pipeName);
        await server.StartAsync();
        using NamedPipeClientStream audioClient = await ConnectClientAsync(pipeName);
        using NamedPipeClientStream videoClient = await ConnectClientAsync(pipeName);

        for (int i = 0; i < 100; i++)
        {
            bool enabled = i % 2 == 0;
            await Task.WhenAll(
                Task.Run(() => SendAndReceiveAsync(
                    audioClient,
                    ProtectionSetMessage.Create("req-race-audio", "obs_profile", false, false, enabled, ProtectionSetSource.UserAction))),
                Task.Run(() => SendAndReceiveAsync(
                    videoClient,
                    ProtectionSetMessage.Create("req-race-video", "obs_video", enabled, false, false, ProtectionSetSource.UserAction))));

            AssertEqual(enabled, fixture.Service.Policy.AudioProtectionEnabled, $"audio selection kept in round {i}");
            AssertEqual(enabled, fixture.Service.Policy.CameraProtectionEnabled, $"video selection kept in round {i}");
            AgentSettings persisted = fixture.Store.Load().Settings;
            AssertEqual(enabled, persisted.AudioProtectionEnabled, $"audio selection persisted in round {i}");
            AssertEqual(enabled, persisted.CameraProtectionEnabled, $"video selection persisted in round {i}");
        }
    }

    private static async Task NamedPipeAgentServer_NewRequestRecoversQuarantineAfterTimedOutApplyEnds()
    {
        using var workspace = new TempWorkspace();
        ProtectionAllowlist allowlist = ProtectionAllowlist.Create(
        [
            ProtectionTarget.Create("obs_profile", "obs64.exe", "obs.scene.privacy", MediaChannel.Audio),
        ]);

        // Continuations run inline, so SetResult returns only after the timed-out call has ended.
        var hungApply = new TaskCompletionSource<ProtectionApplyResult>();
        var audioProvider = new PipeTestChannelProvider(MediaChannel.Audio, "pipe_audio");
        int secondApplyDone = 0;
        audioProvider.ApplyHandler = (_, _) =>
        {
            if (audioProvider.ApplyCalls == 1)
            {
                return new ValueTask<ProtectionApplyResult>(hungApply.Task);
            }

            Volatile.Write(ref secondApplyDone, 1);
            return ValueTask.FromResult(ProtectionApplyResult.Applied);
        };
        audioProvider.QueryHandler = _ => ValueTask.FromResult(
            Volatile.Read(ref secondApplyDone) == 1
                ? ProtectionChannelObservation.VerifiedProtected(
                    ProtectionVerificationEvidence.Complete("pipe_verified"))
                : ProtectionChannelObservation.Unknown("pipe_initial"));
        ProtectionProviderOptions options = new()
        {
            TotalBudget = TimeSpan.FromMilliseconds(1000),
            ApplyTimeout = TimeSpan.FromMilliseconds(300),
            VerifyTimeout = TimeSpan.FromMilliseconds(700),
        };
        CoordinatedPipeFixture fixture = await CreateCoordinatedPipeServiceAsync(
            Path.Combine(workspace.Path, "settings.json"),
            allowlist,
            audioProvider: audioProvider,
            options: options);
        await using var coordinator = fixture.Coordinator;
        string pipeName = UniquePipeName();
        await using var server = new NamedPipeAgentServer(
            fixture.Service,
            fixture.Logger,
            fixture.Coordinator,
            pipeName);
        await server.StartAsync();
        using NamedPipeClientStream client = await ConnectClientAsync(pipeName);

        async Task<ProtectionStatusMessage> RequestAsync(string requestId)
        {
            ProtocolMessage response = await SendAndReceiveAsync(
                client,
                ProtectionSetMessage.Create(requestId, "obs_profile", false, false, true, ProtectionSetSource.UserAction));
            AssertTrue(response is ProtectionStatusMessage, $"{requestId} returns status");
            return (ProtectionStatusMessage)response;
        }

        AssertEqual(ProtectionState.Unavailable, (await RequestAsync("req-hung")).Audio, "hung apply times out");
        AssertEqual(ProtectionState.Unavailable, (await RequestAsync("req-still-hung")).Audio, "still blocked while old apply runs");
        AssertEqual(1, audioProvider.ApplyCalls, "no second apply while old apply runs");

        int queriesBeforeRecovery = audioProvider.QueryCalls;
        hungApply.SetResult(ProtectionApplyResult.Applied);
        AssertEqual(1, audioProvider.ApplyCalls, "timed-out apply is never resent automatically");
        AssertEqual(ProtectionState.Unavailable, fixture.Composite.GetStatus().Audio.State, "late apply result is not committed");

        ProtectionStatusMessage recovered = await RequestAsync("req-recovered");
        AssertEqual(ProtectionState.Protected, recovered.Audio, "new user request recovers the channel");
        AssertEqual(2, audioProvider.ApplyCalls, "new user request applies once");
        AssertEqual(queriesBeforeRecovery + 2, audioProvider.QueryCalls, "recovery query precedes apply and verify query");
    }

    private static async Task NamedPipeAgentServer_ProtectionSetDeactivationIsAppliedAndVerified()
    {
        var evidenceOff = new ProtectionVerificationEvidence(
            targetExists: true, routeActive: false, postApplyQueryMatched: true);
        await RunDeactivationScenarioAsync(
            request => ProtectionApplyResult.Applied,
            ProtectionChannelObservation.Create(
                ProtectionState.Unknown, ProtectionConfirmation.Unconfirmed, evidenceOff, ["pipe_route_off"]),
            expectedAudio: ProtectionState.AttentionRequired,
            expectedDetail: "audio_protection_disabled_by_user",
            expectedVerifyQueries: 1);
    }

    private static async Task NamedPipeAgentServer_UnconfirmedDeactivationNeverKeepsProtected()
    {
        // The provider acknowledges the command, but the route is still reported as protected.
        await RunDeactivationScenarioAsync(
            request => ProtectionApplyResult.Applied,
            ProtectionChannelObservation.VerifiedProtected(ProtectionVerificationEvidence.Complete()),
            expectedAudio: ProtectionState.Unknown,
            expectedDetail: "provider_deactivation_unconfirmed",
            expectedVerifyQueries: 1);

        // The route is not protected, but nothing proves that the user's command turned it off.
        await RunDeactivationScenarioAsync(
            request => ProtectionApplyResult.Applied,
            ProtectionChannelObservation.Unavailable("pipe_target_missing"),
            expectedAudio: ProtectionState.Unavailable,
            expectedDetail: "pipe_target_missing",
            expectedVerifyQueries: 1);
    }

    private static async Task NamedPipeAgentServer_FailedDeactivationIsFailClosed()
    {
        await RunDeactivationScenarioAsync(
            request => ProtectionApplyResult.Failed("pipe_disable_failed"),
            ProtectionChannelObservation.VerifiedProtected(ProtectionVerificationEvidence.Complete()),
            expectedAudio: ProtectionState.Unavailable,
            expectedDetail: ProtectionProviderDetailCodes.ApplyFailed,
            expectedVerifyQueries: 0);
    }

    private static async Task RunDeactivationScenarioAsync(
        Func<ProtectionApplyRequest, ProtectionApplyResult> deactivate,
        ProtectionChannelObservation observationAfterDeactivation,
        ProtectionState expectedAudio,
        string expectedDetail,
        int expectedVerifyQueries)
    {
        using var workspace = new TempWorkspace();
        ProtectionAllowlist allowlist = ProtectionAllowlist.Create(
        [
            ProtectionTarget.Create("obs_profile", "obs64.exe", "obs.scene.privacy", MediaChannel.Audio),
            ProtectionTarget.Create("obs_video", "obs64.exe", "obs.filter.video_privacy", MediaChannel.Camera),
        ]);
        bool deactivated = false;
        var commands = new List<bool>();
        var audioProvider = new PipeTestChannelProvider(MediaChannel.Audio, "pipe_audio")
        {
            ApplyHandler = (request, _) =>
            {
                commands.Add(request.EnableProtection);
                deactivated = !request.EnableProtection;
                return ValueTask.FromResult(
                    request.EnableProtection ? ProtectionApplyResult.Applied : deactivate(request));
            },
            QueryHandler = _ => ValueTask.FromResult(
                deactivated
                    ? observationAfterDeactivation
                    : ProtectionChannelObservation.VerifiedProtected(ProtectionVerificationEvidence.Complete())),
        };
        var videoProvider = new PipeTestChannelProvider(MediaChannel.Camera, "pipe_video");
        ConfigureVerifiedAfterApply(videoProvider);
        CoordinatedPipeFixture fixture = await CreateCoordinatedPipeServiceAsync(
            Path.Combine(workspace.Path, "settings.json"),
            allowlist,
            audioProvider: audioProvider,
            videoProvider: videoProvider);
        await using var coordinator = fixture.Coordinator;
        string pipeName = UniquePipeName();
        await using var server = new NamedPipeAgentServer(
            fixture.Service,
            fixture.Logger,
            fixture.Coordinator,
            pipeName);
        await server.StartAsync();
        using NamedPipeClientStream client = await ConnectClientAsync(pipeName);

        var audioOn = (ProtectionStatusMessage)await SendAndReceiveAsync(
            client,
            ProtectionSetMessage.Create("req-audio-on", "obs_profile", false, false, true, ProtectionSetSource.UserAction));
        AssertEqual(ProtectionState.Protected, audioOn.Audio, "audio protected before deactivation");
        await SendAndReceiveAsync(
            client,
            ProtectionSetMessage.Create("req-video-on", "obs_video", true, false, false, ProtectionSetSource.UserAction));
        int queriesBefore = audioProvider.QueryCalls;

        var status = (ProtectionStatusMessage)await SendAndReceiveAsync(
            client,
            ProtectionSetMessage.Create("req-audio-off", "obs_profile", false, false, false, ProtectionSetSource.UserAction));

        AssertTrue(commands.SequenceEqual([true, false]), "deactivation command reaches the provider once");
        AssertEqual(queriesBefore + expectedVerifyQueries, audioProvider.QueryCalls, "deactivation verify queries");
        AssertEqual(expectedAudio, status.Audio, "audio state after deactivation");
        AssertTrue(status.Details.Contains(expectedDetail), $"detail {expectedDetail} present");
        AssertEqual(expectedAudio, fixture.Service.Status.Audio.State, "agent status matches the response");
        AssertEqual(ProtectionState.Protected, status.Camera, "other channel state preserved");
        AssertEqual(1, videoProvider.ApplyCalls, "other channel provider not called");
        AssertTrue(!fixture.Service.Policy.AudioProtectionEnabled, "audio policy disabled");
        AssertTrue(fixture.Service.Policy.CameraProtectionEnabled, "video policy preserved");
        SettingsLoadResult reloaded = fixture.Store.Load();
        AssertTrue(!reloaded.Settings.AudioProtectionEnabled, "persisted audio off");
        AssertTrue(reloaded.Settings.CameraProtectionEnabled, "persisted video on");
    }

    private static async Task NamedPipeAgentServer_ProtectionSetRejectsUnregisteredAndMismatchBeforeProvider()
    {
        using var workspace = new TempWorkspace();
        ProtectionAllowlist allowlist = ProtectionAllowlist.Create(
        [
            ProtectionTarget.Create("obs_profile", "obs64.exe", "obs.scene.privacy", MediaChannel.Audio),
        ]);
        var audioProvider = new PipeTestChannelProvider(MediaChannel.Audio, "pipe_audio");
        ConfigureVerifiedAfterApply(audioProvider);
        CoordinatedPipeFixture fixture = await CreateCoordinatedPipeServiceAsync(
            Path.Combine(workspace.Path, "settings.json"),
            allowlist,
            audioProvider: audioProvider);
        await using var coordinator = fixture.Coordinator;
        string pipeName = UniquePipeName();
        await using var server = new NamedPipeAgentServer(
            fixture.Service,
            fixture.Logger,
            fixture.Coordinator,
            pipeName);
        await server.StartAsync();
        using NamedPipeClientStream client = await ConnectClientAsync(pipeName);

        ProtocolMessage unregistered = await SendAndReceiveAsync(
            client,
            ProtectionSetMessage.Create("req-missing", "missing_target", false, false, true, ProtectionSetSource.UserAction));
        AssertTrue(unregistered is ProtocolErrorMessage, "unregistered target rejected");
        AssertEqual(ProtocolErrorCode.InvalidSchema, ((ProtocolErrorMessage)unregistered).Code, "unregistered error code");
        AssertTrue(HasPipeRejectionEvent(fixture.Logger, SafeLogEvents.PipeRequestTargetNotAllowlisted), "unregistered log");

        ProtocolMessage mismatch = await SendAndReceiveAsync(
            client,
            ProtectionSetMessage.Create("req-mismatch", "obs_profile", true, false, true, ProtectionSetSource.UserAction));
        AssertTrue(mismatch is ProtocolErrorMessage, "channel mismatch rejected");
        AssertEqual(ProtocolErrorCode.InvalidSchema, ((ProtocolErrorMessage)mismatch).Code, "mismatch error code");
        AssertTrue(HasPipeRejectionEvent(fixture.Logger, SafeLogEvents.PipeRequestChannelMismatch), "mismatch log");

        AssertEqual(0, audioProvider.ApplyCalls, "rejected requests never invoke provider apply");
        AssertEqual(1, audioProvider.QueryCalls, "only startup query occurred");
        AssertTrue(!fixture.Service.Policy.AudioProtectionEnabled, "rejected requests do not change audio policy");
        AssertTrue(!fixture.Service.Policy.CameraProtectionEnabled, "rejected requests do not change video policy");
    }

    private static async Task NamedPipeAgentServer_RejectsDuplicateAndSupportsConcurrentConnections()
    {
        using var workspace = new TempWorkspace();
        (PolicyExecutionService service, _, RecordingLogger logger) = CreatePipePolicyService(
            Path.Combine(workspace.Path, "settings.json"));
        string pipeName = UniquePipeName();
        await using var server = new NamedPipeAgentServer(service, logger, pipeName);
        await server.StartAsync();

        await using var duplicate = new NamedPipeAgentServer(service, logger, pipeName);
        Exception? duplicateError = null;
        try
        {
            await duplicate.StartAsync();
        }
        catch (Exception ex)
        {
            duplicateError = ex;
        }

        AssertTrue(duplicateError is not null, "duplicate FirstPipeInstance server rejected");

        using NamedPipeClientStream client1 = await ConnectClientAsync(pipeName);
        using NamedPipeClientStream client2 = await ConnectClientAsync(pipeName);
        Task<ProtocolMessage> responseTask1 = SendAndReceiveAsync(client1, CreateSensitiveMessage("req-concurrent-1"));
        Task<ProtocolMessage> responseTask2 = SendAndReceiveAsync(client2, CreateSensitiveMessage("req-concurrent-2"));

        ProtocolMessage[] responses = await Task.WhenAll(responseTask1, responseTask2);
        AssertTrue(responses[0] is ProtectionStatusMessage && responses[1] is ProtectionStatusMessage, "concurrent status responses");
        string[] requestIds = responses.Select(response => response.RequestId ?? string.Empty).OrderBy(id => id).ToArray();
        AssertTrue(requestIds.SequenceEqual(["req-concurrent-1", "req-concurrent-2"]), "concurrent request IDs preserved");
    }

    private static async Task NamedPipeAgentServer_StopsWithMultipleActiveConnectionsAndRestarts()
    {
        using var workspace = new TempWorkspace();
        (PolicyExecutionService service, _, RecordingLogger logger) = CreatePipePolicyService(
            Path.Combine(workspace.Path, "settings.json"));
        string pipeName = UniquePipeName();
        var server = new NamedPipeAgentServer(service, logger, pipeName);
        await server.StartAsync();

        var clients = new List<NamedPipeClientStream>();
        try
        {
            for (int i = 0; i < NamedPipeAgentServer.MaxConcurrentConnections; i++)
            {
                clients.Add(await ConnectClientAsync(pipeName));
            }

            // Every connection is accepted and idle in a pending request read when shutdown starts.
            await Task.Delay(100);
            await server.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            AssertTrue(
                logger.Events.Contains("INFO:" + SafeLogEvents.PipeServerStopped),
                "shutdown completed and logged the stopped event");
            AssertTrue(
                !logger.Events.Any(entry => entry.StartsWith("ERROR:", StringComparison.Ordinal)),
                "idle connections closed without connection failure errors");

            byte[] probe = new byte[1];
            foreach (NamedPipeClientStream client in clients)
            {
                using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                AssertEqual(0, await client.ReadAsync(probe, readTimeout.Token), "server shutdown closed the active connection");
            }
        }
        finally
        {
            foreach (NamedPipeClientStream client in clients)
            {
                await client.DisposeAsync();
            }
        }

        await using var restarted = new NamedPipeAgentServer(service, logger, pipeName);
        await restarted.StartAsync();
        using NamedPipeClientStream restartedClient = await ConnectClientAsync(pipeName);
        ProtocolMessage response = await SendAndReceiveAsync(restartedClient, CreateSensitiveMessage("req-after-stop"));
        AssertTrue(response is ProtectionStatusMessage, "restarted server answers a valid request");
        AssertEqual("req-after-stop", response.RequestId, "restarted server preserves request ID");
    }

    private static async Task NamedPipeAgentServer_StopWithCancelledWaitTokenStillCleansUpAndRestarts()
    {
        using var workspace = new TempWorkspace();
        (PolicyExecutionService service, _, RecordingLogger logger) = CreatePipePolicyService(
            Path.Combine(workspace.Path, "settings.json"));
        string pipeName = UniquePipeName();
        var server = new NamedPipeAgentServer(service, logger, pipeName);
        await server.StartAsync();
        using NamedPipeClientStream client = await ConnectClientAsync(pipeName);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await server.StopAsync(cancelled.Token).WaitAsync(TimeSpan.FromSeconds(1));
        await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        AssertTrue(
            logger.Events.Contains("INFO:" + SafeLogEvents.PipeServerStopped),
            "tracked shutdown finished after the stop wait was cancelled");
        byte[] probe = new byte[1];
        using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        AssertEqual(0, await client.ReadAsync(probe, readTimeout.Token), "tracked shutdown closed the active connection");

        await using var restarted = new NamedPipeAgentServer(service, logger, pipeName);
        await restarted.StartAsync();
        using NamedPipeClientStream restartedClient = await ConnectClientAsync(pipeName);
        ProtocolMessage response = await SendAndReceiveAsync(restartedClient, CreateSensitiveMessage("req-after-cancelled-stop"));
        AssertTrue(response is ProtectionStatusMessage, "restarted server after cancelled wait answers a valid request");
        AssertEqual("req-after-cancelled-stop", response.RequestId, "restarted server request ID preserved");
    }

    private static async Task NamedPipeAgentServer_ConcurrentStopCallsShareSingleShutdown()
    {
        using var workspace = new TempWorkspace();
        (PolicyExecutionService service, _, RecordingLogger logger) = CreatePipePolicyService(
            Path.Combine(workspace.Path, "settings.json"));
        string pipeName = UniquePipeName();
        var server = new NamedPipeAgentServer(service, logger, pipeName);
        await server.StartAsync();
        using NamedPipeClientStream client = await ConnectClientAsync(pipeName);
        await Task.Delay(50);

        Task stop1 = server.StopAsync();
        Task stop2 = server.StopAsync();
        await Task.WhenAll(stop1, stop2).WaitAsync(TimeSpan.FromSeconds(5));

        AssertEqual(
            1,
            logger.Events.Count(entry => entry == "INFO:" + SafeLogEvents.PipeServerStopped),
            "concurrent StopAsync calls share one shutdown");
        byte[] probe = new byte[1];
        using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        AssertEqual(0, await client.ReadAsync(probe, readTimeout.Token), "client closed after concurrent StopAsync");
        await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        await using var restarted = new NamedPipeAgentServer(service, logger, pipeName);
        await restarted.StartAsync();
        using NamedPipeClientStream restartedClient = await ConnectClientAsync(pipeName);
        ProtocolMessage response = await SendAndReceiveAsync(restartedClient, CreateSensitiveMessage("req-after-concurrent-stop"));
        AssertTrue(response is ProtectionStatusMessage, "restarted server answers after concurrent StopAsync");
        AssertEqual("req-after-concurrent-stop", response.RequestId, "request ID preserved after concurrent StopAsync");
    }

    private static async Task NamedPipeAgentServer_ConcurrentStopAndDisposeAsyncWaitForShutdown()
    {
        using var workspace = new TempWorkspace();
        (PolicyExecutionService service, _, _) = CreatePipePolicyService(
            Path.Combine(workspace.Path, "settings.json"));
        using var logger = new BlockingStopLogger();
        string pipeName = UniquePipeName();
        var server = new NamedPipeAgentServer(service, logger, pipeName);
        await server.StartAsync();
        using NamedPipeClientStream client = await ConnectClientAsync(pipeName);
        await Task.Delay(50);

        Task stopTask = server.StopAsync();
        Task disposeTask = server.DisposeAsync().AsTask();
        await logger.StopLogged.Task.WaitAsync(TimeSpan.FromSeconds(5));
        AssertTrue(!stopTask.IsCompleted, "StopAsync waits until shutdown finishes");
        AssertTrue(!disposeTask.IsCompleted, "DisposeAsync waits for the same shutdown");

        logger.Release();
        await Task.WhenAll(stopTask, disposeTask).WaitAsync(TimeSpan.FromSeconds(5));
        AssertEqual(
            1,
            logger.Events.Count(entry => entry == "INFO:" + SafeLogEvents.PipeServerStopped),
            "StopAsync and DisposeAsync share one shutdown");
        byte[] probe = new byte[1];
        using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        AssertEqual(0, await client.ReadAsync(probe, readTimeout.Token), "client closed after concurrent stop/dispose");
    }

    private static async Task NamedPipeAgentServer_ConcurrentDisposeCallsWaitForShutdown()
    {
        using var workspace = new TempWorkspace();
        (PolicyExecutionService service, _, _) = CreatePipePolicyService(
            Path.Combine(workspace.Path, "settings.json"));
        using var logger = new BlockingStopLogger();
        string pipeName = UniquePipeName();
        var server = new NamedPipeAgentServer(service, logger, pipeName);
        await server.StartAsync();
        using NamedPipeClientStream client = await ConnectClientAsync(pipeName);
        await Task.Delay(50);

        var syncDisposeStarted = new ManualResetEventSlim(false);
        var syncDisposeCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var syncDisposeThread = new Thread(() =>
        {
            syncDisposeStarted.Set();
            try
            {
                server.Dispose();
                syncDisposeCompleted.TrySetResult();
            }
            catch (Exception ex)
            {
                syncDisposeCompleted.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
        };
        syncDisposeThread.Start();
        AssertTrue(syncDisposeStarted.Wait(TimeSpan.FromSeconds(5)), "synchronous Dispose thread started");
        await logger.StopLogged.Task.WaitAsync(TimeSpan.FromSeconds(5));

        bool disposeSyncWaiting = SpinWait.SpinUntil(
            () => !syncDisposeThread.IsAlive
                || (syncDisposeThread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0,
            TimeSpan.FromSeconds(5));
        AssertTrue(
            disposeSyncWaiting && syncDisposeThread.IsAlive,
            "synchronous Dispose is blocked waiting for shutdown");
        Task disposeAsync = server.DisposeAsync().AsTask();
        AssertTrue(!disposeAsync.IsCompleted, "concurrent DisposeAsync waits for the same shutdown");

        logger.Release();
        await Task.WhenAll(disposeAsync, syncDisposeCompleted.Task).WaitAsync(TimeSpan.FromSeconds(5));
        AssertTrue(syncDisposeThread.Join(TimeSpan.FromSeconds(5)), "synchronous Dispose completed after shutdown");
        AssertEqual(
            1,
            logger.Events.Count(entry => entry == "INFO:" + SafeLogEvents.PipeServerStopped),
            "concurrent Dispose calls share one shutdown");
        byte[] probe = new byte[1];
        using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        AssertEqual(0, await client.ReadAsync(probe, readTimeout.Token), "client closed after concurrent Dispose");
    }

    private static async Task NamedPipeAgentServer_StopCleanupExceptionStillReleasesResourcesAndAllowsRestart()
    {
        using var workspace = new TempWorkspace();
        (PolicyExecutionService service, _, _) = CreatePipePolicyService(
            Path.Combine(workspace.Path, "settings.json"));
        var logger = new ThrowingStopLogger();
        string pipeName = UniquePipeName();
        var server = new NamedPipeAgentServer(service, logger, pipeName);
        await server.StartAsync();
        using NamedPipeClientStream client = await ConnectClientAsync(pipeName);
        await Task.Delay(50);

        await server.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        AssertTrue(
            logger.Events.Contains("INFO:" + SafeLogEvents.PipeServerStopped),
            "stop completion event was attempted before the cleanup failure");
        byte[] probe = new byte[1];
        using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        AssertEqual(0, await client.ReadAsync(probe, readTimeout.Token), "client closed despite stop cleanup exception");
        await client.DisposeAsync();

        var restartLogger = new RecordingLogger();
        await using var restarted = new NamedPipeAgentServer(service, restartLogger, pipeName);
        await restarted.StartAsync();
        using NamedPipeClientStream restartedClient = await ConnectClientAsync(pipeName);
        ProtocolMessage response = await SendAndReceiveAsync(restartedClient, CreateSensitiveMessage("req-after-cleanup-error"));
        AssertTrue(response is ProtectionStatusMessage, "restarted server answers after cleanup exception");
        AssertEqual("req-after-cleanup-error", response.RequestId, "request ID preserved after cleanup exception");
    }

    private static async Task WindowsNamedPipeServerFactory_CreatesCurrentUserPipeAndRejectsDuplicateFirstInstance()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier sid = identity.User ?? throw new TestFailureException("current user SID unavailable");
        string pipeName = UniquePipeName();
        PipeSecurity security = NamedPipeAgentServer.CreatePipeSecurityForUser(sid);

        using NamedPipeServerStream server = WindowsNamedPipeServerFactory.Create(
            pipeName,
            NamedPipeAgentServer.MaxConcurrentConnections,
            firstPipeInstance: true,
            security);

        AssertTrue(server.IsAsync, "the server handle is created for overlapped/asynchronous I/O");
        AssertTrue(!server.SafePipeHandle.IsInvalid && !server.SafePipeHandle.IsClosed, "the safe pipe handle is valid");

        PipeSecurity actualSecurity = server.GetAccessControl();
        AuthorizationRuleCollection actualRules = actualSecurity.GetAccessRules(
            includeExplicit: true,
            includeInherited: false,
            targetType: typeof(SecurityIdentifier));
        AssertEqual(1, actualRules.Count, "created pipe has only one ACL rule");
        var actualRule = (PipeAccessRule)actualRules[0]!;
        AssertTrue(actualRule.IdentityReference is SecurityIdentifier ruleSid && ruleSid.Equals(sid), "created pipe ACL allows only the current user");
        IdentityReference? actualOwner = actualSecurity.GetOwner(typeof(SecurityIdentifier));
        AssertTrue(actualOwner is SecurityIdentifier ownerSid && ownerSid.Equals(sid), "created pipe owner is the current user");

        Task accept = server.WaitForConnectionAsync();
        using NamedPipeClientStream client = await ConnectClientAsync(pipeName);
        await accept.WaitAsync(TimeSpan.FromSeconds(3));

        byte[] outgoing = [0x2A];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        byte[] incoming = new byte[1];
        Task readTask = server.ReadExactlyAsync(incoming, timeout.Token).AsTask();
        await client.WriteAsync(outgoing, timeout.Token);
        await readTask;
        AssertEqual((byte)0x2A, incoming[0], "local client round-trips through the created pipe");

        using NamedPipeServerStream secondInstance = WindowsNamedPipeServerFactory.Create(
            pipeName,
            NamedPipeAgentServer.MaxConcurrentConnections,
            firstPipeInstance: false,
            security);
        AssertTrue(!secondInstance.SafePipeHandle.IsInvalid, "a later instance does not set FILE_FLAG_FIRST_PIPE_INSTANCE");

        AssertThrows<Win32Exception>(
            () => _ = WindowsNamedPipeServerFactory.Create(
                pipeName,
                NamedPipeAgentServer.MaxConcurrentConnections,
                firstPipeInstance: true,
                security),
            "duplicate first instance is rejected by Windows");
    }

    private static Task WindowsNamedPipeServerFactory_RejectsInvalidArgumentsAndNullSecurity()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier sid = identity.User ?? throw new TestFailureException("current user SID unavailable");
        PipeSecurity security = NamedPipeAgentServer.CreatePipeSecurityForUser(sid);

        AssertThrows<ArgumentNullException>(
            () => _ = WindowsNamedPipeServerFactory.Create("CueBlind.Agent.Test." + Guid.NewGuid().ToString("N"), 4, true, null!),
            "null security is rejected without a default fallback");
        AssertThrows<ArgumentException>(
            () => _ = WindowsNamedPipeServerFactory.Create(string.Empty, 4, true, security),
            "empty pipe name is rejected");
        AssertThrows<ArgumentException>(
            () => _ = WindowsNamedPipeServerFactory.Create(@"bad\name", 4, true, security),
            "pipe name with a path separator is rejected");
        AssertThrows<ArgumentException>(
            () => _ = WindowsNamedPipeServerFactory.Create("bad/name", 4, true, security),
            "pipe name with a slash is rejected");
        AssertThrows<ArgumentOutOfRangeException>(
            () => _ = WindowsNamedPipeServerFactory.Create("CueBlind.Agent.Test." + Guid.NewGuid().ToString("N"), 0, true, security),
            "zero max instances is rejected");
        AssertThrows<ArgumentOutOfRangeException>(
            () => _ = WindowsNamedPipeServerFactory.Create("CueBlind.Agent.Test." + Guid.NewGuid().ToString("N"), 255, true, security),
            "max instances above the Win32 limit is rejected");
        return Task.CompletedTask;
    }

    private static Task WindowsNamedPipeServerFactory_NativeSecurityAttributesLayoutIsCorrect()
    {
        Type? attributesType = typeof(WindowsNamedPipeServerFactory).GetNestedType(
            "SecurityAttributes",
            BindingFlags.NonPublic);
        AssertTrue(attributesType is not null, "native SECURITY_ATTRIBUTES struct is present");
        AssertEqual(LayoutKind.Sequential, attributesType!.StructLayoutAttribute?.Value, "SECURITY_ATTRIBUTES uses sequential layout");

        int pointerSize = IntPtr.Size;
        int expectedSize = pointerSize == 8 ? 24 : 12;
        AssertEqual(expectedSize, Marshal.SizeOf(attributesType), "SECURITY_ATTRIBUTES native size matches x64/x86 layout");
        AssertEqual(pointerSize, (int)Marshal.OffsetOf(attributesType, "SecurityDescriptor"), "security descriptor pointer alignment");
        AssertEqual(pointerSize * 2, (int)Marshal.OffsetOf(attributesType, "InheritHandle"), "BOOL field offset");

        FieldInfo? inheritField = attributesType.GetField("InheritHandle", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        AssertTrue(inheritField is not null, "bInheritHandle field is present");
        MarshalAsAttribute? marshalAs = inheritField!.GetCustomAttribute<MarshalAsAttribute>();
        AssertTrue(
            marshalAs is not null && marshalAs.Value == UnmanagedType.Bool,
            "bInheritHandle is marshaled as a Win32 4-byte BOOL");
        AssertEqual(0x00000008u, WindowsNamedPipeServerFactory.PipeRejectRemoteClients, "PIPE_REJECT_REMOTE_CLIENTS value");
        return Task.CompletedTask;
    }

    private static async Task<int> RunPipeServerChildAsync(string pipeName)
    {
        using var workspace = new TempWorkspace();
        try
        {
            var store = new SettingsStore(Path.Combine(workspace.Path, "settings.json"));
            var logger = new RecordingLogger();
            var service = new PolicyExecutionService(store, new UnavailableProtectionStatusProvider(), logger);
            service.Initialize();

            await using var server = new NamedPipeAgentServer(service, logger, pipeName);
            await server.StartAsync();

            Console.WriteLine("READY");
            Console.Out.Flush();

            await Console.In.ReadLineAsync();
            await server.StopAsync();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("pipe server child failed: " + ex.GetType().Name);
            return 1;
        }
    }

    private static async Task<Process> StartPipeServerChildAsync(string pipeName)
    {
        string processPath = Environment.ProcessPath
            ?? throw new TestFailureException("process path unavailable");

        var startInfo = new ProcessStartInfo
        {
            FileName = processPath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        if (string.Equals(
            Path.GetFileNameWithoutExtension(processPath),
            "dotnet",
            StringComparison.OrdinalIgnoreCase))
        {
            startInfo.ArgumentList.Add(typeof(Program).Assembly.Location);
        }

        startInfo.ArgumentList.Add("--pipe-server");
        startInfo.ArgumentList.Add(pipeName);

        var child = new Process { StartInfo = startInfo };
        if (!child.Start())
        {
            child.Dispose();
            throw new TestFailureException("pipe server child failed to start");
        }

        try
        {
            string? ready = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            if (!string.Equals(ready, "READY", StringComparison.Ordinal))
            {
                child.Kill(entireProcessTree: true);
                child.WaitForExit(5000);
                string error = await child.StandardError.ReadToEndAsync();
                child.Dispose();
                throw new TestFailureException("pipe server child did not become ready: " + error.Trim());
            }

            return child;
        }
        catch
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                child.WaitForExit(5000);
            }

            child.Dispose();
            throw;
        }
    }

    private static async Task StopPipeServerChildAsync(Process child)
    {
        try
        {
            if (!child.HasExited)
            {
                child.StandardInput.Close();
                try
                {
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (TimeoutException)
                {
                    child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync();
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Debug.WriteLine($"CueBlind pipe server child cleanup failed: {ex.GetType().Name}");
        }
        finally
        {
            child.Dispose();
        }
    }

    private static async Task WindowsNamedPipeAgentServer_CrossProcessRoundTripAndRestart()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier sid = identity.User ?? throw new TestFailureException("current user SID unavailable");
        int sessionId = Process.GetCurrentProcess().SessionId;
        string imagePath = Environment.ProcessPath
            ?? throw new TestFailureException("process path unavailable");
        AssertTrue(PipeNameResolver.TryGetCurrentPipeName(out string hostPipeName, out _), "NativeHost pipe name resolves");
        AssertEqual(NamedPipeAgentServer.ResolveCurrentPipeName(), hostPipeName, "NativeHost and Agent pipe names match");
        string pipeName = UniquePipeName();

        var dispatcher = new NamedPipeDispatcher(
            pipeName,
            new ServerProcessVerifier(imagePath, sid.Value, sessionId),
            TimeSpan.FromSeconds(2));

        Process? child = null;
        try
        {
            child = await StartPipeServerChildAsync(pipeName);
            DispatchResult first = await dispatcher
                .DispatchAsync(CreateSensitiveMessage("req-cross-1"), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));
            AssertEqual(DispatchStatus.Delivered, first.Status, "cross-process dispatch delivered");
            var firstStatus = first.Response as ProtectionStatusMessage;
            AssertTrue(firstStatus is not null, "cross-process response is a protection.status");
            AssertEqual("req-cross-1", firstStatus!.RequestId, "cross-process request ID preserved");
            AssertEqual(ProtectionState.Unavailable, firstStatus.Overall, "cross-process actual provider status");

            var wrongVerifierDispatcher = new NamedPipeDispatcher(
                pipeName,
                new ServerProcessVerifier(Path.Combine(AppContext.BaseDirectory, "NotTheAgent.exe"), sid.Value, sessionId),
                TimeSpan.FromSeconds(2));
            DispatchResult rejected = await wrongVerifierDispatcher
                .DispatchAsync(CreateSensitiveMessage("req-cross-wrong"), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));
            AssertEqual(DispatchStatus.AgentUnavailable, rejected.Status, "wrong server image is rejected across processes");
            AssertTrue(rejected.Response is null, "rejected server gets no response path");

            await StopPipeServerChildAsync(child);
            child = null;

            Stopwatch downtime = Stopwatch.StartNew();
            DispatchResult unavailable = await dispatcher
                .DispatchAsync(CreateSensitiveMessage("req-cross-down"), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));
            downtime.Stop();
            AssertEqual(DispatchStatus.AgentUnavailable, unavailable.Status, "stopped Agent reports unavailable");
            AssertTrue(unavailable.Response is null, "stopped Agent has no response");
            AssertTrue(downtime.Elapsed < TimeSpan.FromSeconds(5), "missing Agent connect timeout stays within the dispatch budget");

            child = await StartPipeServerChildAsync(pipeName);
            DispatchResult restarted = await dispatcher
                .DispatchAsync(CreateSensitiveMessage("req-cross-restart"), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));
            AssertEqual(DispatchStatus.Delivered, restarted.Status, "restarted Agent answers again");
            AssertTrue(restarted.Response is ProtectionStatusMessage, "restarted Agent response type");
            AssertEqual("req-cross-restart", restarted.Response!.RequestId, "restarted Agent request ID preserved");
        }
        finally
        {
            if (child is not null)
            {
                await StopPipeServerChildAsync(child);
            }
        }
    }

    private static async Task HostRuntime_PipeServerHostedServiceStartsAndStops()
    {
        using var workspace = new TempWorkspace();
        AgentRuntimeOptions options = AgentRuntimeOptions.Create(
            Path.Combine(workspace.Path, "settings.json"),
            Path.Combine(workspace.Path, "logs", "agent.log"));
        (AgentHostRuntime runtime, string pipeName) = CreateHostRuntimeWithUniquePipe(options);
        await runtime.StartAsync();
        try
        {
            using NamedPipeClientStream client = await ConnectClientAsync(pipeName);
            ProtocolMessage response = await SendAndReceiveAsync(client, CreateSensitiveMessage("req-runtime-pipe"));
            AssertTrue(response is ProtectionStatusMessage, "runtime pipe status response");
            var status = (ProtectionStatusMessage)response;
            AssertEqual("req-runtime-pipe", status.RequestId, "runtime pipe request ID");
            AssertEqual(ProtectionState.Unavailable, status.Overall, "runtime pipe actual unavailable status");
        }
        finally
        {
            await runtime.StopAsync();
        }
    }

    private static (AgentHostRuntime Runtime, string PipeName) CreateHostRuntimeWithUniquePipe(
        AgentRuntimeOptions options,
        Action<IServiceCollection>? configureServices = null)
    {
        string pipeName = "CueBlind.Agent.HostTest." + Guid.NewGuid().ToString("N");
        AgentHostRuntime runtime = AgentHostRuntime.Create(
            options,
            services =>
            {
                configureServices?.Invoke(services);
                services.AddSingleton(provider => new NamedPipeAgentServer(
                    provider.GetRequiredService<IPolicyExecutionService>(),
                    provider.GetRequiredService<ISafeAgentLogger>(),
                    provider.GetRequiredService<ProtectionProviderCoordinator>(),
                    pipeName));
            });
        return (runtime, pipeName);
    }

    private static void ConfigureVerifiedAfterApply(PipeTestChannelProvider provider)
    {
        int applied = 0;
        provider.ApplyHandler = (_, _) =>
        {
            Volatile.Write(ref applied, 1);
            return ValueTask.FromResult(ProtectionApplyResult.Applied);
        };
        provider.QueryHandler = _ => ValueTask.FromResult(
            Volatile.Read(ref applied) == 1
                ? ProtectionChannelObservation.VerifiedProtected(
                    ProtectionVerificationEvidence.Complete("pipe_verified"))
                : ProtectionChannelObservation.Unknown("pipe_initial"));
    }

    private static async Task<CoordinatedPipeFixture> CreateCoordinatedPipeServiceAsync(
        string settingsPath,
        ProtectionAllowlist allowlist,
        PipeTestChannelProvider? audioProvider = null,
        PipeTestChannelProvider? videoProvider = null,
        ProtectionProviderOptions? options = null)
    {
        var store = new SettingsStore(settingsPath);
        AgentSettings settings = AgentSettings.Create(
            ProtectionMode.Manual,
            cameraProtectionEnabled: false,
            screenProtectionEnabled: false,
            audioProtectionEnabled: false,
            allowlist);
        AssertEqual(SettingsSaveStatus.Saved, store.TrySave(settings).Status, "seed coordinated pipe settings");

        var logger = new RecordingLogger();
        var composite = new CompositeProtectionStatusProvider();
        var providers = new List<IProtectionChannelProvider>();
        if (audioProvider is not null)
        {
            providers.Add(audioProvider);
        }

        if (videoProvider is not null)
        {
            providers.Add(videoProvider);
        }

        var coordinator = new ProtectionProviderCoordinator(
            providers,
            composite,
            logger,
            options ?? ProtectionProviderOptions.Default);
        var service = new PolicyExecutionService(store, composite, logger);
        service.Initialize();
        await coordinator.StartAsync();
        return new CoordinatedPipeFixture(service, store, logger, composite, coordinator);
    }

    private static (PolicyExecutionService Service, SettingsStore Store, RecordingLogger Logger) CreatePipePolicyService(
        string settingsPath,
        ProtectionStatus? status = null,
        ProtectionAllowlist? allowlist = null)
    {
        var store = new SettingsStore(settingsPath);
        if (allowlist is not null)
        {
            AgentSettings settings = AgentSettings.Create(
                ProtectionMode.Manual,
                cameraProtectionEnabled: false,
                screenProtectionEnabled: false,
                audioProtectionEnabled: false,
                allowlist);
            AssertEqual(SettingsSaveStatus.Saved, store.TrySave(settings).Status, "seed pipe settings");
        }

        var logger = new RecordingLogger();
        IProtectionStatusProvider provider = status is null
            ? new UnavailableProtectionStatusProvider()
            : new FixedStatusProvider(status);
        var service = new PolicyExecutionService(store, provider, logger);
        service.Initialize();
        return (service, store, logger);
    }

    private static string UniquePipeName()
    {
        return "CueBlind.Agent.Test." + Guid.NewGuid().ToString("N");
    }

    private static async Task<NamedPipeClientStream> ConnectClientAsync(string pipeName, CancellationToken cancellationToken = default)
    {
        var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            Task connectTask = client.ConnectAsync(cancellationToken);
            await connectTask.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    private static async Task<ProtocolMessage> SendAndReceiveAsync(
        NamedPipeClientStream client,
        ProtocolMessage request,
        CancellationToken cancellationToken = default)
    {
        byte[] requestBytes = ProtocolCodec.Serialize(request);
        await TransportFraming.WriteFrameAsync(client, requestBytes, cancellationToken);
        byte[]? responseBytes = await TransportFraming.ReadFrameAsync(client, cancellationToken);
        AssertTrue(responseBytes is not null, "pipe response frame expected");
        ProtocolParseResult parsed = ProtocolCodec.Parse(responseBytes);
        AssertTrue(parsed.IsSuccess && parsed.Message is not null, "pipe response frame parses");
        return parsed.Message!;
    }

    private static SensitiveContextDetectedMessage CreateSensitiveMessage(string requestId)
    {
        SensitiveContextDetection detection = SensitiveContextDetection.Create(
            "https://example.test",
            new SensitiveContextSignals(true, true, false));
        return SensitiveContextDetectedMessage.Create(requestId, detection);
    }

    private static readonly string[] PipeRejectionEventCodes =
    [
        SafeLogEvents.PipeRequestInvalidFrame,
        SafeLogEvents.PipeRequestProtocolParseFailed,
        SafeLogEvents.PipeRequestTargetNotAllowlisted,
        SafeLogEvents.PipeRequestChannelMismatch,
        SafeLogEvents.PipeRequestSourceNotAllowed,
        SafeLogEvents.PipeRequestCoordinatorUnavailable,
        SafeLogEvents.PipeRequestUnexpectedDirection,
    ];

    private static bool HasPipeRejectionEvent(RecordingLogger logger, string eventCode)
    {
        return logger.Events.Contains("WARN:" + eventCode);
    }

    private static int CountPipeRejectionEvents(RecordingLogger logger)
    {
        return PipeRejectionEventCodes.Count(eventCode => logger.Events.Contains("WARN:" + eventCode));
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
            throw new TestFailureException($"{context}: expected {typeof(TException).Name}, got {ex.GetType().Name}");
        }

        throw new TestFailureException($"{context}: expected {typeof(TException).Name}");
    }

    private static async Task AssertThrowsAsync<TException>(Func<Task> action, string context)
        where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new TestFailureException($"{context}: expected {typeof(TException).Name}, got {ex.GetType().Name}");
        }

        throw new TestFailureException($"{context}: expected {typeof(TException).Name}");
    }

    private sealed class TempWorkspace : IDisposable
    {
        public TempWorkspace()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "CueBlind-Agent-Tests",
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
                Debug.WriteLine($"CueBlind test cleanup failed: {ex.GetType().Name}");
            }
        }
    }

    private sealed class RecordingLogger : ISafeAgentLogger
    {
        public List<string> Events { get; } = new();

        public void Info(string eventCode) => Events.Add("INFO:" + eventCode);

        public void Warning(string eventCode) => Events.Add("WARN:" + eventCode);

        public void Error(string eventCode, Exception? exception = null) => Events.Add("ERROR:" + eventCode);
    }

    private sealed class BlockingStopLogger : ISafeAgentLogger, IDisposable
    {
        private readonly RecordingLogger _inner = new();
        private readonly ManualResetEventSlim _release = new(false);

        public TaskCompletionSource StopLogged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> Events => _inner.Events;

        public void Info(string eventCode)
        {
            _inner.Info(eventCode);
            if (string.Equals(eventCode, SafeLogEvents.PipeServerStopped, StringComparison.Ordinal))
            {
                StopLogged.TrySetResult();
                _release.Wait(TimeSpan.FromSeconds(10));
            }
        }

        public void Warning(string eventCode) => _inner.Warning(eventCode);

        public void Error(string eventCode, Exception? exception = null) => _inner.Error(eventCode, exception);

        public void Release() => _release.Set();

        public void Dispose() => _release.Dispose();
    }

    private sealed class ThrowingStopLogger : ISafeAgentLogger
    {
        private readonly RecordingLogger _inner = new();

        public List<string> Events => _inner.Events;

        public void Info(string eventCode)
        {
            _inner.Info(eventCode);
            if (string.Equals(eventCode, SafeLogEvents.PipeServerStopped, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("stop logging failure");
            }
        }

        public void Warning(string eventCode) => _inner.Warning(eventCode);

        public void Error(string eventCode, Exception? exception = null) => _inner.Error(eventCode, exception);
    }

    private sealed class FixedStatusProvider : IProtectionStatusProvider
    {
        private readonly ProtectionStatus _status;

        public FixedStatusProvider(ProtectionStatus status)
        {
            _status = status;
        }

        public ProtectionStatus GetStatus() => _status;
    }

    private sealed class FailingStatusProvider : IProtectionStatusProvider
    {
        public ProtectionStatus GetStatus()
        {
            throw new InvalidOperationException("status provider initialization failed");
        }
    }

    private sealed class SwitchableStatusProvider : IProtectionStatusProvider
    {
        private readonly ProtectionStatus _status;

        public SwitchableStatusProvider(ProtectionStatus status)
        {
            _status = status;
        }

        public bool Fail { get; set; }

        public ProtectionStatus GetStatus()
        {
            if (Fail)
            {
                throw new InvalidOperationException("status provider secret failure");
            }

            return _status;
        }
    }

    private sealed class FailingHostedService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("password=do-not-log");
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }

    private sealed record CoordinatedPipeFixture(
        PolicyExecutionService Service,
        SettingsStore Store,
        RecordingLogger Logger,
        CompositeProtectionStatusProvider Composite,
        ProtectionProviderCoordinator Coordinator);

    private sealed class PipeTestChannelProvider : IProtectionChannelProvider
    {
        private int _initializeCalls;
        private int _startCalls;
        private int _queryCalls;
        private int _applyCalls;
        private int _stopCalls;
        private int _disposeCalls;
        private int _disposeStarted;

        public PipeTestChannelProvider(MediaChannel channel, string providerId)
        {
            Channel = channel;
            ProviderId = providerId;
        }

        public MediaChannel Channel { get; }

        public string ProviderId { get; }

        public Func<ProtectionProviderContext, CancellationToken, ValueTask<ProtectionProviderInitResult>>
            InitializeHandler { get; set; } =
            static (_, _) => ValueTask.FromResult(ProtectionProviderInitResult.Success);

        public Func<CancellationToken, ValueTask> StartHandler { get; set; } =
            static _ => ValueTask.CompletedTask;

        public Func<CancellationToken, ValueTask<ProtectionChannelObservation>> QueryHandler { get; set; } =
            static _ => ValueTask.FromResult(ProtectionChannelObservation.Unknown("pipe_initial"));

        public Func<ProtectionApplyRequest, CancellationToken, ValueTask<ProtectionApplyResult>>
            ApplyHandler { get; set; } =
            static (_, _) => ValueTask.FromResult(ProtectionApplyResult.Applied);

        public Func<CancellationToken, ValueTask> StopHandler { get; set; } =
            static _ => ValueTask.CompletedTask;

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
                await Task.CompletedTask.ConfigureAwait(false);
            }
        }
    }

    private sealed class TestFailureException(string message) : Exception(message);
}
