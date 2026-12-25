using System.IO;
using CueBlind.Agent.Logging;
using CueBlind.Agent.Providers;
using CueBlind.Agent.Services;
using CueBlind.Agent.Settings;
using CueBlind.Agent.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CueBlind.Agent.Runtime;

public sealed class AgentHostRuntime : IAsyncDisposable
{
    private readonly IHost _host;
    private readonly ISafeAgentLogger _logger;
    private bool _disposed;

    private AgentHostRuntime(IHost host, ISafeAgentLogger logger)
    {
        _host = host;
        _logger = logger;
    }

    public IServiceProvider Services => _host.Services;

    public static AgentHostRuntime Create(
        AgentRuntimeOptions options,
        Action<IServiceCollection>? configureServices = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        HostApplicationBuilder builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings
            {
                ContentRootPath = AppContext.BaseDirectory,
            });

        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        builder.Logging.AddProvider(new JsonLineFileLoggerProvider(options.LogPath));

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<ISafeAgentLogger, SafeAgentLogger>();
        builder.Services.AddSingleton(new SettingsStore(options.SettingsPath));
        builder.Services.AddSingleton(new PreferencesStore(Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(options.SettingsPath))!,
            "preferences.json")));
        builder.Services.AddSingleton<CompositeProtectionStatusProvider>();
        builder.Services.AddSingleton<IProtectionStatusProvider>(
            services => services.GetRequiredService<CompositeProtectionStatusProvider>());
        builder.Services.AddSingleton(ProtectionProviderOptions.Default);
        builder.Services.AddSingleton<ProtectionProviderCoordinator>();
        builder.Services.AddSingleton<IPolicyExecutionService, PolicyExecutionService>();
        builder.Services.AddSingleton(services => new ProtectionControl(
            services.GetRequiredService<IPolicyExecutionService>(),
            services.GetRequiredService<ProtectionProviderCoordinator>(),
            services.GetRequiredService<ISafeAgentLogger>(),
            services.GetRequiredService<PreferencesStore>(),
            automaticStore: new AutomaticProtectionStore(
                Path.Combine(Path.GetDirectoryName(Path.GetFullPath(options.SettingsPath))!, "automatic.json"),
                services.GetRequiredService<ISafeAgentLogger>())));
        builder.Services.AddSingleton(services => new NamedPipeAgentServer(
            services.GetRequiredService<IPolicyExecutionService>(),
            services.GetRequiredService<ISafeAgentLogger>(),
            services.GetRequiredService<ProtectionControl>())
        {
            Browsers = services.GetRequiredService<BrowserConnections>(),
        });
        builder.Services.AddSingleton(services => new UpdateService(
            services.GetRequiredService<ProtectionControl>(),
            services.GetRequiredService<ISafeAgentLogger>(),
            Path.Combine(Path.GetDirectoryName(Path.GetFullPath(options.SettingsPath))!, "Updates")));
        builder.Services.AddSingleton(services => new BrowserConnections(
            Path.Combine(Path.GetDirectoryName(Path.GetFullPath(options.SettingsPath))!, "browsers.json"),
            services.GetRequiredService<ISafeAgentLogger>(),
            services.GetRequiredService<UpdateService>().Current));
        builder.Services.AddTransient<BrowserWindow>();
        builder.Services.AddSingleton<Func<BrowserWindow>>(services => () => services.GetRequiredService<BrowserWindow>());
        builder.Services.AddSingleton<UpdateViewModel>();
        builder.Services.AddSingleton<AgentStatusViewModel>();
        builder.Services.AddSingleton<ShortcutController>();
        builder.Services.AddSingleton<TrayController>();
        builder.Services.AddSingleton(new AutoStart(Environment.ProcessPath!));
        builder.Services.AddTransient<ControlSettingsWindow>();
        builder.Services.AddSingleton<Func<ControlSettingsWindow>>(
            services => () => services.GetRequiredService<ControlSettingsWindow>());
        builder.Services.AddSingleton<MainWindow>();
        builder.Services.AddHostedService<AgentRuntimeHostedService>();
        builder.Services.AddHostedService<ProtectionProviderHostedService>();
        builder.Services.AddHostedService<ProtectionStatusMonitorHostedService>();
        builder.Services.AddHostedService<AgentPipeServerHostedService>();

        configureServices?.Invoke(builder.Services);

        IHost host = builder.Build();
        ISafeAgentLogger logger = host.Services.GetRequiredService<ISafeAgentLogger>();
        return new AgentHostRuntime(host, logger);
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            await _host.StartAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.Error(SafeLogEvents.HostStartFailed, ex);
            await DisposeAfterFailureAsync();
            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await _host.StopAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.Error(SafeLogEvents.HostStopFailed, ex);
        }
        finally
        {
            DisposeHostSafely();
            _disposed = true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    private async Task DisposeAfterFailureAsync()
    {
        try
        {
            await _host.StopAsync();
        }
        catch (Exception ex)
        {
            _logger.Error(SafeLogEvents.HostStopFailed, ex);
        }
        finally
        {
            DisposeHostSafely();
            _disposed = true;
        }
    }

    private void DisposeHostSafely()
    {
        try
        {
            _host.Dispose();
        }
        catch (Exception ex)
        {
            _logger.Error(SafeLogEvents.HostStopFailed, ex);
        }
    }
}
