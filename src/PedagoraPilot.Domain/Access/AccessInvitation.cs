using System.Security.Cryptography;
using System.Text;
using PedagoraPilot.Domain.Access.Events;
using PedagoraPilot.Domain.Common;
using PedagoraPilot.Domain.Identifiers;

namespace PedagoraPilot.Domain.Access;

public enum AccessInvitationStatus
{
    Pending = 0,
    Processing = 1,
    Accepted = 2,
    Failed = 3,
    Cancelled = 4,
    Expired = 5,
    WaitingForCapacity = 6
}

/// <summary>
/// Product-owned invitation. AuthGate owns identity/authentication only; PedagoraPilot owns
/// who is being invited into a Pedagora organization, with which product role and scope.
/// </summary>
public sealed class AccessInvitation : AggregateRoot<AccessInvitationId>
{
    private AccessInvitation() { }

    private AccessInvitation(AccessInvitationId id, Guid organizationId, string email, string firstName,
        string lastName, string requestedRole, string tokenHash, Guid invitedByUserId, DateTime expiresAtUtc) : base(id)
    {
        OrganizationId = organizationId;
        Email = NormalizeEmail(email);
        FirstName = Normalize(firstName, 120);
        LastName = Normalize(lastName, 120);
        RequestedRole = Normalize(requestedRole, 128);
        TokenHash = tokenHash;
        InvitedByUserId = invitedByUserId;
        Status = AccessInvitationStatus.Pending;
        ExpiresAtUtc = expiresAtUtc;
        CreatedAtUtc = UpdatedAtUtc = DateTime.UtcNow;
        Version = 1;
    }

    public Guid OrganizationId { get; private set; }
    public string Email { get; private set; } = string.Empty;
    public string FirstName { get; private set; } = string.Empty;
    public string LastName { get; private set; } = string.Empty;
    public string RequestedRole { get; private set; } = string.Empty;
    public string TokenHash { get; private set; } = string.Empty;
    public AccessInvitationStatus Status { get; private set; }
    public Guid InvitedByUserId { get; private set; }
    public Guid? AcceptedAuthGateUserId { get; private set; }
    // Existing members use the same FIFO but never receive an account invitation.
    public Guid? AssignmentAuthGateUserId { get; private set; }
    public Guid? ReinvitedAuthGateUserId { get; private set; }
    public long? ReinvitedMemberVersion { get; private set; }
    public Guid? SiteId { get; private set; }
    public Guid? ProgramId { get; private set; }
    public Guid? CohortId { get; private set; }
    public Guid? ExamSessionId { get; private set; }
    public string? Phone { get; private set; }
    public DateOnly? BirthDate { get; private set; }
    public DateOnly? EnrolledOn { get; private set; }
    public DateTime ExpiresAtUtc { get; private set; }
    public DateTime? AcceptedAtUtc { get; private set; }
    public DateTime? LastAttemptAtUtc { get; private set; }
    public string? FailureReason { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }
    public long Version { get; private set; }

    public static (AccessInvitation Invitation, string Token) Create(Guid organizationId, string email, string firstName,
        string lastName, string requestedRole, Guid invitedByUserId, int expirationDays = 7,
        Guid? siteId = null, Guid? programId = null, Guid? cohortId = null, Guid? examSessionId = null,
        string? phone = null, DateOnly? birthDate = null, DateOnly? enrolledOn = null,
        bool waitForCapacity = false, Guid? assignmentAuthGateUserId = null)
    {
        if (organizationId == Guid.Empty) throw new DomainException("ACCESS_INVITATION_ORGANIZATION_REQUIRED");
        if (invitedByUserId == Guid.Empty) throw new DomainException("ACCESS_INVITATION_INVITER_REQUIRED");
        if (string.IsNullOrWhiteSpace(email)) throw new DomainException("ACCESS_INVITATION_EMAIL_REQUIRED");
        if (string.IsNullOrWhiteSpace(requestedRole)) throw new DomainException("ACCESS_INVITATION_ROLE_REQUIRED");

        if ((waitForCapacity && (!cohortId.HasValue || cohortId.Value == Guid.Empty)) ||
            (assignmentAuthGateUserId.HasValue && (!waitForCapacity || assignmentAuthGateUserId.Value == Guid.Empty)))
            throw new DomainException("ACCESS_INVITATION_SCOPE_INVALID");
        var token = NewToken();
        var hash = ComputeTokenHash(token);
        var entity = new AccessInvitation(AccessInvitationId.New(), organizationId, email, firstName, lastName,
            requestedRole, hash, invitedByUserId, DateTime.UtcNow.AddDays(expirationDays))
        {
            SiteId = siteId,
            ProgramId = programId,
            CohortId = cohortId,
            ExamSessionId = examSessionId,
            Phone = string.IsNullOrWhiteSpace(phone) ? null : Normalize(phone, 40),
            BirthDate = birthDate,
            EnrolledOn = enrolledOn,
            AssignmentAuthGateUserId = assignmentAuthGateUserId
        };
        if (waitForCapacity)
        {
            entity.Status = AccessInvitationStatus.WaitingForCapacity;
            // No public token, no expiry countdown, and no dispatch event while waiting.
            entity.ExpiresAtUtc = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
            entity.RaiseDomainEvent(new CohortCapacityQueueChangedDomainEvent(organizationId, cohortId!.Value));
            return (entity, string.Empty);
        }
        entity.RaiseDomainEvent(new AccessInvitationCreatedDomainEvent(entity.Id, entity.OrganizationId, token));
        return (entity, token);
    }

    public string ActivateForCapacity(int expirationDays = 7)
    {
        if (Status != AccessInvitationStatus.WaitingForCapacity || AssignmentAuthGateUserId.HasValue || expirationDays <= 0)
            throw new DomainException("ACCESS_INVITATION_NOT_PENDING");
        var token = NewToken();
        TokenHash = ComputeTokenHash(token);
        Status = AccessInvitationStatus.Pending;
        ExpiresAtUtc = DateTime.UtcNow.AddDays(expirationDays);
        UpdatedAtUtc = DateTime.UtcNow;
        Version++;
        RaiseDomainEvent(new AccessInvitationCreatedDomainEvent(Id, OrganizationId, token));
        return token;
    }

    public void CompleteCapacityAssignment(Guid authGateUserId)
    {
        if (Status != AccessInvitationStatus.WaitingForCapacity || AssignmentAuthGateUserId != authGateUserId || authGateUserId == Guid.Empty)
            throw new DomainException("ACCESS_INVITATION_NOT_PENDING");
        // No public acceptance/identity provisioning is needed for an existing member.
        Status = AccessInvitationStatus.Processing;
        Accept(authGateUserId);
    }

    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    // A new invitation is bound to the exact inactive membership generation.
    // Legacy inactive rows still require a positively confirmed revoked IAM row.
    public void BindReinvitation(OrganizationMember member)
    {
        if (Status is not (AccessInvitationStatus.Pending or AccessInvitationStatus.WaitingForCapacity) || AssignmentAuthGateUserId.HasValue || ReinvitedAuthGateUserId.HasValue ||
            !member.CanBeReinvited || member.OrganizationId != OrganizationId ||
            !string.Equals(member.Email, Email, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("ACCESS_REINVITATION_REVIEW");
        ReinvitedAuthGateUserId = member.AuthGateUserId;
        ReinvitedMemberVersion = member.Version;
    }

    public bool MatchesReinvitation(OrganizationMember member) =>
        ReinvitedAuthGateUserId.HasValue && ReinvitedMemberVersion.HasValue &&
        member.CanBeReinvited && member.OrganizationId == OrganizationId &&
        member.AuthGateUserId == ReinvitedAuthGateUserId.Value &&
        member.Version == ReinvitedMemberVersion.Value &&
        string.Equals(member.Email, Email, StringComparison.OrdinalIgnoreCase);

    public bool MatchesToken(string token) => FixedEquals(TokenHash, ComputeTokenHash(token));
    public bool IsUsable(DateTime utcNow) => Status == AccessInvitationStatus.Pending && ExpiresAtUtc > utcNow;

    public void MarkProcessing()
    {
        if (Status != AccessInvitationStatus.Pending) return;
        Status = AccessInvitationStatus.Processing;
        Version++;
        LastAttemptAtUtc = UpdatedAtUtc = DateTime.UtcNow;
        FailureReason = null;
    }

    public void MarkPendingAfterDispatch()
    {
        if (Status != AccessInvitationStatus.Processing) return;
        Status = AccessInvitationStatus.Pending;
        Version++;
        UpdatedAtUtc = DateTime.UtcNow;
    }

    public void Accept(Guid authGateUserId)
    {
        if (authGateUserId == Guid.Empty) throw new DomainException("ACCESS_INVITATION_AUTH_USER_REQUIRED");
        if (Status == AccessInvitationStatus.WaitingForCapacity) throw new DomainException("ACCESS_INVITATION_NOT_PENDING");
        AcceptedAuthGateUserId = authGateUserId;
        Status = AccessInvitationStatus.Accepted;
        Version++;
        AcceptedAtUtc = UpdatedAtUtc = DateTime.UtcNow;
        FailureReason = null;
        RaiseDomainEvent(new AccessInvitationAcceptedDomainEvent(Id, OrganizationId, authGateUserId));
    }

    public void Fail(string reason)
    {
        Status = AccessInvitationStatus.Failed;
        Version++;
        FailureReason = Normalize(reason, 2000);
        LastAttemptAtUtc = UpdatedAtUtc = DateTime.UtcNow;
    }

    public void RecordRetryableFailure(string reason)
    {
        if (Status == AccessInvitationStatus.WaitingForCapacity) throw new DomainException("ACCESS_INVITATION_NOT_PENDING");
        Status = AccessInvitationStatus.Pending;
        Version++;
        FailureReason = Normalize(reason, 2000);
        LastAttemptAtUtc = UpdatedAtUtc = DateTime.UtcNow;
    }

    public void Cancel()
    {
        if (Status is AccessInvitationStatus.Accepted or AccessInvitationStatus.Cancelled) return;
        if (CohortId.HasValue) RaiseDomainEvent(new CohortCapacityQueueChangedDomainEvent(OrganizationId, CohortId.Value));
        Status = AccessInvitationStatus.Cancelled;
        Version++;
        UpdatedAtUtc = DateTime.UtcNow;
    }

    public void Expire(DateTime utcNow)
    {
        if (Status == AccessInvitationStatus.Pending && ExpiresAtUtc <= utcNow)
        {
            Status = AccessInvitationStatus.Expired;
            Version++;
            UpdatedAtUtc = utcNow;
        }
    }

    private static string Normalize(string? value, int max)
    {
        var v = (value ?? string.Empty).Trim();
        return v.Length <= max ? v : v[..max];
    }

    private static string NormalizeEmail(string value)
    {
        var v = value.Trim().ToLowerInvariant();
        if (v.Length > 254) throw new DomainException("ACCESS_INVITATION_EMAIL_INVALID");
        return v;
    }

    public static string ComputeTokenHash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim()))).ToLowerInvariant();
    private static bool FixedEquals(string left, string right) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
}
