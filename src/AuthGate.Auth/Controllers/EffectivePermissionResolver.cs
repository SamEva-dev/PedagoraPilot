using AuthGate.Auth.Application.Common.Clients;
using AuthGate.Auth.Application.Common.Interfaces;
using AuthGate.Auth.Infrastructure.Persistence;
using AuthGate.Auth.Domain.Entities;
using AuthGate.Auth.Domain.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AuthGate.Auth.Controllers;

public sealed record EffectivePermissionSnapshot(Guid Subject, string ApplicationCode, Guid? OrganizationId,
    IReadOnlyList<string> Permissions, IReadOnlyList<string> ExplicitAllowOverrides,
    IReadOnlyList<string> ContextualScopes, bool PermissionsResolved, int Version)
{
    // Generic evidence, not a business authorization decision.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ScopedMembershipVerified { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? VerifiedMembershipTemplateRole { get; init; }
}

// Internal HTTP result adapter, not an MVC endpoint. Callers must authenticate and resolve context first.
[NonController]
internal sealed class EffectivePermissionResolver(IConfiguration configuration, AuthDbContext db,
    IUserRoleService roles, UserManager<User> users) : ControllerBase
{
    internal async Task<IActionResult> ResolveAsync(Guid subject, string clientId, string applicationCode,
        bool requiresOrganization, Guid? organizationId, int version, CancellationToken ct)
    {
        var strict = ScopedMembershipPolicy.IsRequired(configuration, clientId);
        var identity = await users.FindByIdAsync(subject.ToString("D"));
        if (!AuthGate.Auth.Oidc.ApplicationEnrollmentPolicy.IsEligible(identity, DateTime.UtcNow) ||
            await users.IsLockedOutAsync(identity!)) return Forbid();

        // Scoped memberships are authoritative when present, including suspended
        // and revoked rows. Legacy UserAppAccess is considered only where the
        // application has no scoped memberships for this identity at all.
        var scoped = db.Set<UserApplicationOrganizationMembership>().AsNoTracking()
            .Where(x => x.UserId == subject && (x.ApplicationCode == applicationCode || x.AppId == clientId));
        bool activeMembership;
        if (organizationId is { } orgId)
        {
            if (orgId == Guid.Empty) return BadRequest(new { code = "ORGANIZATION_REQUIRED" });
            var legacy = db.Set<UserAppAccess>().AsNoTracking().Where(x => x.UserId == subject
                && x.AppId == clientId && x.ApplicationCode == applicationCode
                && x.OrganizationId == orgId && x.Status == "Active" && !strict && !scoped.Any());
            activeMembership = await scoped.Where(x => x.AppId == clientId && x.ApplicationCode == applicationCode
                && x.OrganizationId == orgId && x.Status == "Active").Select(x => x.UserId)
                .Concat(legacy.Select(x => x.UserId)).AnyAsync(ct);
        }
        else
        {
            // Organization-less products never inherit a tenant's permissions.
            activeMembership = !requiresOrganization &&
                await db.Set<UserAppAccess>().AsNoTracking().AnyAsync(x => x.UserId == subject
                    && x.AppId == clientId && x.ApplicationCode == applicationCode
                    && x.OrganizationId == null && x.Status == "Active", ct);
        }
        if (!activeMembership) return Forbid();
        if (strict && (identity!.MustChangePassword || !requiresOrganization || organizationId is null ||
            await scoped.CountAsync(x => x.OrganizationId == organizationId.Value, ct) != 1 ||
            !await scoped.AnyAsync(x => x.AppId == clientId && x.ApplicationCode == applicationCode &&
                x.OrganizationId == organizationId.Value && x.Status == "Active", ct))) return Forbid();

        if (version != 1)
        {
            var policy = VersionedAuthorizationPolicy.Resolve(configuration, applicationCode, version);
            if (policy is null || organizationId is null)
                return BadRequest(new { code = "AUTHORIZATION_VERSION_UNSUPPORTED" });
            if (!policy.Enabled)
                return Conflict(new { code = "AUTHORIZATION_V2_NOT_ENABLED" });

            var membership = await scoped.SingleOrDefaultAsync(x => x.AppId == clientId && x.ApplicationCode == applicationCode &&
                x.OrganizationId == organizationId.Value && x.Status == "Active", ct);
            if (membership is null)
                return Conflict(new { code = "AUTHORIZATION_V2_SCOPED_MEMBERSHIP_REQUIRED" });
            var roleNames = await roles.GetUserRolesAsync(identity!, applicationCode, organizationId, ct);
            if (roleNames.Count != 1 || !string.Equals(roleNames[0], membership.InitialRole, StringComparison.Ordinal))
                return Conflict(new { code = "AUTHORIZATION_V2_ROLE_REVIEW_REQUIRED" });

            // Existing exceptions and custom role templates need a dedicated migration;
            // they cannot be reinterpreted merely because a V1 code matches a V2 code.
            var hasOverrides = await db.Set<UserPermissionOverride>().AsNoTracking().AnyAsync(x =>
                x.UserId == subject && x.ApplicationCode == applicationCode &&
                x.OrganizationId == organizationId.Value, ct);
            var normalizedRole = roleNames[0].ToUpperInvariant();
            var hasCustomRole = await db.Roles.AsNoTracking().AnyAsync(x =>
                x.ApplicationCode == applicationCode && x.OrganizationId == organizationId.Value &&
                x.NormalizedName == normalizedRole, ct);
            var approvedRole = policy.GetApprovedRole(clientId, organizationId.Value, subject,
                membership.GetApprovedRole(version));
            var permissionsV2 = policy.ResolveGrants(roleNames[0], approvedRole, hasOverrides, hasCustomRole);
            if (permissionsV2 is null)
                return Conflict(new { code = "AUTHORIZATION_V2_MIGRATION_REVIEW_REQUIRED" });

            return Ok(new EffectivePermissionSnapshot(subject, applicationCode, organizationId,
                permissionsV2, Array.Empty<string>(), Array.Empty<string>(), true, 2));
        }

        // Source of truth: AuthGate's scoped role assignments and overrides.
        // Unknown, suspended or out-of-scope permissions never get through.
        var granted = await roles.GetUserPermissionsAsync(identity!, applicationCode, organizationId, ct);
        var activeCatalog = await db.Set<Permission>().AsNoTracking()
            .Where(p => p.IsActive && p.ApplicationCode == applicationCode &&
                (p.OrganizationId == null || p.OrganizationId == organizationId))
            .Select(p => p.Code).ToArrayAsync(ct);
        var catalog = activeCatalog.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var permissions = granted.Where(catalog.Contains)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

        // Contextual scopes are NOT ordinary permission-catalog grants. Only emit
        // exact claims backed by ACTIVE ProductScopeAssignments/configured templates
        // as configured by each application.
        // A matching permission override alone is never a scope grant.
        var contextualScopes = await ResolveVerifiedScopesAsync(
            subject, clientId, applicationCode, organizationId, granted, ct);

        // Explicit ALLOW overrides may extend a role template. The product API
        // applies its own product-context policy before accepting these grants.
        var explicitAllows = organizationId is null ? Array.Empty<string>() :
            await db.Set<UserPermissionOverride>().AsNoTracking()
                .Where(x => x.UserId == subject && x.ApplicationCode == applicationCode &&
                    x.OrganizationId == organizationId.Value && x.Enabled)
                .Select(x => x.PermissionCode).ToArrayAsync(ct);
        explicitAllows = explicitAllows.Where(catalog.Contains)
            .Intersect(permissions, StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();

        var verifiedRole = strict && organizationId is { } tenant
            ? await ResolveVerifiedTemplateRoleAsync(subject, clientId, applicationCode, tenant, ct) : null;
        return Ok(new EffectivePermissionSnapshot(subject, applicationCode, organizationId,
            permissions, explicitAllows, contextualScopes, true, 1) { ScopedMembershipVerified = strict, VerifiedMembershipTemplateRole = verifiedRole });
    }

    private async Task<string?> ResolveVerifiedTemplateRoleAsync(Guid subject, string clientId,
        string applicationCode, Guid organizationId, CancellationToken ct)
    {
        var memberships = await db.Set<UserApplicationOrganizationMembership>().AsNoTracking()
            .Where(m => m.UserId == subject && (m.ApplicationCode == applicationCode || m.AppId == clientId) &&
                m.OrganizationId == organizationId)
            .Select(m => new { m.AppId, m.ApplicationCode, m.Status, m.InitialRole }).Take(2).ToArrayAsync(ct);
        if (memberships.Length != 1 || memberships[0].AppId != clientId ||
            memberships[0].ApplicationCode != applicationCode || memberships[0].Status != "Active" ||
            string.IsNullOrWhiteSpace(memberships[0].InitialRole)) return null;
        var role = memberships[0].InitialRole!;
        var normalized = role.ToUpperInvariant();
        var templates = await db.Roles.AsNoTracking().Where(r => r.ApplicationCode == applicationCode &&
            r.NormalizedName == normalized && (r.OrganizationId == null || r.OrganizationId == organizationId))
            .Select(r => r.OrganizationId).Take(2).ToArrayAsync(ct);
        return templates.Length == 1 && templates[0] is null ? role : null;
    }

    private async Task<string[]> ResolveVerifiedScopesAsync(
        Guid subject, string clientId, string applicationCode, Guid? organizationId,
        IEnumerable<string> granted, CancellationToken ct)
    {
        if (organizationId is null)
            return [];
        var scopePolicy = ApplicationScopeClaimPolicy.Resolve(configuration, applicationCode);
        if (scopePolicy is null || !string.Equals(scopePolicy.ClientId, clientId, StringComparison.Ordinal))
            return [];
        var assignments = await db.Set<ProductScopeAssignment>().AsNoTracking()
            .Where(x => x.UserId == subject && x.AppId == clientId &&
                x.OrganizationId == organizationId.Value && x.Active)
            .ToListAsync(ct);
        var effective = granted.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return assignments
            .Select(a => scopePolicy.Render(a, subject, organizationId.Value))
            .Where(s => s is not null && effective.Contains(s))
            .Select(s => s!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

}
