using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Domain.Access;

namespace PedagoraPilot.Api.Authorization;

internal sealed class OwnershipTransferRecoveryWorker(IServiceScopeFactory scopes, OwnershipTransferRecoveryCoordinator coordinator,
    IConfiguration configuration, IHostEnvironment environment, ILogger<OwnershipTransferRecoveryWorker> logger) : BackgroundService
{
    private const int BatchSize = 20;
    private int _skip;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // No DB query and no IAM call unless explicitly enabled in STAGING.
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (OwnershipTransferWorkflowGate.RecoveryEnabled(configuration, environment.EnvironmentName))
                    await RecoverBatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // Do not log request/response bodies, authorization headers or DB exception details.
                logger.LogWarning("OWNERSHIP_TRANSFER_RECOVERY_SCAN_FAILED ErrorKind={ErrorKind}", ex.GetType().Name);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private async Task RecoverBatchAsync(CancellationToken ct)
    {
        IReadOnlyList<OwnershipTransferIntent> pending;
        await using (var scope = scopes.CreateAsyncScope())
            pending = await scope.ServiceProvider.GetRequiredService<IOwnershipTransferIntentRepository>()
                .ListPendingForRecoveryAsync(BatchSize, ct, _skip);
        // Rotate across the set even if its oldest intents need manual review. A changing set may shift
        // offsets, so restart at zero after each sweep; no pending item is discarded.
        _skip = pending.Count == BatchSize && _skip <= int.MaxValue - BatchSize ? _skip + BatchSize : 0;
        foreach (var intent in pending)
        {
            ct.ThrowIfCancellationRequested();
            if (!OwnershipTransferWorkflowGate.RecoveryEnabled(configuration, environment.EnvironmentName)) return;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(90));
            try
            {
                var result = await coordinator.ResumeAsync(intent.OrganizationId, intent.Id, budget.Token);
                if (result == OwnershipTransferRecoveryOutcome.ReviewRequired)
                    logger.LogWarning("OWNERSHIP_TRANSFER_REVIEW_REQUIRED OperationId={OperationId} OrganizationId={OrganizationId}", intent.Id.Value, intent.OrganizationId);
                else if (result == OwnershipTransferRecoveryOutcome.Cancelled)
                    logger.LogInformation("OWNERSHIP_TRANSFER_CANCELLED OperationId={OperationId} OrganizationId={OrganizationId}", intent.Id.Value, intent.OrganizationId);
                else if (result == OwnershipTransferRecoveryOutcome.Completed)
                    logger.LogInformation("OWNERSHIP_TRANSFER_COMPLETED OperationId={OperationId} OrganizationId={OrganizationId}", intent.Id.Value, intent.OrganizationId);
                else
                    logger.LogDebug("OWNERSHIP_TRANSFER_RECOVERY_PENDING OperationId={OperationId} Outcome={Outcome}", intent.Id.Value, result);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                // A crash/concurrency exception is not evidence that a remote write did not commit.
                logger.LogWarning("OWNERSHIP_TRANSFER_RECOVERY_RETRY OperationId={OperationId} ErrorKind={ErrorKind}", intent.Id.Value, ex.GetType().Name);
            }
        }
    }
}
