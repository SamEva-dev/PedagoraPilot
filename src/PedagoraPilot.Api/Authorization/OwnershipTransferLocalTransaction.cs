using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Common;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Security.Contracts;
using Microsoft.EntityFrameworkCore;

namespace PedagoraPilot.Api.Authorization;

/// <summary>Local ownership transfer transaction primitives. The coordinator uses a fresh scoped instance
/// for each phase. Never call IAM from inside a database transaction.</summary>
internal sealed class OwnershipTransferLocalTransaction(
    IOwnershipTransferIntentRepository intents, IOrganizationMemberRepository members,
    IOrganizationRepository organizations, IUnitOfWork unitOfWork, IServiceProvider services)
{
    private static DomainException Review() => new(OwnershipTransferIntent.ReviewCode);

    internal Task<bool> ReserveAsync(OwnershipTransferIntent intent, CancellationToken ct) =>
        unitOfWork.ExecuteInSerializableTransactionAsync(async token =>
        {
            if (!GuardedOwnershipTransferClient.HasCanonicalBinding(intent) || intent.State != OwnershipTransferState.Reserved)
                throw Review();
            var existing = await intents.GetAsync(intent.OrganizationId, intent.Id, false, token);
            if (existing is not null) throw Review(); // Replays must go through recovery, not reservation.
            var org = await organizations.GetByIdAsync(intent.OrganizationId, false, token);
            if (org is null || org.OwnerUserId != intent.ActorId || org.Status != OrganizationStatus.Active ||
                await organizations.GetByOwnerUserIdAsync(intent.TargetId, false, token) is not null ||
                await intents.GetActiveAsync(intent.OrganizationId, false, token) is not null ||
                await intents.IsTargetReservedAsync(intent.TargetId, token) ||
                await OwnershipTransferDependencies.HasAsync(services, intent.OrganizationId, intent.ActorId, token) ||
                await OwnershipTransferDependencies.HasAsync(services, intent.OrganizationId, intent.TargetId, token) ||
                await members.Query(false).AnyAsync(x => x.OrganizationId == intent.OrganizationId &&
                    (x.PendingRoleChangeFrom != null || x.PendingRoleChangeTo != null ||
                     x.AccessLifecycleState == "Suspending" || x.AccessLifecycleState == "Reactivating" ||
                     x.AccessLifecycleState == "Revoking" || x.AccessLifecycleState == "OwnershipTransferPending"), token))
                throw Review();
            var oldOwner = await members.GetByAuthGateUserAsync(intent.OrganizationId, intent.ActorId, true, token);
            var newOwner = await members.GetByAuthGateUserAsync(intent.OrganizationId, intent.TargetId, true, token);
            if (oldOwner is null || newOwner is null ||
                !OwnershipTransferPreflight.IsStableMember(oldOwner, intent.OrganizationId, intent.ActorId) ||
                !OwnershipTransferPreflight.IsStableMember(newOwner, intent.OrganizationId, intent.TargetId)) throw Review();
            if (!OwnershipTransferPreflight.CanReserveRoles(
                await members.GetRoleCodesAsync(intent.OrganizationId, intent.ActorId, token),
                await members.GetRoleCodesAsync(intent.OrganizationId, intent.TargetId, token), intent.ExpectedTargetRole,
                await members.CountActiveRoleAsync(intent.OrganizationId, intent.ExpectedOwnerRole, token),
                await members.CountActiveRoleAsync(intent.OrganizationId, intent.PreviousOwnerRole, token))) throw Review();
            oldOwner.ReserveOwnershipTransfer(intent);
            newOwner.ReserveOwnershipTransfer(intent);
            await members.SyncRoleProfilesAsync(oldOwner, Array.Empty<string>(), false, token);
            await members.SyncRoleProfilesAsync(newOwner, Array.Empty<string>(), false, token);
            await intents.AddAsync(intent, token);
            await unitOfWork.SaveChangesAsync(token);
            return true;
        }, ct);

    // Read-only checks on a freshly loaded, durable intent before any external write.
    internal async Task<bool> ReservationIntactAsync(OwnershipTransferIntent intent, CancellationToken ct)
    {
        if (!GuardedOwnershipTransferClient.HasCanonicalBinding(intent) || intent.State is OwnershipTransferState.Completed or OwnershipTransferState.Cancelled)
            return false;
        var org = await organizations.GetByIdAsync(intent.OrganizationId, false, ct);
        if (org is null || org.OwnerUserId != intent.ActorId || org.Status != OrganizationStatus.Active ||
            await organizations.GetByOwnerUserIdAsync(intent.TargetId, false, ct) is not null ||
            await members.CountActiveRoleAsync(intent.OrganizationId, intent.ExpectedOwnerRole, ct) != 0 ||
            await members.CountActiveRoleAsync(intent.OrganizationId, intent.PreviousOwnerRole, ct) != 0 ||
            await OwnershipTransferDependencies.HasAsync(services, intent.OrganizationId, intent.ActorId, ct) ||
            await OwnershipTransferDependencies.HasAsync(services, intent.OrganizationId, intent.TargetId, ct)) return false;
        var previous = await members.GetByAuthGateUserAsync(intent.OrganizationId, intent.ActorId, false, ct);
        var candidate = await members.GetByAuthGateUserAsync(intent.OrganizationId, intent.TargetId, false, ct);
        return previous?.IsReservedForOwnershipTransfer(intent) == true && candidate?.IsReservedForOwnershipTransfer(intent) == true &&
            !await members.Query(false).AnyAsync(x => x.OrganizationId == intent.OrganizationId &&
                x.AuthGateUserId != intent.ActorId && x.AuthGateUserId != intent.TargetId &&
                (x.PendingRoleChangeFrom != null || x.PendingRoleChangeTo != null ||
                 x.AccessLifecycleState == "Suspending" || x.AccessLifecycleState == "Reactivating" ||
                 x.AccessLifecycleState == "Revoking" || x.AccessLifecycleState == "OwnershipTransferPending"), ct);
    }

    internal Task<bool> RecordReceiptAsync(Guid org, OwnershipTransferId id, OwnershipTransferReceipt receipt, CancellationToken ct) =>
        unitOfWork.ExecuteInSerializableTransactionAsync(async token =>
        {
            var intent = await intents.GetAsync(org, id, true, token) ?? throw Review();
            if (!GuardedOwnershipTransferClient.HasCanonicalBinding(intent) || !intent.MatchesReceipt(receipt)) throw Review();
            if (intent.State == OwnershipTransferState.Completed) return true;
            var oldOwner = await members.GetByAuthGateUserAsync(org, intent.ActorId, false, token);
            var newOwner = await members.GetByAuthGateUserAsync(org, intent.TargetId, false, token);
            if (oldOwner?.IsReservedForOwnershipTransfer(intent) != true || newOwner?.IsReservedForOwnershipTransfer(intent) != true) throw Review();
            intent.RecordIamCommit(receipt);
            await unitOfWork.SaveChangesAsync(token);
            return true;
        }, ct);

    internal Task<bool> RestoreAsync(Guid orgId, OwnershipTransferId id, OwnershipTransferCancellation decision,
        OidcAccessDirectory.Directory live, CancellationToken ct) =>
        unitOfWork.ExecuteInSerializableTransactionAsync(async token =>
        {
            var intent = await intents.GetAsync(orgId, id, true, token) ?? throw Review();
            if (!GuardedOwnershipTransferClient.HasCanonicalBinding(intent) || !intent.MatchesCancellation(decision)) throw Review();
            if (intent.State == OwnershipTransferState.Cancelled) return true;
            if (intent.State != OwnershipTransferState.Reserved || !OwnershipTransferLiveEvidence.MatchesOriginalRoles(intent, live) ||
                !await ReservationIntactAsync(intent, token)) throw Review();
            var org = await organizations.GetByIdAsync(orgId, true, token);
            var oldOwner = await members.GetByAuthGateUserAsync(orgId, intent.ActorId, true, token);
            var candidate = await members.GetByAuthGateUserAsync(orgId, intent.TargetId, true, token);
            if (org is null || oldOwner is null || candidate is null || org.OwnerUserId != intent.ActorId || org.Status != OrganizationStatus.Active)
                throw Review();
            oldOwner.RestoreCancelledOwnershipReservation(intent, decision);
            candidate.RestoreCancelledOwnershipReservation(intent, decision);
            await members.SyncRoleProfilesAsync(oldOwner, [intent.ExpectedOwnerRole], true, token);
            await members.SyncRoleProfilesAsync(candidate, [intent.ExpectedTargetRole], true, token);
            await unitOfWork.SaveChangesAsync(token);
            intent.MarkCancelled(decision, org, oldOwner, candidate,
                await members.GetRoleCodesAsync(orgId, intent.ActorId, token), await members.GetRoleCodesAsync(orgId, intent.TargetId, token));
            await unitOfWork.SaveChangesAsync(token);
            return true;
        }, ct);

    // Directory evidence must be freshly retrieved by the trusted coordinator, never from a browser.
    internal Task<bool> CompleteAsync(Guid orgId, OwnershipTransferId id, OidcAccessDirectory.Directory live, CancellationToken ct) =>
        unitOfWork.ExecuteInSerializableTransactionAsync(async token =>
        {
            var intent = await intents.GetAsync(orgId, id, true, token) ?? throw Review();
            if (intent.State == OwnershipTransferState.Completed) return true;
            if (intent.State != OwnershipTransferState.IamCommitted || !GuardedOwnershipTransferClient.HasCanonicalBinding(intent) ||
                !OwnershipTransferLiveEvidence.Matches(intent, live) || !await ReservationIntactAsync(intent, token)) throw Review();
            var org = await organizations.GetByIdAsync(orgId, true, token);
            var oldOwner = await members.GetByAuthGateUserAsync(orgId, intent.ActorId, true, token);
            var newOwner = await members.GetByAuthGateUserAsync(orgId, intent.TargetId, true, token);
            if (org is null || org.OwnerUserId != intent.ActorId || org.Status != OrganizationStatus.Active ||
                await organizations.GetByOwnerUserIdAsync(intent.TargetId, false, token) is not null ||
                oldOwner is null || newOwner is null || !oldOwner.IsReservedForOwnershipTransfer(intent) ||
                !newOwner.IsReservedForOwnershipTransfer(intent)) throw Review();
            oldOwner.CompleteOwnershipTransferReservation(intent);
            newOwner.CompleteOwnershipTransferReservation(intent);
            await members.SyncRoleProfilesAsync(oldOwner, [intent.PreviousOwnerRole], true, token);
            await members.SyncRoleProfilesAsync(newOwner, [intent.ExpectedOwnerRole], true, token);
            org.CompleteOwnershipTransfer(intent.ActorId, newOwner);
            // Flush inside the transaction so the profile verification observes actual persisted rows.
            await unitOfWork.SaveChangesAsync(token);
            intent.MarkCompleted(org, oldOwner, newOwner,
                await members.GetRoleCodesAsync(orgId, intent.ActorId, token),
                await members.GetRoleCodesAsync(orgId, intent.TargetId, token));
            await unitOfWork.SaveChangesAsync(token);
            return true;
        }, ct);
}
