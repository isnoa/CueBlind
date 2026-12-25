using KeyShield.Agent.Logging;
using KeyShield.Agent.Providers;
using KeyShield.Agent.Services;
using KeyShield.Contracts.Protection;
using Microsoft.Extensions.Hosting;

namespace KeyShield.Agent.Runtime;

/// <summary>
/// Re-queries channels that are shown as protected or that the user turned on, periodically and as soon
/// as a provider reports a possible change, so that the status follows the route when it is changed
/// outside KeyShield. It never applies protection.
/// </summary>
public sealed class ProtectionStatusMonitorHostedService : BackgroundService
{
    private readonly ProtectionProviderCoordinator _coordinator;
    private readonly IPolicyExecutionService _policyService;
    private readonly ISafeAgentLogger _logger;
    private readonly ProtectionProviderOptions _options;

    public ProtectionStatusMonitorHostedService(
        ProtectionProviderCoordinator coordinator,
        IPolicyExecutionService policyService,
        ISafeAgentLogger logger,
        ProtectionProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(policyService);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(options);
        _coordinator = coordinator;
        _policyService = policyService;
        _logger = logger;
        _options = options;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Each channel has its own loop so that a slow provider never delays the other channel.
        return Task.WhenAll(
            MonitorPeriodicallyAsync(MediaChannel.Audio, stoppingToken),
            MonitorPeriodicallyAsync(MediaChannel.Video, stoppingToken),
            MonitorRequestsAsync(MediaChannel.Audio, stoppingToken),
            MonitorRequestsAsync(MediaChannel.Video, stoppingToken));
    }

    private async Task MonitorPeriodicallyAsync(MediaChannel channel, CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_options.RecheckInterval, _options.TimeProvider);
        await MonitorAsync(
            channel,
            async () => await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false),
            stoppingToken).ConfigureAwait(false);
    }

    private Task MonitorRequestsAsync(MediaChannel channel, CancellationToken stoppingToken)
    {
        return MonitorAsync(
            channel,
            () => _coordinator.WaitForRecheckRequestAsync(channel, stoppingToken),
            stoppingToken);
    }

    private async Task MonitorAsync(MediaChannel channel, Func<Task> waitForNext, CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                await waitForNext().ConfigureAwait(false);
                try
                {
                    if (await _coordinator.RecheckChannelAsync(channel, stoppingToken).ConfigureAwait(false))
                    {
                        _policyService.RefreshStatus();
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // Keep monitoring: a stopped loop would let Protected go stale.
                    _logger.Error(SafeLogEvents.ProviderRecheckFailed, ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
