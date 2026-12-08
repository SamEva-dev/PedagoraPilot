using PedagoraPilot.Domain.Access;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Api.Authorization;

/// <summary>A historical receipt cannot replace a live IAM read using the new owner as actor.</summary>
public static class OwnershipTransferLiveEvidence
{
    public static bool MatchesOriginalRoles(OwnershipTransferIntent intent, OidcAccessDirectory.Directory? directory) =>
        directory is not null && OidcAccessDirectory.CanRead(directory, intent.OrganizationId, intent.ActorId) &&
        directory.Actor.PrimaryRole == intent.ExpectedOwnerRole && directory.Actor.MembershipStatus == "Active" &&
        directory.TotalCount == 1 && directory.Items.Length == 1 && directory.Items[0].UserId == intent.TargetId &&
        directory.Items[0].Status == "Active" && directory.Items[0].MembershipStatus == "Active" &&
        directory.Items[0].PrimaryRole == intent.ExpectedTargetRole;

    public static bool Matches(OwnershipTransferIntent intent, OidcAccessDirectory.Directory? directory) =>
        directory is not null && OidcAccessDirectory.CanRead(directory, intent.OrganizationId, intent.TargetId) &&
        directory.Actor.PrimaryRole == intent.ExpectedOwnerRole && directory.Actor.MembershipStatus == "Active" &&
        directory.Actor.Permissions.Contains(PedagoraPilotPermissionCodes.Organization.OwnershipTransfer, StringComparer.OrdinalIgnoreCase) &&
        directory.Actor.Permissions.Contains(PedagoraPilotPermissionCodes.Access.PrivilegedManage, StringComparer.OrdinalIgnoreCase) &&
        directory.TotalCount == 1 && directory.Items.Length == 1 &&
        directory.Items[0].UserId == intent.ActorId && directory.Items[0].Status == "Active" &&
        directory.Items[0].MembershipStatus == "Active" && directory.Items[0].PrimaryRole == intent.PreviousOwnerRole;
}
