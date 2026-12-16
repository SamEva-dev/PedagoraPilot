using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Access.Invitations;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Infrastructure.Access;

/// <summary>Recover missed capacity triggers and expired reservations, using the same transactional lock as interactive commands.</summary>
public sealed class CohortCapacityQueueWorker(IServiceScopeFactory scopeFactory, ILogger<CohortCapacityQueueWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await ScanAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception ex) { logger.LogError("Capacity queue scan failed ({ErrorType}).", ex.GetType().Name); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task ScanAsync(CancellationToken ct)
    {
        await using var scanScope = scopeFactory.CreateAsyncScope();
        var invitations = scanScope.ServiceProvider.GetRequiredService<IAccessInvitationRepository>();
        var candidates = await invitations.Query(false).Where(x => x.CohortId != null &&
            x.RequestedRole == PedagoraPilotRoleCodes.Student && x.Status == AccessInvitationStatus.WaitingForCapacity)
            .Select(x => new { x.OrganizationId, x.CohortId }).Distinct().ToListAsync(ct);
        foreach (var target in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var cohorts = scope.ServiceProvider.GetRequiredService<ICohortRepository>();
                var queue = scope.ServiceProvider.GetRequiredService<CohortCapacityQueue>();
                var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
                await uow.ExecuteInTransactionAsync(async txCt =>
                {
                    var id = new CohortId(target.CohortId!.Value);
                    var cohort = await cohorts.GetByIdAsync(id, false, txCt);
                    if (cohort is null || cohort.OrganizationId != target.OrganizationId) return false;
                    await cohorts.LockForEnrollmentCapacityAsync(id, txCt);
                    cohort = await cohorts.GetByIdAsync(id, false, txCt);
                    if (cohort is null || cohort.OrganizationId != target.OrganizationId) return false;
                    await queue.DrainLockedAsync(cohort, txCt);
                    return true;
                }, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { logger.LogError("Capacity queue processing failed for cohort {CohortId} ({ErrorType}).", target.CohortId, ex.GetType().Name); }
        }
    }
}
