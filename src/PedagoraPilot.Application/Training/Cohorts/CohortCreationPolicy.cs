using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Application.Training.Cohorts;

public static class CohortCreationPolicy
{
    public static bool Allows(ICurrentUser user) => user.IsAuthenticated
        && user.HasPermission(PedagoraPilotPermissionCodes.Cohorts.Manage)
        && (user.IsPlatformAdministrator || AllowsRoles(user.Roles));

    public static bool AllowsRoles(IEnumerable<string> roles) => roles.Any(role =>
        role.Equals(PedagoraPilotRoleCodes.OrganizationAdministrator, StringComparison.OrdinalIgnoreCase)
        || role.Equals(PedagoraPilotRoleCodes.OrganizationDirection, StringComparison.OrdinalIgnoreCase)
        || role.Equals(PedagoraPilotRoleCodes.SiteDirection, StringComparison.OrdinalIgnoreCase)
        || role.Equals(PedagoraPilotRoleCodes.PlatformAdministrator, StringComparison.OrdinalIgnoreCase));
}
