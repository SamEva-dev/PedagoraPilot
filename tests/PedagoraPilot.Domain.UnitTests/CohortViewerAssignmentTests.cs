using PedagoraPilot.Domain.Common;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Training;
using PedagoraPilot.Domain.Training.Events;
using Xunit;

namespace PedagoraPilot.Domain.UnitTests;

public sealed class CohortViewerAssignmentTests
{
    [Fact]
    public void Activation_and_removal_are_idempotent_and_emit_only_real_changes()
    {
        var org = Guid.NewGuid(); var cohort = CohortId.New(); var member = OrganizationMemberId.New(); var user = Guid.NewGuid();
        var link = CohortViewerAssignment.Create(org, cohort, member, user);
        var id = link.Id;
        Assert.True(link.IsActive);
        var initial = Assert.IsType<CohortViewerAssignmentChangedDomainEvent>(Assert.Single(link.PullDomainEvents()));
        Assert.True(initial.Active);
        Assert.Equal(org, initial.OrganizationId);
        Assert.Equal(cohort, initial.CohortId);
        Assert.Equal(user, initial.AuthGateUserId);
        link.Activate(); Assert.Empty(link.PullDomainEvents());
        link.Deactivate(); link.Deactivate();
        Assert.False(link.IsActive);
        Assert.False(Assert.IsType<CohortViewerAssignmentChangedDomainEvent>(Assert.Single(link.PullDomainEvents())).Active);
        link.Activate(); link.Activate();
        Assert.True(link.IsActive); Assert.Equal(id, link.Id);
        Assert.True(Assert.IsType<CohortViewerAssignmentChangedDomainEvent>(Assert.Single(link.PullDomainEvents())).Active);
    }

    [Theory]
    [InlineData(0, "VIEWER_ASSIGNMENT_ORGANIZATION_REQUIRED")]
    [InlineData(1, "VIEWER_ASSIGNMENT_COHORT_REQUIRED")]
    [InlineData(2, "VIEWER_ASSIGNMENT_MEMBER_REQUIRED")]
    [InlineData(3, "VIEWER_ASSIGNMENT_USER_REQUIRED")]
    public void Every_scope_identifier_is_required(int missing, string code)
    {
        var ids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        ids[missing] = Guid.Empty;
        Assert.Equal(code, Assert.Throws<DomainException>(() => CohortViewerAssignment.Create(ids[0], new CohortId(ids[1]), new OrganizationMemberId(ids[2]), ids[3])).Message);
    }
}
