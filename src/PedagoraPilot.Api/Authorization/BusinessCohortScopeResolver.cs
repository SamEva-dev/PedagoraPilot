using PedagoraPilot.Application.Access.Assignments;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Api.Authorization;

/// <summary>
/// Pedagora owns cohort assignments; AuthGate still owns identity, live membership
/// and action grants. Only project existing, active, tenant-bound assignments.
/// Never manufacture an organization scope or use browser-supplied context ids.
/// </summary>
public sealed class BusinessCohortScopeResolver(BusinessCohortScopeReader reader)
{
    public static bool Applies(IReadOnlyCollection<string> roles)
    {
        var set = roles.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (set.Count == 1 && (set.Contains(PedagoraPilotRoleCodes.Student) || set.Contains(PedagoraPilotRoleCodes.ReadOnly))) ||
            (set.Count > 0 && set.All(r =>
                string.Equals(r, PedagoraPilotRoleCodes.Trainer, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(r, PedagoraPilotRoleCodes.PedagogicalManager, StringComparison.OrdinalIgnoreCase)));
    }

    public async Task<string[]> ResolveAsync(Guid organizationId, Guid subject,
        IReadOnlyCollection<string> verifiedRoles, IReadOnlyCollection<string> authorityScopes,
        bool hasEffectiveActionGrant, CancellationToken ct)
    {
        // Other roles (including jury/exam, owner and site direction) retain the
        // current AuthGate scope policy. Do not silently reinterpret mixed roles.
        if (!Applies(verifiedRoles)) return authorityScopes.ToArray();
        if (!hasEffectiveActionGrant || organizationId == Guid.Empty || subject == Guid.Empty) return [];

        var local = await reader.ReadAsync(organizationId, subject,
            verifiedRoles.Contains(PedagoraPilotRoleCodes.Student, StringComparer.OrdinalIgnoreCase), ct,
            isViewer: EffectiveProductGrantPolicy.IsReadOnlyOnly(verifiedRoles));
        return Project(local, authorityScopes);
    }

    /// <summary>Old nonempty AuthGate scope sets remain an upper bound. An empty set
    /// is expected for locally managed cohort assignments after the migration.
    /// A legacy exam scope is not a grant to its entire parent cohort.</summary>
    public static string[] Project(IEnumerable<ContextualScopeAssignment> local,
        IReadOnlyCollection<string> authorityScopes)
    {
        var remote = HttpCurrentUser.ParseContextualScopes(authorityScopes);
        return local.Where(x => x.Level == ContextualScopeLevel.Cohort &&
                x.SiteId is Guid site && site != Guid.Empty &&
                x.ProgramId is Guid program && program != Guid.Empty &&
                x.CohortId is Guid cohort && cohort != Guid.Empty &&
                (authorityScopes.Count == 0 || remote.Any(r => Covers(r, x))))
            .Select(x => $"pedagora.scope.cohort:{x.SiteId:D}:{x.ProgramId:D}:{x.CohortId:D}")
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool Covers(ContextualScopeAssignment remote, ContextualScopeAssignment local) =>
        remote.Level == ContextualScopeLevel.Organization ||
        (remote.SiteId == local.SiteId && (remote.Level == ContextualScopeLevel.Site ||
            (remote.ProgramId == local.ProgramId && (remote.Level == ContextualScopeLevel.Program ||
                (remote.Level == ContextualScopeLevel.Cohort && remote.CohortId == local.CohortId)))));
}
