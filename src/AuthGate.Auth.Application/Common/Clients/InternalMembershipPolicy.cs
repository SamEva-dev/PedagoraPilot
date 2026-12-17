using AuthGate.Auth.Application.Common.Clients;
using AuthGate.Auth.Application.Compatibility.LegacyAuthorization.Snapshots.LocaGuest;
using Microsoft.Extensions.Configuration;

namespace AuthGate.Auth.Controllers;

public sealed record InternalMembershipPolicy(bool RequireCanonicalRole, bool AllowVersion2Provisioning,
    bool SuppressLegacyRows, bool ScopeTokenRevocation, string[] CanonicalRoles, string[] InvitableRoles,
    string[] ProtectedRoles, string CanonicalRoleError, string VersionError, string RoleError, string StatusError)
{
    public bool IsProtectedRole(string? role) => role is not null && ProtectedRoles.Contains(role, StringComparer.OrdinalIgnoreCase);

    public static InternalMembershipPolicy Resolve(IConfiguration configuration, string applicationCode)
    {
        var section = configuration.GetSection("InternalMembershipPolicies:Applications").GetSection(applicationCode);
        var strict = AuthorizationPolicyMigration.RequiresExplicitPolicies(configuration, applicationCode);
        if (!section.Exists())
        {
            if (strict) throw new InvalidOperationException("AUTH_MEMBERSHIP_POLICY_REQUIRED");
            return Legacy(applicationCode);
        }
        if (strict && new[] { "RequireCanonicalRole", "AllowVersion2Provisioning", "SuppressLegacyRows", "ScopeTokenRevocation" }
                .Any(key => !bool.TryParse(section[key], out _)))
            throw new InvalidOperationException("AUTH_MEMBERSHIP_POLICY_FLAGS_REQUIRED");
        string[] Values(string key) => section.GetSection(key).GetChildren().Select(x => x.Value ?? "").ToArray();
        var canonical = Values("CanonicalRoles");
        var invitable = Values("InvitableRoles");
        var protect = Values("ProtectedRoles");
        var require = section.GetValue<bool>("RequireCanonicalRole");
        var v2 = section.GetValue<bool>("AllowVersion2Provisioning");
        if (new[] { canonical, invitable, protect }.Any(values =>
                values.Any(x => string.IsNullOrWhiteSpace(x) || x != x.Trim()) ||
                values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != values.Length) ||
            ((require || v2) && (canonical.Length == 0 ||
                invitable.Any(x => !canonical.Contains(x, StringComparer.Ordinal)))) ||
            invitable.Intersect(protect, StringComparer.OrdinalIgnoreCase).Any())
            throw new InvalidOperationException("Invalid internal membership policy.");
        return new(require, v2, section.GetValue<bool>("SuppressLegacyRows"),
            section.GetValue<bool>("ScopeTokenRevocation"), canonical, invitable, protect,
            section["CanonicalRoleError"] ?? "application_access.canonical_role_required",
            section["VersionError"] ?? "application_access.version_provisioning_context_required",
            section["RoleError"] ?? "application_access.owner_role_protected",
            section["StatusError"] ?? "application_access.owner_membership_protected");
    }

    public static void ValidateExplicitPolicies(IConfiguration configuration)
    {
        var clients = configuration.GetSection("ClientApplications:Clients").GetChildren().ToArray();
        foreach (var entry in configuration.GetSection(AuthorizationPolicyMigration.Section).GetChildren())
        {
            if (!bool.TryParse(entry.Value, out var enabled))
                throw new InvalidOperationException("AUTH_EXPLICIT_POLICY_FLAG_INVALID");
            if (!enabled) continue;
            var code = entry.Key;
            var registered = clients.Where(c => c.GetValue<bool>("Enabled") &&
                string.Equals(c["ApplicationCode"]?.Trim(), code, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (registered.Length == 0)
                throw new InvalidOperationException("AUTH_EXPLICIT_POLICY_APPLICATION_UNKNOWN");
            var policy = Resolve(configuration, code);
            if (policy.AllowVersion2Provisioning &&
                (!configuration.GetSection("VersionedAuthorization:Applications").GetSection(code).GetSection("Versions:2").Exists() ||
                 !configuration.GetSection("AuthorizationCatalogs:Applications").GetSection(code).GetSection("Versions:2").Exists()))
                throw new InvalidOperationException("AUTH_VERSIONED_POLICY_AND_CATALOG_REQUIRED");
            foreach (var client in registered.Where(c => c.GetValue<bool>("RequiresOrganization") && (c.GetValue<bool>("AllowSelfRegistration") || c.GetValue<bool>("AllowAdditionalOrganizationEnrollment"))))
            {
                var expected = ClientAuthorizationConfiguration.RequiredInitialRole(configuration, code);
                if (string.IsNullOrWhiteSpace(expected) || !string.Equals(expected, client["InitialRole"]?.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("AUTH_INITIAL_ROLE_POLICY_REQUIRED");
            }
        }
    }

    // Compatibility adapter only; remove after all deployments have explicit policies.
    private static InternalMembershipPolicy Legacy(string applicationCode) => applicationCode == LocaGuestApplication.Code
        ? new(true, true, true, true, LocaGuestRoleCodesV2.All.ToArray(), LocaGuestRoleCodesV2.Invitable.ToArray(),
            new[] { LocaGuestRoleCodesV2.TenantOwner, "OccupantOwner" }, "locaguest.canonical_role_required",
            "locaguest.v2_provisioning_context_required", "locaguest.owner_role_protected", "locaguest.owner_membership_protected")
        : new(false, false, false, false, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
            "application_access.canonical_role_required", "locaguest.v2_provisioning_context_required",
            "application_access.owner_role_protected", "application_access.owner_membership_protected");
}
