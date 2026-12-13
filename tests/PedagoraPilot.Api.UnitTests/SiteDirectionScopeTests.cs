using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Security.Contracts;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class SiteDirectionScopeTests
{
    [Fact]
    public void Responsibilities_never_expand_remote_or_create_organization_scope()
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        var expected = $"pedagora.scope.site:{a:D}";
        Assert.True(BusinessCohortScopeResolver.UsesLocalScope([PedagoraPilotRoleCodes.SiteDirection]));
        Assert.Equal(expected, Assert.Single(BusinessCohortScopeResolver.ProjectManagedSites([a,a,Guid.Empty], [])));
        Assert.Equal(expected, Assert.Single(BusinessCohortScopeResolver.ProjectManagedSites([a,b], [expected])));
        Assert.Empty(BusinessCohortScopeResolver.ProjectManagedSites([a], [$"pedagora.scope.site:{b:D}"]));
        Assert.Empty(BusinessCohortScopeResolver.ProjectManagedSites([a], [$"pedagora.scope.program:{a:D}:{Guid.NewGuid():D}"]));
        Assert.Empty(BusinessCohortScopeResolver.ProjectManagedSites([], ["pedagora.scope.organization"]));
    }

    [Theory]
    [InlineData("AuthGateLegacyBusiness")]
    [InlineData("AuthGateOidcBusiness")]
    public void Verified_director_has_local_site_scope_but_no_global_administration(string scheme)
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        var claims = new List<Claim> { new("roles", PedagoraPilotRoleCodes.SiteDirection),
            new("permissions", $"pedagora.scope.site:{a:D}"), new("permissions", "pedagora.scope.organization"),
            new("permissions", PedagoraPilotPermissionCodes.Access.Manage),
            new("permissions", PedagoraPilotPermissionCodes.Sites.Manage),
            new("permissions", PedagoraPilotPermissionCodes.Sessions.Manage) };
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, scheme)) };
        var current = new HttpCurrentUser(new HttpContextAccessor { HttpContext = context });
        Assert.True(current.HasContextualScopeRestrictions);
        Assert.True(current.CanViewSite(a)); Assert.False(current.CanViewSite(b));
        Assert.True(current.CanViewCohort(a, Guid.NewGuid(), Guid.NewGuid()));
        Assert.False(current.HasPermission(PedagoraPilotPermissionCodes.Access.Manage));
        Assert.False(current.HasPermission(PedagoraPilotPermissionCodes.Sites.Manage));
        Assert.True(current.HasPermission(PedagoraPilotPermissionCodes.Sessions.Manage));
        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims.Where(c => !c.Value.StartsWith("pedagora.scope.")), scheme));
        Assert.False(current.CanViewSite(a));
        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
        Assert.False(current.CanViewSite(a));
        Assert.False(current.HasPermission(PedagoraPilotPermissionCodes.Sessions.Manage));
    }

    [Fact]
    public void Global_overrides_do_not_elevate_site_director_and_no_grant_is_manufactured()
    {
        var roles = new[] { PedagoraPilotRoleCodes.SiteDirection };
        var requested = new[] { PedagoraPilotPermissionCodes.Access.PrivilegedManage, PedagoraPilotPermissionCodes.Sites.Manage, PedagoraPilotPermissionCodes.Organization.Manage };
        Assert.Empty(EffectiveProductGrantPolicy.Resolve(roles, requested, requested));
        Assert.Empty(EffectiveProductGrantPolicy.Resolve(roles, [], [PedagoraPilotPermissionCodes.Access.Manage]));
        Assert.Empty(EffectiveProductGrantPolicy.Resolve([..roles, PedagoraPilotRoleCodes.OrganizationAdministrator], requested, requested));
    }
}
