using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Api.Authorization;

/// <summary>ReadOnly is a consultation-only role. AuthGate remains the authority
/// for grants and denials; product defaults are never used to manufacture a grant.</summary>
public static class EffectiveProductGrantPolicy
{
    public static bool IsReadOnlyOnly(IEnumerable<string> roles)
    {
        var set = roles.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return set.Count == 1 && set.Contains(PedagoraPilotRoleCodes.ReadOnly);
    }

    public static bool HasSiteDirection(IEnumerable<string> roles) =>
        roles.Contains(PedagoraPilotRoleCodes.SiteDirection, StringComparer.OrdinalIgnoreCase);

    public static bool IsSiteDirectionOnly(IEnumerable<string> roles)
    {
        var set = roles.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return set.Count == 1 && set.Contains(PedagoraPilotRoleCodes.SiteDirection);
    }

    // These are organization-level actions, not the management of a site's pedagogy.
    // Access.Manage is retained in the verified grant set only as the prerequisite
    // of the separate read-only site directory; HttpCurrentUser rejects its global use.
    public static bool IsSiteDirectionGlobalPermission(string permission) =>
        PedagoraPilotPermissionCodes.Organization.All.Contains(permission, StringComparer.OrdinalIgnoreCase) ||
        PedagoraPilotPermissionCodes.Administration.All.Contains(permission, StringComparer.OrdinalIgnoreCase) ||
        PedagoraPilotPermissionCodes.Access.All.Contains(permission, StringComparer.OrdinalIgnoreCase) ||
        permission.Equals(PedagoraPilotPermissionCodes.Sites.Manage, StringComparison.OrdinalIgnoreCase) ||
        permission.Equals(PedagoraPilotPermissionCodes.Sites.Delete, StringComparison.OrdinalIgnoreCase);

    public static string[] Resolve(IEnumerable<string> roles, IEnumerable<string> permissions,
        IEnumerable<string> explicitAllows)
    {
        var roleSet = roles.ToArray();
        var siteDirector = HasSiteDirection(roleSet);
        if (siteDirector && !IsSiteDirectionOnly(roleSet)) return [];
        var ceiling = roleSet.SelectMany(PedagoraPilotRolePermissionDefaults.GetPermissions)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!IsReadOnlyOnly(roleSet)) ceiling.UnionWith(explicitAllows);
        return permissions.Where(p => !p.StartsWith("pedagora.scope.", StringComparison.OrdinalIgnoreCase)
                && ceiling.Contains(p)
                && (!siteDirector || !IsSiteDirectionGlobalPermission(p) ||
                    p.Equals(PedagoraPilotPermissionCodes.Access.Manage, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
