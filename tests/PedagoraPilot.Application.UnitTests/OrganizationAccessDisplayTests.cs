using PedagoraPilot.Application.Access.Members;
using PedagoraPilot.Domain.Access;
using Xunit;

namespace PedagoraPilot.Application.UnitTests;

public sealed class OrganizationAccessDisplayTests
{
    [Fact]
    public void DisplaysLifecycleWithoutChangingMembership()
    {
        var member = OrganizationMember.Create(Guid.NewGuid(), Guid.NewGuid(), "member@example.test", "Member", "Test");
        const string role = "PedagoraPilot.Student";
        Assert.Equal("unknown", OrganizationAccessDisplay.FromMember(null));
        Assert.Equal("active", OrganizationAccessDisplay.FromMember(member));
        member.BeginAccessLifecycle("Suspended", role, new[] { role });
        Assert.Equal("transition", OrganizationAccessDisplay.FromMember(member));
        member.CompleteAccessLifecycle("Suspended");
        Assert.Equal("suspended", OrganizationAccessDisplay.FromMember(member));
        member.BeginAccessLifecycle("Active", role, new[] { role });
        member.CompleteAccessLifecycle("Active");
        Assert.Equal("active", OrganizationAccessDisplay.FromMember(member));
        member.BeginAccessLifecycle("Revoked", role, new[] { role });
        member.CompleteAccessLifecycle("Revoked");
        Assert.Equal("revoked", OrganizationAccessDisplay.FromMember(member));
    }
}
