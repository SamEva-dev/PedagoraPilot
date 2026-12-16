using PedagoraPilot.Application.Training.Cohorts;
using Xunit;

namespace PedagoraPilot.Application.UnitTests;

public sealed class CohortCreationPolicyTests
{
    [Theory]
    [InlineData("PedagoraPilot.OrganizationAdministrator", true)]
    [InlineData("PedagoraPilot.OrganizationDirection", true)]
    [InlineData("PedagoraPilot.SiteDirection", true)]
    [InlineData("PedagoraPilot.PlatformAdministrator", true)]
    [InlineData("PedagoraPilot.PedagogicalManager", false)]
    [InlineData("PedagoraPilot.Trainer", false)]
    [InlineData("PedagoraPilot.Secretariat", false)]
    [InlineData("PedagoraPilot.Student", false)]
    [InlineData("Other.OrganizationAdministrator", false)]
    public void CreationRequiresAdministrativeRole(string role, bool expected)
        => Assert.Equal(expected, CohortCreationPolicy.AllowsRoles(new[] { role }));
}
