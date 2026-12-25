using KeyShield.Agent.Logging;
using KeyShield.Agent.Services;
using Microsoft.Extensions.Hosting;

namespace KeyShield.Agent.Runtime;

public sealed class AgentRuntimeHostedService : IHostedService
{
    private readonly IPolicyExecutionService _policyService;
    private readonly ISafeAgentLogger _logger;

    public AgentRuntimeHostedService(
        IPolicyExecutionService policyService,
        ISafeAgentLogger logger)
    {
        ArgumentNullException.ThrowIfNull(policyService);
        ArgumentNullException.ThrowIfNull(logger);
        _policyService = policyService;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.Info(SafeLogEvents.HostStarting);
        _policyService.Initialize();
        _logger.Info(SafeLogEvents.HostStarted);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.Info(SafeLogEvents.HostStopping);
        _logger.Info(SafeLogEvents.HostStopped);
        return Task.CompletedTask;
    }
}
