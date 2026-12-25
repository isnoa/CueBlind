using KeyShield.Agent.Services;
using Microsoft.Extensions.Hosting;

namespace KeyShield.Agent.Runtime;

public sealed class AgentPipeServerHostedService : IHostedService
{
    private readonly NamedPipeAgentServer _server;
    private readonly IPolicyExecutionService _policyService;

    public AgentPipeServerHostedService(
        NamedPipeAgentServer server,
        IPolicyExecutionService policyService)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(policyService);
        _server = server;
        _policyService = policyService;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_policyService.IsInitialized)
        {
            throw new InvalidOperationException(
                "Policy execution service must be initialized before the Named Pipe server starts.");
        }

        return _server.StartAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return _server.StopAsync(cancellationToken);
    }
}
