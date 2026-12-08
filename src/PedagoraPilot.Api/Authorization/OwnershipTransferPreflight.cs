using PedagoraPilot.Security.Contracts;
using PedagoraPilot.Domain.Access;

namespace PedagoraPilot.Api.Authorization;

/// <summary>Read-only product preflight; never authorizes or executes an IAM mutation.</summary>
public static class OwnershipTransferPreflight
{
    public const string ReviewCode = "ACCESS_OWNERSHIP_TRANSFER_REVIEW";
    public static bool IsStableMember(OrganizationMember? member, Guid organization, Guid user) =>
        member is { IsActive: true, PendingRoleChangeTo: null, PendingRoleChangeFrom: null } &&
        organization != Guid.Empty && user != Guid.Empty && member.OrganizationId == organization &&
        member.AuthGateUserId == user && member.AccessLifecycleState is (null or "Active");

    public static bool IsCandidateRole(string role) =>
        OidcAccessDirectory.IsOrdinaryRole(role) || role == PedagoraPilotRoleCodes.OrganizationDirection;

    public static bool CanReadCandidate(OidcAccessDirectory.Directory directory, Guid organization, Guid actor, Guid target)
    {
        if (target == Guid.Empty || actor == target || !OidcAccessDirectory.CanRead(directory, organization, actor) ||
            !directory.GuardedRoleWrites || !directory.GuardedStatusWrites || directory.Actor.MembershipStatus != "Active" ||
            directory.Actor.PrimaryRole != PedagoraPilotRoleCodes.OrganizationAdministrator ||
            !directory.Actor.Permissions.Contains(PedagoraPilotPermissionCodes.Access.PrivilegedManage, StringComparer.OrdinalIgnoreCase) ||
            !directory.Actor.Permissions.Contains(PedagoraPilotPermissionCodes.Organization.OwnershipTransfer, StringComparer.OrdinalIgnoreCase) ||
            directory.TotalCount != 1 || directory.Items.Length != 1) return false;
        var candidate = directory.Items[0];
        return candidate.UserId == target && candidate.Status == "Active" && candidate.MembershipStatus == "Active" &&
            IsCandidateRole(candidate.PrimaryRole) &&
            directory.RolesAvailable.Contains(PedagoraPilotRoleCodes.OrganizationAdministrator, StringComparer.Ordinal) &&
            directory.RolesAvailable.Contains(PedagoraPilotRoleCodes.OrganizationDirection, StringComparer.Ordinal);
    }

    public static bool CanReserveRoles(IReadOnlyCollection<string> actorRoles, IReadOnlyCollection<string> targetRoles,
        string targetPrimaryRole, int activeAdmins, int activeDirections) =>
        actorRoles.Count == 1 && actorRoles.Contains(PedagoraPilotRoleCodes.OrganizationAdministrator, StringComparer.Ordinal) &&
        targetRoles.Count == 1 && targetRoles.Contains(targetPrimaryRole, StringComparer.Ordinal) && IsCandidateRole(targetPrimaryRole) &&
        activeAdmins == 1 && activeDirections == (targetPrimaryRole == PedagoraPilotRoleCodes.OrganizationDirection ? 1 : 0);
}
