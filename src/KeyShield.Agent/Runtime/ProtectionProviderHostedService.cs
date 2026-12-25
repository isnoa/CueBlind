using KeyShield.Agent.Providers;
using KeyShield.Agent.Services;
using Microsoft.Extensions.Hosting;

namespace KeyShield.Agent.Runtime;

/// <summary>
/// Starts registered protection providers after policy/settings initialization and before the
/// Named Pipe server. Provider initialization failures are isolated inside the coordinator.
/// </summary>
public sealed class ProtectionProviderHostedService : IHostedService
{
    private readonly ProtectionProviderCoordinator _coordinator;
    private readonly IPolicyExecutionService _policyService;

    public ProtectionProviderHostedService(
        ProtectionProviderCoordinator coordinator,
        IPolicyExecutionService policyService)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(policyService);
        _coordinator = coordinator;
        _policyService = policyService;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_policyService.IsInitialized)
        {
            throw new InvalidOperationException(
                "Policy execution service must be initialized before protection providers start.");
        }

        await _coordinator.StartAsync(cancellationToken).ConfigureAwait(false);
        _policyService.RefreshStatus();
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _coordinator.StopAsync(cancellationToken).ConfigureAwait(false);
        if (!cancellationToken.IsCancellationRequested)
        {
            // Keep the policy service snapshot consistent with the invalidated coordinator snapshot.
            _policyService.RefreshStatus();
        }
    }
}
