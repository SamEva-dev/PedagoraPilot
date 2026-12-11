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

    public static string[] Resolve(IEnumerable<string> roles, IEnumerable<string> permissions,
        IEnumerable<string> explicitAllows)
    {
        var roleSet = roles.ToArray();
        var ceiling = roleSet.SelectMany(PedagoraPilotRolePermissionDefaults.GetPermissions)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!IsReadOnlyOnly(roleSet)) ceiling.UnionWith(explicitAllows);
        return permissions.Where(p => !p.StartsWith("pedagora.scope.", StringComparison.OrdinalIgnoreCase)
                && ceiling.Contains(p))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
