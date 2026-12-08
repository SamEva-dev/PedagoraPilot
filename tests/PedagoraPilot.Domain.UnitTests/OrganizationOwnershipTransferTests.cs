using FluentAssertions;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Common;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Domain.Organizations.Events;
using Xunit;

namespace PedagoraPilot.Domain.UnitTests;

public sealed class OrganizationOwnershipTransferTests
{
    private static Organization NewOrganization() => Organization.Provision(Guid.NewGuid(), "OWN-TEST", "Ownership test", "FR", "contact@example.invalid", null);
    private static OrganizationMember Member(Guid org, Guid user) => OrganizationMember.Create(org, user, "member@example.invalid", "Test", "Member");

    [Fact]
    public void Finalization_changes_only_owner_and_emits_auditable_event()
    {
        var org = NewOrganization();
        var previous = org.OwnerUserId;
        var candidate = Member(org.Id, Guid.NewGuid());
        org.PullDomainEvents();
        var version = org.Version;
        org.CompleteOwnershipTransfer(previous, candidate);
        org.OwnerUserId.Should().Be(candidate.AuthGateUserId);
        org.OwnerEmail.Should().Be("contact@example.invalid");
        org.Version.Should().Be(version + 1);
        var evt = org.DomainEvents.Should().ContainSingle().Which.Should().BeOfType<OrganizationOwnershipTransferredDomainEvent>().Which;
        evt.OrganizationId.Should().Be(org.Id);
        evt.PreviousOwnerUserId.Should().Be(previous);
        evt.NewOwnerUserId.Should().Be(candidate.AuthGateUserId);
    }

    [Theory]
    [InlineData("wrong-actor")]
    [InlineData("self")]
    [InlineData("foreign")]
    [InlineData("inactive")]
    [InlineData("role-transition")]
    [InlineData("lifecycle-transition")]
    public void Invalid_finalization_does_not_mutate_owner(string scenario)
    {
        var org = NewOrganization();
        var previous = org.OwnerUserId;
        var candidate = Member(scenario == "foreign" ? Guid.NewGuid() : org.Id,
            scenario == "self" ? previous : Guid.NewGuid());
        if (scenario == "inactive") candidate.SynchronizeIdentity(candidate.Email, "Test", "Member", false);
        if (scenario == "role-transition") candidate.BeginRoleChange("old", "new");
        if (scenario == "lifecycle-transition") candidate.BeginAccessLifecycle("Suspended", "role", new[] { "role" });
        org.PullDomainEvents();
        var version = org.Version;
        var action = () => org.CompleteOwnershipTransfer(scenario == "wrong-actor" ? Guid.NewGuid() : previous, candidate);
        action.Should().Throw<DomainException>().Which.ErrorKey.Should().Be("ACCESS_OWNERSHIP_TRANSFER_REVIEW");
        org.OwnerUserId.Should().Be(previous);
        org.Version.Should().Be(version);
        org.DomainEvents.Should().BeEmpty();
    }

    [Fact]
    public void Stale_retry_cannot_apply_a_second_transfer()
    {
        var org = NewOrganization();
        var previous = org.OwnerUserId;
        var candidate = Member(org.Id, Guid.NewGuid());
        org.CompleteOwnershipTransfer(previous, candidate);
        var version = org.Version;
        var action = () => org.CompleteOwnershipTransfer(previous, candidate);
        action.Should().Throw<DomainException>();
        org.OwnerUserId.Should().Be(candidate.AuthGateUserId);
        org.Version.Should().Be(version);
    }
}
