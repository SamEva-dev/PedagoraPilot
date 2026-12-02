using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using PedagoraPilot.Api.Authorization;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class HybridLegacyCurrentUserTests
{
    [Theory]
    [InlineData("AuthGateLegacyBusiness")]
    [InlineData("AuthGateOidcBusiness")]
    public void Resolved_business_identity_never_gets_platform_role_bypass(string scheme)
    {
        var user = Create(scheme, new Claim("roles", "SuperAdmin"), new Claim("platform_admin", "true"),
            new Claim("permissions", "pedagora.sessions.view"));
        Assert.False(user.IsPlatformAdministrator);
        Assert.True(user.HasPermission("pedagora.sessions.view"));
        Assert.False(user.HasPermission("pedagora.organization.manage"));
        Assert.True(user.HasContextualScopeRestrictions);
        Assert.False(user.CanViewSite(Guid.NewGuid()));
    }

    [Theory]
    [InlineData("AuthGateLegacyBusiness")]
    [InlineData("AuthGateOidcBusiness")]
    public void Missing_scope_never_grants_site_access(string scheme)
    {
        var user = Create(scheme, new Claim("permissions", "pedagora.sites.view"));
        Assert.True(user.HasContextualScopeRestrictions);
        Assert.False(user.CanViewSite(Guid.NewGuid()));
    }

    private static HttpCurrentUser Create(string scheme, params Claim[] claims)
    {
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, scheme)) };
        return new HttpCurrentUser(new HttpContextAccessor { HttpContext = context });
    }
}
