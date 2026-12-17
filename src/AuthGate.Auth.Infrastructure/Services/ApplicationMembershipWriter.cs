using AuthGate.Auth.Domain.Entities;
using AuthGate.Auth.Application.Common.Clients;
using AuthGate.Auth.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AuthGate.Auth.Infrastructure.Services;

/// <summary>
/// Shared, application-neutral writer for an organization's scoped access.
/// The caller owns the transaction/SaveChanges; duplicate retries update the same key.
/// </summary>
public static class ApplicationMembershipWriter
{
    public static async Task EnsureActiveAsync(
        AuthDbContext db, Guid userId, string clientId, string applicationCode,
        Guid organizationId, string? initialRole, CancellationToken ct, ApplicationAccessPolicy accessPolicy,
        bool reactivateRevoked = false,
        string? approvedRole = null, int? approvedAuthorizationVersion = null)
    {
        if (userId == Guid.Empty || organizationId == Guid.Empty || string.IsNullOrWhiteSpace(clientId))
            throw new ArgumentException("A user, application and organization are required.");

        var membership = await db.UserApplicationOrganizationMemberships.SingleOrDefaultAsync(
            x => x.UserId == userId && x.AppId == clientId && x.OrganizationId == organizationId, ct);
        var now = DateTime.UtcNow;
        ArgumentNullException.ThrowIfNull(accessPolicy);
        if (accessPolicy.PreserveScopedMemberships && membership is null)
        {
            var previous = await db.UserAppAccess.AsNoTracking().SingleOrDefaultAsync(
                x => x.UserId == userId && x.AppId == clientId, ct);
            var hasScoped = await db.UserApplicationOrganizationMemberships.AnyAsync(
                x => x.UserId == userId && x.AppId == clientId, ct);
            // Preserve the original legacy organization before a second membership disables fallback.
            // Never derive its role from an app-wide Identity role or the new invitation.
            if (!hasScoped && previous?.OrganizationId is Guid previousOrg && previousOrg != organizationId)
            {
                if (previous.Status == "Active" && string.IsNullOrWhiteSpace(previous.InitialRole))
                    throw new InvalidOperationException(accessPolicy.MissingRoleError);
                db.UserApplicationOrganizationMemberships.Add(new UserApplicationOrganizationMembership
                {
                    UserId = userId, AppId = clientId, ApplicationCode = applicationCode,
                    OrganizationId = previousOrg, Status = previous.Status,
                    InitialRole = previous.InitialRole, GrantedAtUtc = previous.GrantedAtUtc,
                    CreatedAtUtc = now
                });
            }
        }
        if (membership is null)
        {
            var newMembership = new UserApplicationOrganizationMembership
            {
                UserId = userId,
                AppId = clientId,
                ApplicationCode = applicationCode,
                OrganizationId = organizationId,
                Status = "Active",
                InitialRole = initialRole,
                GrantedAtUtc = now,
                CreatedAtUtc = now
            };
            // Only a trusted, already validated provisioning request can approve a NEW grant.
            // Existing rows, retries and explicit reactivations never receive a new approval here.
            if (!reactivateRevoked && approvedRole is not null &&
                approvedAuthorizationVersion is > 1 &&
                string.Equals(initialRole, approvedRole, StringComparison.Ordinal))
                newMembership.ApproveAuthorizationRole(approvedAuthorizationVersion.Value, approvedRole);
            db.UserApplicationOrganizationMemberships.Add(newMembership);

            // Initial scope is part of a NEW trusted administrator grant, never a
            // repair of legacy access or an implicit reactivation of removed scopes.
            var initialScopeRole = accessPolicy.GetInitialOrganizationScopeRole(clientId, initialRole);
            if (!reactivateRevoked && initialScopeRole is not null &&
                !await db.UserAppAccess.AsNoTracking().AnyAsync(x => x.UserId == userId &&
                    x.AppId == clientId && x.OrganizationId == organizationId, ct) &&
                !await db.ProductScopeAssignments.AnyAsync(x => x.UserId == userId &&
                    x.AppId == clientId && x.OrganizationId == organizationId, ct) &&
                !db.ProductScopeAssignments.Local.Any(x => x.UserId == userId &&
                    x.AppId == clientId && x.OrganizationId == organizationId))
            {
                db.ProductScopeAssignments.Add(new ProductScopeAssignment
                {
                    Id = Guid.NewGuid(), UserId = userId, AppId = clientId,
                    OrganizationId = organizationId, Role = initialScopeRole,
                    Scope = "organization", Active = true, CreatedAtUtc = now
                });
            }
        }
        else
        {
            if (!string.Equals(membership.ApplicationCode, applicationCode, StringComparison.Ordinal))
                throw new InvalidOperationException("application_membership.not_active");
            // Idempotent provisioning cannot reactivate suspended/revoked access by accident.
            if (membership.Status != "Active" && (!reactivateRevoked || membership.Status != "Revoked"))
                throw new InvalidOperationException("application_membership.not_active");
            if (!string.IsNullOrWhiteSpace(membership.InitialRole))
            {
                if (!string.IsNullOrWhiteSpace(initialRole) &&
                    !string.Equals(membership.InitialRole, initialRole, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(accessPolicy.RoleConflictError);
                initialRole = membership.InitialRole;
            }
            membership.ApplicationCode = applicationCode;
            membership.InitialRole = initialRole;
            membership.Status = "Active";
            membership.UpdatedAtUtc = now;
        }
    }
}
