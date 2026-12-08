using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Identifiers;

namespace PedagoraPilot.Application.Abstractions.Persistence;

/// <summary>Internal persistence boundary. Adding an intent is not permission to call IAM.
/// The future coordinator must atomically reserve both members and commit via UnitOfWork.</summary>
public interface IOwnershipTransferIntentRepository
{
    Task<OwnershipTransferIntent?> GetAsync(Guid organizationId, OwnershipTransferId id, bool isTracking = false, CancellationToken cancellationToken = default);
    Task<OwnershipTransferIntent?> GetActiveAsync(Guid organizationId, bool isTracking = false, CancellationToken cancellationToken = default);
    Task<bool> IsTargetReservedAsync(Guid userId, CancellationToken cancellationToken = default);
    Task AddAsync(OwnershipTransferIntent intent, CancellationToken cancellationToken = default);
    /// <summary>System-only recovery discovery. Never expose this cross-tenant result through an HTTP endpoint.</summary>
    Task<IReadOnlyList<OwnershipTransferIntent>> ListPendingForRecoveryAsync(int limit, CancellationToken cancellationToken = default, int skip = 0);
    Task<OwnershipTransferIntent?> GetLatestForParticipantAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken = default);
}
