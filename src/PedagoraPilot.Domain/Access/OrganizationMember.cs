using PedagoraPilot.Domain.Common;
using PedagoraPilot.Domain.Access.Events;
using PedagoraPilot.Domain.Identifiers;

namespace PedagoraPilot.Domain.Access;

/// <summary>
/// PedagoraPilot business projection of an AuthGate identity inside one organization.
/// AuthGate owns authentication; this aggregate owns the product-side member lifecycle.
/// Role-specific tables reference this aggregate so one person may hold several roles
/// without duplicating identity data.
/// </summary>
public sealed class OrganizationMember : AggregateRoot<OrganizationMemberId>
{
    private OrganizationMember() { }

    private OrganizationMember(
        OrganizationMemberId id,
        Guid organizationId,
        Guid authGateUserId,
        string email,
        string firstName,
        string lastName) : base(id)
    {
        OrganizationId = organizationId;
        AuthGateUserId = authGateUserId;
        Email = NormalizeEmail(email);
        FirstName = Normalize(firstName, 120);
        LastName = Normalize(lastName, 120);
        IsActive = true;
        CreatedAtUtc = UpdatedAtUtc = DateTime.UtcNow;
        Version = 1;
    }

    public Guid OrganizationId { get; private set; }
    public Guid AuthGateUserId { get; private set; }
    public string Email { get; private set; } = string.Empty;
    public string FirstName { get; private set; } = string.Empty;
    public string LastName { get; private set; } = string.Empty;
    public bool IsActive { get; private set; }
    public string? PendingRoleChangeFrom { get; private set; }
    public string? PendingRoleChangeTo { get; private set; }
    public string? AccessLifecycleState { get; private set; }
    public string? AccessLifecycleRoles { get; private set; }
    public string? AccessLifecyclePrimaryRole { get; private set; }
    public string? AccessLifecycleFrom { get; private set; }

    public void BeginAccessLifecycle(string desired, string primaryRole, IReadOnlyCollection<string> roles)
    {
        if (PendingRoleChangeTo is not null || desired is not ("Suspended" or "Active" or "Revoked") ||
            string.IsNullOrWhiteSpace(primaryRole) || primaryRole.Length > 200)
            throw new DomainException("ACCESS_LIFECYCLE_REVIEW");
        if ((AccessLifecycleState is null or "Active") && IsActive && (desired is "Suspended" or "Revoked"))
        {
            var snapshot = roles.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (snapshot.Length == 0 || snapshot.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 200 || x.Contains('|')) ||
                !snapshot.Contains(primaryRole, StringComparer.OrdinalIgnoreCase) || string.Join('|', snapshot).Length > 2000)
                throw new DomainException("ACCESS_LIFECYCLE_REVIEW");
            AccessLifecycleRoles = string.Join('|', snapshot);
            AccessLifecyclePrimaryRole = primaryRole;
            AccessLifecycleFrom = "Active";
        }
        else if (AccessLifecycleState == "Suspended" && !IsActive && (desired is "Active" or "Revoked") &&
            AccessLifecyclePrimaryRole == primaryRole && AccessLifecycleRoles is not null)
        {
            AccessLifecycleFrom = "Suspended";
        }
        else throw new DomainException("ACCESS_LIFECYCLE_REVIEW");
        AccessLifecycleState = desired switch { "Suspended" => "Suspending", "Active" => "Reactivating", _ => "Revoking" };
        IsActive = false;
        UpdatedAtUtc = DateTime.UtcNow;
        Version++;
    }

    public void CompleteAccessLifecycle(string desired)
    {
        var pending = desired switch { "Suspended" => "Suspending", "Active" => "Reactivating", "Revoked" => "Revoking", _ => "" };
        if (IsActive || AccessLifecycleState != pending || AccessLifecycleRoles is null || AccessLifecycleFrom is null)
            throw new DomainException("ACCESS_LIFECYCLE_REVIEW");
        AccessLifecycleFrom = null;
        if (desired == "Active")
        {
            // Retain the ownership marker: unversioned legacy synchronization must not
            // overwrite the explicitly reconciled membership after reactivation.
            AccessLifecycleState = "Active";
            AccessLifecycleRoles = null;
            AccessLifecyclePrimaryRole = null;
            IsActive = true;
            RegisterStatusChange(true);
        }
        else if (desired == "Suspended")
        {
            AccessLifecycleState = "Suspended";
            RegisterStatusChange(false);
        }
        else
        {
            AccessLifecycleState = "Revoked";
            AccessLifecycleRoles = null;
            AccessLifecyclePrimaryRole = null;
            RegisterRevoked();
        }
    }


    // Reuse the guarded lifecycle columns; the operation binding fits the existing 32-char column.
    public bool IsReservedForOwnershipTransfer(OwnershipTransferIntent intent) =>
        !IsActive && OrganizationId == intent.OrganizationId &&
        (AuthGateUserId == intent.ActorId || AuthGateUserId == intent.TargetId) &&
        AccessLifecycleState == "OwnershipTransferPending" && AccessLifecycleFrom == intent.Id.Value.ToString("N") &&
        PendingRoleChangeFrom is null && PendingRoleChangeTo is null &&
        AccessLifecycleRoles is null && AccessLifecyclePrimaryRole is null;

    public void ReserveOwnershipTransfer(OwnershipTransferIntent intent)
    {
        if (intent.State != OwnershipTransferState.Reserved || OrganizationId != intent.OrganizationId ||
            (AuthGateUserId != intent.ActorId && AuthGateUserId != intent.TargetId) || !IsActive ||
            AccessLifecycleState is not (null or "Active") || AccessLifecycleFrom is not null ||
            AccessLifecycleRoles is not null || AccessLifecyclePrimaryRole is not null ||
            PendingRoleChangeFrom is not null || PendingRoleChangeTo is not null)
            throw new DomainException(OwnershipTransferIntent.ReviewCode);
        AccessLifecycleState = "OwnershipTransferPending";
        AccessLifecycleFrom = intent.Id.Value.ToString("N");
        IsActive = false;
        RegisterStatusChange(false);
    }

    public void CompleteOwnershipTransferReservation(OwnershipTransferIntent intent)
    {
        if (intent.State != OwnershipTransferState.IamCommitted || !IsReservedForOwnershipTransfer(intent))
            throw new DomainException(OwnershipTransferIntent.ReviewCode);
        AccessLifecycleState = "Active";
        AccessLifecycleFrom = null;
        IsActive = true;
        RegisterRoleChange(AuthGateUserId == intent.ActorId ? intent.PreviousOwnerRole : intent.ExpectedOwnerRole);
        RegisterStatusChange(true);
    }

    public void RestoreCancelledOwnershipReservation(OwnershipTransferIntent intent, OwnershipTransferCancellation decision)
    {
        if (intent.State != OwnershipTransferState.Reserved || !intent.MatchesCancellation(decision) || !IsReservedForOwnershipTransfer(intent))
            throw new DomainException(OwnershipTransferIntent.ReviewCode);
        AccessLifecycleState = "Active";
        AccessLifecycleFrom = null;
        IsActive = true;
        RegisterRoleChange(AuthGateUserId == intent.ActorId ? intent.ExpectedOwnerRole : intent.ExpectedTargetRole);
        RegisterStatusChange(true);
    }

    public void BeginRoleChange(string from, string to)
    {
        if (!IsActive || (AccessLifecycleState is not (null or "Active")) || PendingRoleChangeTo is not null || string.IsNullOrWhiteSpace(from) ||
            string.IsNullOrWhiteSpace(to) || from.Length > 200 || to.Length > 200 ||
            string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("ACCESS_ROLE_TRANSITION_CONFLICT");
        PendingRoleChangeFrom = from;
        PendingRoleChangeTo = to;
        IsActive = false;
        UpdatedAtUtc = DateTime.UtcNow;
        Version++;
    }

    public void CompleteRoleChange(string from, string to)
    {
        if (IsActive || PendingRoleChangeFrom != from || PendingRoleChangeTo != to)
            throw new DomainException("ACCESS_ROLE_TRANSITION_CONFLICT");
        PendingRoleChangeFrom = null;
        PendingRoleChangeTo = null;
        IsActive = true;
        RegisterRoleChange(to);
    }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }
    public long Version { get; private set; }

    public string DisplayName => string.Join(' ', new[] { FirstName, LastName }.Where(x => !string.IsNullOrWhiteSpace(x))).Trim();

    public static OrganizationMember Create(Guid organizationId, Guid authGateUserId, string email, string firstName, string lastName)
    {
        if (organizationId == Guid.Empty) throw new DomainException("MEMBER_ORGANIZATION_REQUIRED");
        if (authGateUserId == Guid.Empty) throw new DomainException("MEMBER_AUTHGATE_USER_REQUIRED");
        if (string.IsNullOrWhiteSpace(email)) throw new DomainException("MEMBER_EMAIL_REQUIRED");
        return new OrganizationMember(OrganizationMemberId.New(), organizationId, authGateUserId, email, firstName, lastName);
    }

    // A null marker denotes legacy data; AuthGate must independently prove Revoked.
    // Explicit suspension and all in-flight lifecycle/role transitions are ineligible.
    public bool CanBeReinvited => !IsActive && AccessLifecycleState is (null or "Revoked") &&
        PendingRoleChangeFrom is null && PendingRoleChangeTo is null;

    public void AcceptReinvitation(AccessInvitation invitation, Guid verifiedAuthGateUserId)
    {
        if (invitation.Status != AccessInvitationStatus.Processing ||
            verifiedAuthGateUserId != AuthGateUserId || !invitation.MatchesReinvitation(this))
            throw new DomainException("ACCESS_REINVITATION_REVIEW");
        // Guarded lifecycle remains authoritative; legacy mode keeps its legacy marker.
        if (AccessLifecycleState == "Revoked") AccessLifecycleState = "Active";
        AccessLifecycleFrom = null;
        AccessLifecycleRoles = null;
        AccessLifecyclePrimaryRole = null;
        FirstName = Normalize(invitation.FirstName, 120);
        LastName = Normalize(invitation.LastName, 120);
        IsActive = true;
        RegisterStatusChange(true);
    }

    public void SynchronizeIdentity(string email, string firstName, string lastName, bool active)
    {
        if (PendingRoleChangeTo is not null) throw new DomainException("ACCESS_ROLE_TRANSITION_CONFLICT");
        if (AccessLifecycleState is not null) throw new DomainException("ACCESS_LIFECYCLE_REVIEW");
        Email = NormalizeEmail(email);
        FirstName = Normalize(firstName, 120);
        LastName = Normalize(lastName, 120);
        IsActive = active;
        UpdatedAtUtc = DateTime.UtcNow;
        Version++;
    }

    public void RegisterRoleChange(string roleCode)
    {
        if (string.IsNullOrWhiteSpace(roleCode)) throw new DomainException("MEMBER_ROLE_REQUIRED");
        UpdatedAtUtc = DateTime.UtcNow;
        Version++;
        RaiseDomainEvent(new AccessMemberRoleChangedDomainEvent(OrganizationId, AuthGateUserId, roleCode.Trim()));
    }

    public void RegisterStatusChange(bool active)
    {
        UpdatedAtUtc = DateTime.UtcNow;
        Version++;
        RaiseDomainEvent(new AccessMemberStatusChangedDomainEvent(OrganizationId, AuthGateUserId, active));
    }

    public void RegisterRevoked()
    {
        UpdatedAtUtc = DateTime.UtcNow;
        Version++;
        RaiseDomainEvent(new AccessMemberRevokedDomainEvent(OrganizationId, AuthGateUserId));
    }

    private static string Normalize(string? value, int max)
    {
        var normalized = (value ?? string.Empty).Trim();
        return normalized.Length <= max ? normalized : normalized[..max];
    }
    private static string NormalizeEmail(string value)
    {
        var normalized = value.Trim().ToLowerInvariant();
        if (normalized.Length > 254) throw new DomainException("MEMBER_EMAIL_INVALID");
        return normalized;
    }
}
