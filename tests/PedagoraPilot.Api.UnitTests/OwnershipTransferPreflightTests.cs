using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Security.Contracts;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class OwnershipTransferPreflightTests
{
    private static readonly Guid Org = Guid.NewGuid(), Actor = Guid.NewGuid(), Target = Guid.NewGuid();
    private const string Admin = PedagoraPilotRoleCodes.OrganizationAdministrator;
    private const string Direction = PedagoraPilotRoleCodes.OrganizationDirection;
    private const string Trainer = PedagoraPilotRoleCodes.Trainer;

    [Theory]
    [InlineData("valid", true)]
    [InlineData("foreign", false)]
    [InlineData("self", false)]
    [InlineData("missing-transfer-permission", false)]
    [InlineData("missing-privileged-permission", false)]
    [InlineData("inactive-actor", false)]
    [InlineData("inactive-target", false)]
    [InlineData("unknown-membership", false)]
    [InlineData("admin-target", false)]
    [InlineData("missing-direction", false)]
    [InlineData("missing-role-writes", false)]
    [InlineData("missing-status-writes", false)]
    [InlineData("ambiguous", false)]
    public void Remote_preflight_requires_exact_binding_and_permissions(string scenario, bool expected)
    {
        var actor = new OidcAccessDirectory.Identity(Actor, Org, "actor@example.invalid", "A", "B", "Active", Admin,
            [PedagoraPilotPermissionCodes.Access.Manage, PedagoraPilotPermissionCodes.Access.PrivilegedManage,
             PedagoraPilotPermissionCodes.Organization.OwnershipTransfer], MembershipStatus: "Active");
        var target = actor with { UserId = Target, PrimaryRole = Trainer, Permissions = [] };
        if (scenario == "foreign") target = target with { OrganizationId = Guid.NewGuid() };
        if (scenario == "missing-transfer-permission") actor = actor with { Permissions = [PedagoraPilotPermissionCodes.Access.Manage, PedagoraPilotPermissionCodes.Access.PrivilegedManage] };
        if (scenario == "missing-privileged-permission") actor = actor with { Permissions = [PedagoraPilotPermissionCodes.Access.Manage, PedagoraPilotPermissionCodes.Organization.OwnershipTransfer] };
        if (scenario == "inactive-actor") actor = actor with { Status = "Suspended" };
        if (scenario == "inactive-target") target = target with { Status = "Suspended" };
        if (scenario == "unknown-membership") target = target with { MembershipStatus = null };
        if (scenario == "admin-target") target = target with { PrimaryRole = Admin };
        var directory = new OidcAccessDirectory.Directory(OidcAccessDirectory.AppId, OidcAccessDirectory.ApplicationCode, Org,
            actor, [target], scenario == "missing-direction" ? [Admin, Trainer] : [Admin, Direction, Trainer],
            scenario == "ambiguous" ? 2 : 1, 1, 100, scenario != "missing-role-writes", scenario != "missing-status-writes");
        Assert.Equal(expected, OwnershipTransferPreflight.CanReadCandidate(directory, Org, Actor, scenario == "self" ? Actor : Target));
    }

    [Theory]
    [InlineData(1, 0, Trainer, true)]
    [InlineData(1, 1, Direction, true)]
    [InlineData(1, 1, Trainer, false)]
    [InlineData(2, 0, Trainer, false)]
    [InlineData(0, 0, Trainer, false)]
    [InlineData(1, 0, Admin, false)]
    public void Local_role_preflight_preserves_single_direction_and_admin(int admins, int directions, string targetRole, bool expected)
        => Assert.Equal(expected, OwnershipTransferPreflight.CanReserveRoles([Admin], [targetRole], targetRole, admins, directions));

    [Fact]
    public void Multi_role_target_is_rejected()
        => Assert.False(OwnershipTransferPreflight.CanReserveRoles([Admin], [Trainer, PedagoraPilotRoleCodes.Jury], Trainer, 1, 0));

    [Fact]
    public void Local_member_must_be_active_and_bound_to_the_same_tenant()
    {
        var member = OrganizationMember.Create(Org, Target, "target@example.invalid", "A", "B");
        Assert.True(OwnershipTransferPreflight.IsStableMember(member, Org, Target));
        Assert.False(OwnershipTransferPreflight.IsStableMember(member, Guid.NewGuid(), Target));
        member.BeginRoleChange("from", "to");
        Assert.False(OwnershipTransferPreflight.IsStableMember(member, Org, Target));
    }
}
