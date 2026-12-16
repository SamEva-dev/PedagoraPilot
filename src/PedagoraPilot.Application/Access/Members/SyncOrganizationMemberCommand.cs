using DomainRelay.Abstractions;
using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Application.Abstractions.Messaging;
using PedagoraPilot.Contracts.Provisioning;

namespace PedagoraPilot.Application.Access.Members;

public sealed record SyncOrganizationMemberCommand(
    Guid OrganizationId,
    Guid AuthGateUserId,
    string Email,
    string FirstName,
    string LastName,
    IReadOnlyCollection<string> Roles,
    bool Active,
    bool CreateOwnerOnly = false) : ICommand<ProvisionOrganizationMemberResponse>;

public sealed class SyncOrganizationMemberCommandHandler(
    PedagoraPilot.Application.Abstractions.Persistence.IOrganizationRepository organizations,
    PedagoraPilot.Application.Abstractions.Persistence.IOrganizationMemberRepository members,
    PedagoraPilot.Application.Abstractions.Persistence.IAccessInvitationRepository invitations)
    : IRequestHandler<SyncOrganizationMemberCommand, ProvisionOrganizationMemberResponse>
{
    public async Task<ProvisionOrganizationMemberResponse> Handle(SyncOrganizationMemberCommand request, CancellationToken ct)
    {
        if (request.OrganizationId == Guid.Empty || request.AuthGateUserId == Guid.Empty)
            throw new ArgumentException("OrganizationId and AuthGateUserId are required.");
        var organization = await organizations.GetByIdAsync(request.OrganizationId, false, ct)
            ?? throw new PedagoraPilot.Application.Common.Errors.NotFoundApplicationException("ORGANIZATION_NOT_FOUND");

        // Check every role synchronization, including outbox retries and reactivation.
        // Reject incompatible role sets before touching the tracked member or its profiles.
        if (!OrganizationRoleCompatibilityPolicy.IsAllowed(request.Roles))
            throw new ConflictApplicationException(OrganizationRoleCompatibilityPolicy.ConflictKey);

        var member = await members.GetByAuthGateUserAsync(request.OrganizationId, request.AuthGateUserId, true, ct);
        if (request.CreateOwnerOnly)
        {
            if (!request.Active || organization.OwnerUserId != request.AuthGateUserId ||
                organization.Status is not (PedagoraPilot.Domain.Organizations.OrganizationStatus.Active or PedagoraPilot.Domain.Organizations.OrganizationStatus.Draft) ||
                request.Roles.Count != 1 || !request.Roles.Contains(PedagoraPilot.Security.Contracts.PedagoraPilotRoleCodes.OrganizationAdministrator, StringComparer.Ordinal))
                throw new ConflictApplicationException("REGISTRATION_STATE_CHANGED");
            // A concurrent provisioning or an inactive membership must never be overwritten.
            if (member is not null)
                throw new ConflictApplicationException("REGISTRATION_STATE_CHANGED");
        }
        // This legacy synchronization has no remote lifecycle version. It cannot safely
        // overwrite a membership managed by the explicit guarded lifecycle, including
        // after reactivation. Acknowledge the persisted product state, not the stale payload.
        if (member is { AccessLifecycleState: not null })
            return new ProvisionOrganizationMemberResponse(member.Id.Value, member.AuthGateUserId, member.IsActive ? "Active" : "Inactive");
        if (member is { IsActive: false } && await invitations.Query(false).AnyAsync(x =>
            x.OrganizationId == request.OrganizationId && x.ReinvitedAuthGateUserId == request.AuthGateUserId &&
            (x.Status == AccessInvitationStatus.WaitingForCapacity || x.Status == AccessInvitationStatus.Processing ||
             (x.Status == AccessInvitationStatus.Pending && x.ExpiresAtUtc > DateTime.UtcNow) ||
             (x.LastAttemptAtUtc != null && x.Status != AccessInvitationStatus.Accepted)), ct))
            return new ProvisionOrganizationMemberResponse(member.Id.Value, member.AuthGateUserId, "Inactive");
        if (member is null)
        {
            member = PedagoraPilot.Domain.Access.OrganizationMember.Create(
                request.OrganizationId, request.AuthGateUserId, request.Email, request.FirstName, request.LastName);
            if (!request.Active) member.SynchronizeIdentity(request.Email, request.FirstName, request.LastName, false);
            await members.AddAsync(member, ct);
        }
        else
        {
            member.SynchronizeIdentity(request.Email, request.FirstName, request.LastName, request.Active);
        }

        await members.SyncRoleProfilesAsync(member, request.Roles, request.Active, ct);
        return new ProvisionOrganizationMemberResponse(member.Id.Value, member.AuthGateUserId, request.Active ? "Active" : "Inactive");
    }
}
