using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using CueBlind.Agent.Logging;
using CueBlind.Agent.Modules.Obs;
using CueBlind.Agent.Runtime;
using CueBlind.Agent.Services;
using CueBlind.Agent.Settings;
using CueBlind.Agent.UI;
using Microsoft.Extensions.DependencyInjection;

namespace CueBlind.Agent;

public partial class App : Application
{
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);

    private SingleInstanceGuard? _singleInstance;
    private InstanceActivation? _activation;
    private AgentHostRuntime? _runtime;
    private ISafeAgentLogger? _logger;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Small windows that rarely change. Loading the graphics driver takes longer than drawing them, and more memory.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        if (e.Args.Contains(InstalledBrowsers.GuideArgument, StringComparer.Ordinal))
        {
            // Another CueBlind may be running, and this one needs nothing from it.
            Shutdown(InstalledBrowsers.OpenGuide() ? 0 : 1);
            return;
        }

        try
        {
            SingleInstanceGuard guard = SingleInstanceGuard.CreateForCurrentUser();
            if (!guard.TryAcquire())
            {
                InstanceActivation.TryRequest(guard.Name);
                guard.Dispose();
                Shutdown(0);
                return;
            }

            _singleInstance = guard;

            AgentRuntimeOptions options = AgentRuntimeOptions.CreateDefault();
            bool tookOver = FormerName.TakeOver(
                AgentRuntimeOptions.GetUserFolder(FormerName.Name),
                Path.GetDirectoryName(options.SettingsPath)!,
                new WindowsObsCredentialStore($"{FormerName.Name}/OBS WebSocket"),
                new WindowsObsCredentialStore());
            AgentHostRuntime runtime = AgentHostRuntime.Create(
                options,
                services => services.AddObsProtection());
            _runtime = runtime;
            await runtime.StartAsync();

            ISafeAgentLogger logger = runtime.Services.GetRequiredService<ISafeAgentLogger>();
            _logger = logger;
            logger.Info(guard.RecoveredAbandonedMutex
                ? SafeLogEvents.SingleInstanceAbandoned
                : SafeLogEvents.SingleInstanceAcquired);
            if (!tookOver)
            {
                logger.Warning(SafeLogEvents.FormerSettingsNotMoved);
            }

            MainWindow window = runtime.Services.GetRequiredService<MainWindow>();
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            TrayController tray = runtime.Services.GetRequiredService<TrayController>();
            bool hasIcon = tray.Start(window, () => Shutdown(0));
            if (!hasIcon || !e.Args.Contains(AutoStart.BackgroundArgument, StringComparer.Ordinal))
            {
                window.Show();
            }

            _activation = new InstanceActivation(guard.Name, () => Dispatcher.BeginInvoke(tray.Open));
            runtime.Services.GetRequiredService<ShortcutController>().Start();
            runtime.Services.GetRequiredService<UpdateService>().Start();
        }
        catch (Exception ex)
        {
            _logger?.Error(SafeLogEvents.HostStartFailed, ex);

            if (_runtime is not null)
            {
                using var timeout = new CancellationTokenSource(ShutdownTimeout);
                await _runtime.StopAsync(timeout.Token);
                _runtime = null;
            }

            MessageBox.Show(
                "CueBlind를 시작할 수 없습니다. 로그 파일을 확인해 주세요.",
                "CueBlind",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        _logger?.Info(SafeLogEvents.SessionEnding);
        base.OnSessionEnding(e);
        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _activation?.Dispose();
            _activation = null;
            // On this thread, so that the icon disappears at once.
            _runtime?.Services.GetRequiredService<TrayController>().Dispose();
            AgentHostRuntime? runtime = _runtime;
            if (runtime is not null)
            {
                using var timeout = new CancellationTokenSource(ShutdownTimeout);
                Task.Run(() => runtime.StopAsync(timeout.Token)).GetAwaiter().GetResult();
                _runtime = null;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"CueBlind runtime shutdown failed: {ex.GetType().Name}");
        }
        finally
        {
            _singleInstance?.Dispose();
            _singleInstance = null;
            _logger = null;
            base.OnExit(e);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger?.Error(SafeLogEvents.UnhandledException, e.Exception);
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        _logger?.Error(SafeLogEvents.UnhandledException, e.ExceptionObject as Exception);
    }
}
