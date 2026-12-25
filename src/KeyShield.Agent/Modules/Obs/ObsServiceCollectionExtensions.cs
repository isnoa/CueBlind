using System.IO;
using KeyShield.Agent.Logging;
using KeyShield.Agent.Providers;
using KeyShield.Agent.Runtime;
using KeyShield.Agent.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace KeyShield.Agent.Modules.Obs;

public static class ObsServiceCollectionExtensions
{
    /// <summary>
    /// Registers the OBS providers and their settings window. It registers no target: without OBS settings the channels
    /// stay "not configured", and without an allowlisted target no request can reach them.
    /// </summary>
    public static IServiceCollection AddObsProtection(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IObsCredentialStore>(_ => new WindowsObsCredentialStore());
        services.AddSingleton(provider => new ObsSettingsStore(Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(provider.GetRequiredService<AgentRuntimeOptions>().SettingsPath))!,
            "obs.json")));
        services.AddSingleton(provider => new ObsRestoreStore(
            Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(provider.GetRequiredService<AgentRuntimeOptions>().SettingsPath))!,
                "obs-restore.json"),
            provider.GetRequiredService<ISafeAgentLogger>()));
        services.AddSingleton<IProtectionChannelProvider, ObsVideoProtectionProvider>();
        services.AddSingleton<IProtectionChannelProvider, ObsAudioProtectionProvider>();
        services.AddSingleton<ObsSetupService>();
        services.AddTransient<ObsSettingsViewModel>();
        services.AddTransient<ObsSettingsWindow>();
        services.AddSingleton<Func<ObsSettingsWindow>>(
            provider => () => provider.GetRequiredService<ObsSettingsWindow>());
        return services;
    }
}
