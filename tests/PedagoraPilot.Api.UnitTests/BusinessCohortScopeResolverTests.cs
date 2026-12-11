using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Training.Learners;
using PedagoraPilot.Security.Contracts;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class BusinessCohortScopeResolverTests
{
    [Theory]
    [InlineData(PedagoraPilotRoleCodes.Student, true)]
    [InlineData(PedagoraPilotRoleCodes.Trainer, true)]
    [InlineData(PedagoraPilotRoleCodes.PedagogicalManager, true)]
    [InlineData(PedagoraPilotRoleCodes.OrganizationAdministrator, false)]
    [InlineData(PedagoraPilotRoleCodes.OrganizationDirection, false)]
    [InlineData(PedagoraPilotRoleCodes.SiteDirection, false)]
    [InlineData(PedagoraPilotRoleCodes.Jury, false)]
    [InlineData(PedagoraPilotRoleCodes.ReadOnly, true)]
    public void Only_migrated_roles_use_local_cohort_assignments(string role, bool expected)
        => Assert.Equal(expected, BusinessCohortScopeResolver.Applies([role]));

    [Fact]
    public void Mixed_trainer_and_manager_are_supported_but_exam_roles_are_not_reinterpreted()
    {
        Assert.True(BusinessCohortScopeResolver.Applies([PedagoraPilotRoleCodes.Trainer, PedagoraPilotRoleCodes.PedagogicalManager]));
        Assert.False(BusinessCohortScopeResolver.Applies([PedagoraPilotRoleCodes.Trainer, PedagoraPilotRoleCodes.Jury]));
        Assert.False(BusinessCohortScopeResolver.Applies([PedagoraPilotRoleCodes.Student, PedagoraPilotRoleCodes.Trainer]));
        Assert.False(BusinessCohortScopeResolver.Applies([]));
    }

    [Theory]
    [InlineData("AuthGateLegacyBusiness")]
    [InlineData("AuthGateOidcBusiness")]
    public void Local_cohort_is_visible_in_both_modes_but_other_cohorts_and_parent_writes_are_denied(string scheme)
    {
        var site = Guid.NewGuid(); var program = Guid.NewGuid(); var cohort = Guid.NewGuid();
        var claims = BusinessCohortScopeResolver.Project([new(ContextualScopeLevel.Cohort, site, program, cohort)], []);
        Assert.Equal($"pedagora.scope.cohort:{site:D}:{program:D}:{cohort:D}", Assert.Single(claims));
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims.Select(x => new Claim("permissions", x)), scheme))
        };
        var current = new HttpCurrentUser(new HttpContextAccessor { HttpContext = context });
        Assert.True(current.HasContextualScopeRestrictions);
        Assert.True(current.CanViewSite(site));
        Assert.True(current.CanViewProgram(site, program));
        Assert.True(current.CanViewCohort(site, program, cohort));
        Assert.False(current.CanViewCohort(site, program, Guid.NewGuid()));
        Assert.False(current.CanViewSite(Guid.NewGuid()));
        Assert.False(current.CanManageSite(site));
        Assert.False(current.CanManageProgram(site, program));
        Assert.False(current.HasPermission(PedagoraPilotPermissionCodes.Sessions.Manage));
        Assert.False(current.IsPlatformAdministrator);
    }

    [Theory]
    [InlineData("AuthGateLegacyBusiness")]
    [InlineData("AuthGateOidcBusiness")]
    public void Viewer_has_no_cohort_without_assignment_and_cannot_gain_session_write(string scheme)
    {
        var site = Guid.NewGuid(); var program = Guid.NewGuid(); var cohort = Guid.NewGuid();
        var claims = new List<Claim> { new("roles", PedagoraPilotRoleCodes.ReadOnly),
            new("permissions", PedagoraPilotPermissionCodes.Sessions.Manage) };
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, scheme)) };
        var current = new HttpCurrentUser(new HttpContextAccessor { HttpContext = context });
        Assert.False(current.CanViewCohort(site, program, cohort));
        Assert.False(current.HasPermission(PedagoraPilotPermissionCodes.Sessions.Manage));
        claims.AddRange(BusinessCohortScopeResolver.Project([new(ContextualScopeLevel.Cohort, site, program, cohort)], [])
            .Select(x => new Claim("permissions", x)));
        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, scheme));
        Assert.True(current.CanViewCohort(site, program, cohort));
        Assert.False(current.CanViewCohort(site, program, Guid.NewGuid()));
        Assert.False(current.HasPermission(PedagoraPilotPermissionCodes.Sessions.Manage));
    }

    [Fact]
    public void Nonempty_old_scope_is_an_upper_bound_not_a_new_assignment()
    {
        var siteA = Guid.NewGuid(); var siteB = Guid.NewGuid(); var program = Guid.NewGuid();
        var cohortA = Guid.NewGuid(); var cohortB = Guid.NewGuid();
        ContextualScopeAssignment[] local = [new(ContextualScopeLevel.Cohort, siteA, program, cohortA), new(ContextualScopeLevel.Cohort, siteB, program, cohortB)];
        var expected = $"pedagora.scope.cohort:{siteA:D}:{program:D}:{cohortA:D}";
        Assert.Equal(expected, Assert.Single(BusinessCohortScopeResolver.Project(local, [$"pedagora.scope.site:{siteA:D}"])));
        Assert.Equal(expected, Assert.Single(BusinessCohortScopeResolver.Project(local, [$"pedagora.scope.program:{siteA:D}:{program:D}"])));
        Assert.Equal(expected, Assert.Single(BusinessCohortScopeResolver.Project(local, [expected])));
        Assert.Empty(BusinessCohortScopeResolver.Project(local, [$"pedagora.scope.exam:{siteA:D}:{program:D}:{cohortA:D}:{Guid.NewGuid():D}"]));
        Assert.Empty(BusinessCohortScopeResolver.Project(local, ["pedagora.scope.site:invalid"]));
        Assert.Empty(BusinessCohortScopeResolver.Project([], ["pedagora.scope.organization"]));
        Assert.Equal(2, BusinessCohortScopeResolver.Project(local, ["pedagora.scope.organization"]).Length);
    }

    [Fact]
    public void Local_projection_never_emits_an_organization_scope_or_empty_ids()
    {
        Assert.Empty(BusinessCohortScopeResolver.Project([
            new(ContextualScopeLevel.Organization), new(ContextualScopeLevel.Cohort, Guid.Empty, Guid.NewGuid(), Guid.NewGuid()),
            new(ContextualScopeLevel.Cohort, Guid.NewGuid(), Guid.NewGuid(), null)
        ], []));
    }

    [Theory]
    [InlineData("AuthGateLegacyBusiness")]
    [InlineData("AuthGateOidcBusiness")]
    public void Replacing_principal_invalidates_old_scope_cache_and_preserves_student_self_filter(string scheme)
    {
        var site = Guid.NewGuid(); var program = Guid.NewGuid(); var cohort = Guid.NewGuid();
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("permissions", "pedagora.scope.organization")], "Bearer")) };
        var current = new HttpCurrentUser(new HttpContextAccessor { HttpContext = context });
        Assert.False(current.HasContextualScopeRestrictions);
        context.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("roles", PedagoraPilotRoleCodes.Student),
            new Claim("permissions", $"pedagora.scope.cohort:{site:D}:{program:D}:{cohort:D}")], scheme));
        Assert.True(current.HasContextualScopeRestrictions);
        Assert.True(current.CanViewCohort(site, program, cohort));
        Assert.False(current.CanViewSite(Guid.NewGuid()));
        Assert.True(LearnerSelfAccess.Applies(current));
        Assert.False(current.HasPermission(PedagoraPilotPermissionCodes.Sessions.Manage));
        context.User = new ClaimsPrincipal(new ClaimsIdentity([], scheme));
        Assert.Empty(current.ContextualScopes);
        Assert.False(current.CanViewSite(site));
    }
}
