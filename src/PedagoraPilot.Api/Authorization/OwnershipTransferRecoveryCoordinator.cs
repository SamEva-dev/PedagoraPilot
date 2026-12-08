using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Identifiers;

namespace PedagoraPilot.Api.Authorization;

public enum OwnershipTransferRecoveryOutcome { Missing, Completed, Pending, ReviewRequired, Cancelled }

// Internal application-service boundary (not an HTTP contract). Implementations must not use a browser session.
public interface IOwnershipTransferRecoverySteps
{
    Task<OwnershipTransferIntent?> LoadAsync(Guid organizationId, OwnershipTransferId id, CancellationToken ct);
    Task<bool> ReservationIntactAsync(OwnershipTransferIntent intent, CancellationToken ct);
    Task<OwnershipTransferRemoteResult> SendAsync(OwnershipTransferIntent intent, CancellationToken ct);
    Task<bool> RecordReceiptAsync(OwnershipTransferIntent intent, OwnershipTransferReceipt receipt, CancellationToken ct);
    Task<OidcAccessDirectory.Directory?> ReadLiveAsync(OwnershipTransferIntent intent, CancellationToken ct);
    Task<OidcAccessDirectory.Directory?> ReadOriginalAsync(OwnershipTransferIntent intent, CancellationToken ct);
    Task<bool> RestoreAsync(OwnershipTransferIntent intent, OwnershipTransferCancellation decision, OidcAccessDirectory.Directory evidence, CancellationToken ct);
    Task<bool> CompleteAsync(OwnershipTransferIntent intent, OidcAccessDirectory.Directory evidence, CancellationToken ct);
}

/// <summary>Resumes only a durable intent; never creates a new intent, compensates an ambiguous write or accepts browser evidence.</summary>
public sealed class OwnershipTransferRecoveryCoordinator(IOwnershipTransferRecoverySteps steps)
{
    public async Task<OwnershipTransferRecoveryOutcome> ResumeAsync(Guid organizationId, OwnershipTransferId id, CancellationToken ct)
    {
        if (organizationId == Guid.Empty || id.IsEmpty) return OwnershipTransferRecoveryOutcome.ReviewRequired;
        var intent = await steps.LoadAsync(organizationId, id, ct);
        if (intent is null) return OwnershipTransferRecoveryOutcome.Missing;
        if (!Bound(intent, organizationId, id)) return OwnershipTransferRecoveryOutcome.ReviewRequired;
        if (intent.State == OwnershipTransferState.Completed) return OwnershipTransferRecoveryOutcome.Completed;
        if (intent.State == OwnershipTransferState.Cancelled) return OwnershipTransferRecoveryOutcome.Cancelled;
        if (!await steps.ReservationIntactAsync(intent, ct)) return OwnershipTransferRecoveryOutcome.ReviewRequired;
        if (intent.State == OwnershipTransferState.Reserved)
        {
            var remote = await steps.SendAsync(intent, ct);
            if (remote.Outcome == OwnershipTransferRemoteOutcome.CancellationVerified)
            {
                if (remote.Cancellation is not { } decision || !intent.MatchesCancellation(decision)) return OwnershipTransferRecoveryOutcome.ReviewRequired;
                var original = await steps.ReadOriginalAsync(intent, ct);
                if (original is null) return OwnershipTransferRecoveryOutcome.Pending;
                if (!OwnershipTransferLiveEvidence.MatchesOriginalRoles(intent, original)) return OwnershipTransferRecoveryOutcome.ReviewRequired;
                return await steps.RestoreAsync(intent, decision, original, ct)
                    ? OwnershipTransferRecoveryOutcome.Cancelled : OwnershipTransferRecoveryOutcome.Pending;
            }
            if (remote.Outcome != OwnershipTransferRemoteOutcome.ReceiptVerified)
                return remote.Outcome == OwnershipTransferRemoteOutcome.ReviewRequired
                    ? OwnershipTransferRecoveryOutcome.ReviewRequired : OwnershipTransferRecoveryOutcome.Pending;
            if (remote.Receipt is not { } receipt || !intent.MatchesReceipt(receipt)) return OwnershipTransferRecoveryOutcome.ReviewRequired;
            if (!await steps.RecordReceiptAsync(intent, receipt, ct)) return OwnershipTransferRecoveryOutcome.Pending;
            // Fresh DB read: a local receipt commit may have been raced by another recovery instance.
            intent = await steps.LoadAsync(organizationId, id, ct);
            if (intent is null || !Bound(intent, organizationId, id) || !intent.MatchesReceipt(receipt))
                return OwnershipTransferRecoveryOutcome.ReviewRequired;
            if (intent.State == OwnershipTransferState.Completed) return OwnershipTransferRecoveryOutcome.Completed;
        }
        if (intent.State != OwnershipTransferState.IamCommitted || intent.IamCommittedAtUtc is null ||
            !await steps.ReservationIntactAsync(intent, ct)) return OwnershipTransferRecoveryOutcome.ReviewRequired;
        // Even a valid historical receipt is not evidence that the remote role projection still agrees.
        var evidence = await steps.ReadLiveAsync(intent, ct);
        if (evidence is null) return OwnershipTransferRecoveryOutcome.Pending;
        if (!OwnershipTransferLiveEvidence.Matches(intent, evidence)) return OwnershipTransferRecoveryOutcome.ReviewRequired;
        return await steps.CompleteAsync(intent, evidence, ct)
            ? OwnershipTransferRecoveryOutcome.Completed : OwnershipTransferRecoveryOutcome.Pending;
    }

    private static bool Bound(OwnershipTransferIntent intent, Guid org, OwnershipTransferId id) =>
        intent.OrganizationId == org && intent.Id == id && GuardedOwnershipTransferClient.HasCanonicalBinding(intent);
}
