using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Identifiers;

namespace PedagoraPilot.Infrastructure.Persistence.Repositories;

public sealed class OwnershipTransferIntentRepository(PedagoraPilotDbContext db) : IOwnershipTransferIntentRepository
{
    private IQueryable<OwnershipTransferIntent> Query(bool isTracking = false) =>
        isTracking ? db.OwnershipTransferIntents.AsTracking() : db.OwnershipTransferIntents.AsNoTracking();

    public Task<OwnershipTransferIntent?> GetAsync(Guid organizationId, OwnershipTransferId id, bool isTracking = false, CancellationToken cancellationToken = default) =>
        Query(isTracking).SingleOrDefaultAsync(x => x.OrganizationId == organizationId && x.Id == id, cancellationToken);

    public Task<OwnershipTransferIntent?> GetActiveAsync(Guid organizationId, bool isTracking = false, CancellationToken cancellationToken = default) =>
        Query(isTracking).SingleOrDefaultAsync(x => x.OrganizationId == organizationId &&
            (x.State == OwnershipTransferState.Reserved || x.State == OwnershipTransferState.IamCommitted), cancellationToken);

    public Task<bool> IsTargetReservedAsync(Guid userId, CancellationToken cancellationToken = default) =>
        Query().AnyAsync(x => x.TargetId == userId &&
            (x.State == OwnershipTransferState.Reserved || x.State == OwnershipTransferState.IamCommitted), cancellationToken);

    public async Task AddAsync(OwnershipTransferIntent intent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(intent);
        if (intent.State != OwnershipTransferState.Reserved)
            throw new InvalidOperationException("Only newly reserved ownership transfer intents can be inserted.");
        await db.OwnershipTransferIntents.AddAsync(intent, cancellationToken);
    }

    public async Task<IReadOnlyList<OwnershipTransferIntent>> ListPendingForRecoveryAsync(int limit, CancellationToken cancellationToken = default, int skip = 0)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        if (skip < 0) throw new ArgumentOutOfRangeException(nameof(skip));
        return await Query().Where(x => x.State == OwnershipTransferState.Reserved || x.State == OwnershipTransferState.IamCommitted)
            .OrderBy(x => x.UpdatedAtUtc).ThenBy(x => x.Id).Skip(skip).Take(limit).ToListAsync(cancellationToken);
    }
    public Task<OwnershipTransferIntent?> GetLatestForParticipantAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken = default) =>
        Query().Where(x => x.OrganizationId == organizationId && (x.ActorId == userId || x.TargetId == userId))
            .OrderByDescending(x => x.CreatedAtUtc).ThenBy(x => x.Id).FirstOrDefaultAsync(cancellationToken);
}
