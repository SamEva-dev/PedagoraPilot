using PedagoraPilot.Domain.Common;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Organizations;

namespace PedagoraPilot.Domain.Access;

public enum OwnershipTransferState { Reserved = 0, IamCommitted = 1, Completed = 2, Cancelled = 3 }

/// <summary>Historical IAM receipt. It is not proof of current IAM authority.</summary>
public sealed record OwnershipTransferReceipt(Guid OperationId, string AppId, Guid OrganizationId,
    Guid PreviousOwnerUserId, Guid NewOwnerUserId, string PreviousOwnerRole, string NewOwnerRole,
    DateTimeOffset CommittedAtUtc, string State);

public sealed record OwnershipTransferCancellation(Guid OperationId, string AppId, Guid OrganizationId,
    Guid ActorId, Guid TargetId, string ExpectedOwnerRole, string ExpectedTargetRole, string PreviousOwnerRole,
    DateTimeOffset CancelledAtUtc, string State);

/// <summary>
/// Durable-intent model for the future product transaction. Construction alone does NOT reserve
/// an organization or authorize an IAM call. The repository and transaction coordinator must persist
/// the intent and both denied member projections before sending the immutable payload.
/// No transition from an uncertain remote outcome back to a clean state is permitted.
/// </summary>
public sealed class OwnershipTransferIntent : AggregateRoot<OwnershipTransferId>
{
    public const string ReviewCode = "ACCESS_OWNERSHIP_TRANSFER_REVIEW";
    private OwnershipTransferIntent() { }

    private OwnershipTransferIntent(OwnershipTransferId id, string appId, Guid organizationId, Guid actorId,
        Guid targetId, string expectedOwnerRole, string expectedTargetRole, string previousOwnerRole) : base(id)
    {
        AppId = appId;
        OrganizationId = organizationId;
        ActorId = actorId;
        TargetId = targetId;
        ExpectedOwnerRole = expectedOwnerRole;
        ExpectedTargetRole = expectedTargetRole;
        PreviousOwnerRole = previousOwnerRole;
        State = OwnershipTransferState.Reserved;
        CreatedAtUtc = UpdatedAtUtc = DateTime.UtcNow;
        Version = 1;
    }

    public string AppId { get; private set; } = string.Empty;
    public Guid OrganizationId { get; private set; }
    public Guid ActorId { get; private set; }
    public Guid TargetId { get; private set; }
    public string ExpectedOwnerRole { get; private set; } = string.Empty;
    public string ExpectedTargetRole { get; private set; } = string.Empty;
    public string PreviousOwnerRole { get; private set; } = string.Empty;
    public OwnershipTransferState State { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }
    public DateTimeOffset? IamCommittedAtUtc { get; private set; }
    public DateTimeOffset? IamCancelledAtUtc { get; private set; }
    public DateTime? CompletedAtUtc { get; private set; }
    public long Version { get; private set; }

    public static OwnershipTransferIntent Reserve(OwnershipTransferId id, string appId, Guid organizationId,
        Guid actorId, Guid targetId, string expectedOwnerRole, string expectedTargetRole, string previousOwnerRole)
    {
        if (id.IsEmpty || organizationId == Guid.Empty || actorId == Guid.Empty || targetId == Guid.Empty || actorId == targetId ||
            !Valid(appId, 64) || !Valid(expectedOwnerRole, 128) || !Valid(expectedTargetRole, 128) || !Valid(previousOwnerRole, 128) ||
            string.Equals(expectedOwnerRole, expectedTargetRole, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(expectedOwnerRole, previousOwnerRole, StringComparison.OrdinalIgnoreCase))
            throw new DomainException(ReviewCode);
        return new(id, appId, organizationId, actorId, targetId, expectedOwnerRole, expectedTargetRole, previousOwnerRole);
    }

    private static bool Valid(string? value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max &&
        value == value.Trim() && !value.Any(char.IsControl) && !value.Contains('*');

    public bool MatchesReceipt(OwnershipTransferReceipt? receipt) => receipt is not null &&
        receipt.OperationId == Id.Value && receipt.AppId == AppId && receipt.OrganizationId == OrganizationId &&
        receipt.PreviousOwnerUserId == ActorId && receipt.NewOwnerUserId == TargetId &&
        receipt.PreviousOwnerRole == PreviousOwnerRole && receipt.NewOwnerRole == ExpectedOwnerRole &&
        receipt.State == "IamCommitted" && receipt.CommittedAtUtc != default && receipt.CommittedAtUtc.Offset == TimeSpan.Zero &&
        (IamCommittedAtUtc is null || IamCommittedAtUtc == receipt.CommittedAtUtc);

    public void RecordIamCommit(OwnershipTransferReceipt receipt)
    {
        if (!MatchesReceipt(receipt)) throw new DomainException(ReviewCode);
        // A replay must not regress a completed operation or change its historical timestamp.
        if (State is OwnershipTransferState.IamCommitted or OwnershipTransferState.Completed) return;
        if (State != OwnershipTransferState.Reserved) throw new DomainException(ReviewCode);
        IamCommittedAtUtc = receipt.CommittedAtUtc;
        State = OwnershipTransferState.IamCommitted;
        Touch();
    }

    /// <summary>Called ONLY in the future product finalization transaction, after verifying live IAM
    /// and persisting the owner change and both role projections in that same transaction.</summary>
    public void MarkCompleted(Organization organization, OrganizationMember oldOwner, OrganizationMember newOwner,
        IReadOnlyCollection<string> oldRoles, IReadOnlyCollection<string> newRoles)
    {
        if (organization.Id != OrganizationId || oldOwner.OrganizationId != OrganizationId ||
            newOwner.OrganizationId != OrganizationId || oldOwner.AuthGateUserId != ActorId || newOwner.AuthGateUserId != TargetId)
            throw new DomainException(ReviewCode);
        // Replayed completion is historical; it must never overwrite a later valid transfer.
        if (State == OwnershipTransferState.Completed) return;
        if (State != OwnershipTransferState.IamCommitted || IamCommittedAtUtc is null ||
            organization.OwnerUserId != TargetId || organization.Status != OrganizationStatus.Active ||
            !Stable(oldOwner) || !Stable(newOwner) ||
            oldRoles.Count != 1 || !oldRoles.Contains(PreviousOwnerRole, StringComparer.Ordinal) ||
            newRoles.Count != 1 || !newRoles.Contains(ExpectedOwnerRole, StringComparer.Ordinal))
            throw new DomainException(ReviewCode);
        State = OwnershipTransferState.Completed;
        CompletedAtUtc = DateTime.UtcNow;
        Touch();
    }

    public bool MatchesCancellation(OwnershipTransferCancellation? decision) => decision is not null &&
        decision.OperationId == Id.Value && decision.AppId == AppId && decision.OrganizationId == OrganizationId &&
        decision.ActorId == ActorId && decision.TargetId == TargetId && decision.ExpectedOwnerRole == ExpectedOwnerRole &&
        decision.ExpectedTargetRole == ExpectedTargetRole && decision.PreviousOwnerRole == PreviousOwnerRole &&
        decision.State == "IamCancelled" && decision.CancelledAtUtc != default && decision.CancelledAtUtc.Offset == TimeSpan.Zero &&
        IamCommittedAtUtc is null && (IamCancelledAtUtc is null || IamCancelledAtUtc == decision.CancelledAtUtc);

    public void MarkCancelled(OwnershipTransferCancellation decision, Organization organization,
        OrganizationMember oldOwner, OrganizationMember candidate, IReadOnlyCollection<string> oldRoles, IReadOnlyCollection<string> candidateRoles)
    {
        if (!MatchesCancellation(decision) || organization.Id != OrganizationId ||
            oldOwner.OrganizationId != OrganizationId || candidate.OrganizationId != OrganizationId ||
            oldOwner.AuthGateUserId != ActorId || candidate.AuthGateUserId != TargetId) throw new DomainException(ReviewCode);
        if (State == OwnershipTransferState.Cancelled) return;
        if (State != OwnershipTransferState.Reserved || organization.OwnerUserId != ActorId || organization.Status != OrganizationStatus.Active ||
            !Stable(oldOwner) || !Stable(candidate) || oldRoles.Count != 1 || !oldRoles.Contains(ExpectedOwnerRole, StringComparer.Ordinal) ||
            candidateRoles.Count != 1 || !candidateRoles.Contains(ExpectedTargetRole, StringComparer.Ordinal)) throw new DomainException(ReviewCode);
        IamCancelledAtUtc = decision.CancelledAtUtc;
        State = OwnershipTransferState.Cancelled;
        Touch();
    }

    // Both projections must be explicitly managed, so stale unversioned Legacy sync is ignored.
    private static bool Stable(OrganizationMember member) => member.IsActive && member.PendingRoleChangeFrom is null &&
        member.PendingRoleChangeTo is null && member.AccessLifecycleState == "Active" &&
        member.AccessLifecycleRoles is null && member.AccessLifecyclePrimaryRole is null && member.AccessLifecycleFrom is null;

    private void Touch() { UpdatedAtUtc = DateTime.UtcNow; Version++; }
}
