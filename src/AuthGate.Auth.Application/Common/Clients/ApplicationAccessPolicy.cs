using Microsoft.Extensions.Configuration;

namespace AuthGate.Auth.Application.Common.Clients;

/// <summary>Deployment-owned access policy; application codes are opaque configuration keys.</summary>
public sealed record ApplicationAccessPolicy(
    bool AllowScopedAccessRequests,
    bool PreserveScopedMemberships,
    string MissingRoleError,
    string RoleConflictError)
{
    public IReadOnlyList<InitialOrganizationScopeGrant> InitialOrganizationScopeGrants { get; init; } =
        Array.Empty<InitialOrganizationScopeGrant>();

    public string? GetInitialOrganizationScopeRole(string clientId, string? membershipRole)
    {
        if (string.IsNullOrWhiteSpace(membershipRole)) return null;
        var grants = InitialOrganizationScopeGrants.Where(g =>
            string.Equals(g.ClientId, clientId, StringComparison.Ordinal) &&
            string.Equals(g.MembershipRole, membershipRole, StringComparison.Ordinal)).ToArray();
        if (grants.Length > 1) throw new InvalidOperationException("INITIAL_ORGANIZATION_SCOPE_POLICY_AMBIGUOUS");
        return grants.Length == 1 ? grants[0].ScopeRole : null;
    }

    public static ApplicationAccessPolicy Resolve(IConfiguration configuration, string applicationCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationCode);
        var section = configuration.GetSection("ApplicationAccessPolicies:Applications")
            .GetSection(applicationCode.Trim().ToLowerInvariant());
        var clients = ClientAuthorizationConfiguration.EnabledClients(configuration, applicationCode);
        var declarations = clients.Select(c => (Client: c, Authorization: c.GetSection("Authorization")))
            .Where(x => x.Authorization.GetSection("InitialOrganizationScopeGrants").Exists() ||
                x.Authorization["InitialOrganizationScopeGrantsEnabled"] is not null).ToArray();
        var replaced = declarations.Select(x => x.Client.Key).ToHashSet(StringComparer.Ordinal);
        // Existing deployment entries may remain during migration; never combine both definitions for one client.
        var grants = section.GetSection("InitialOrganizationScopeGrants").GetChildren()
            .Select(g => new InitialOrganizationScopeGrant(g["ClientId"]?.Trim() ?? "",
                g["MembershipRole"]?.Trim() ?? "", g["ScopeRole"]?.Trim() ?? ""))
            .Where(g => !replaced.Contains(g.ClientId)).ToList();
        var canonical = declarations.Length == 0 ? null : ApplicationScopeClaimPolicy.Resolve(configuration, applicationCode);
        foreach (var declaration in declarations)
        {
            var authorization = declaration.Authorization;
            if (authorization["InitialOrganizationScopeGrantsEnabled"] is string flag)
            {
                if (!bool.TryParse(flag, out var enabled))
                    throw new InvalidOperationException("INITIAL_ORGANIZATION_SCOPE_POLICY_INVALID");
                if (!enabled) continue;
            }
            var entries = authorization.GetSection("InitialOrganizationScopeGrants").GetChildren().ToArray();
            if (entries.Length != 0 && !string.Equals(canonical?.ClientId, declaration.Client.Key, StringComparison.Ordinal))
                throw new InvalidOperationException("INITIAL_ORGANIZATION_SCOPE_CLIENT_NOT_CANONICAL");
            grants.AddRange(entries.Select(g => new InitialOrganizationScopeGrant(declaration.Client.Key,
                g["MembershipRole"]?.Trim() ?? "", g["ScopeRole"]?.Trim() ?? "")));
        }
        if (grants.Any(g => string.IsNullOrWhiteSpace(g.ClientId) || string.IsNullOrWhiteSpace(g.MembershipRole) || string.IsNullOrWhiteSpace(g.ScopeRole)))
            throw new InvalidOperationException("INITIAL_ORGANIZATION_SCOPE_POLICY_INVALID");
        if (grants.GroupBy(g => (g.ClientId, g.MembershipRole)).Any(g => g.Count() > 1))
            throw new InvalidOperationException("INITIAL_ORGANIZATION_SCOPE_POLICY_AMBIGUOUS");
        return new ApplicationAccessPolicy(
            ClientAuthorizationConfiguration.SharedBoolean(configuration, applicationCode, "AllowScopedAccessRequests", section.GetValue<bool>("AllowScopedAccessRequests")),
            ClientAuthorizationConfiguration.SharedBoolean(configuration, applicationCode, "PreserveScopedMemberships", section.GetValue<bool?>("PreserveScopedMemberships") ?? true),
            ClientAuthorizationConfiguration.SharedValue(configuration, applicationCode, "MissingRoleError", section["MissingRoleError"]) ?? "application_membership.role_review_required",
            ClientAuthorizationConfiguration.SharedValue(configuration, applicationCode, "RoleConflictError", section["RoleConflictError"]) ?? "application_membership.role_conflict")
        { InitialOrganizationScopeGrants = grants.ToArray() };
    }

    public bool CanRequestScopedAccess(bool denied, bool selfRegistration, bool requiresOrganization) =>
        !denied && selfRegistration && requiresOrganization && AllowScopedAccessRequests;

    public bool RequiresRoleReview(string? existingRole) =>
        PreserveScopedMemberships && string.IsNullOrWhiteSpace(existingRole);
}

public sealed record InitialOrganizationScopeGrant(string ClientId, string MembershipRole, string ScopeRole);
