using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Api.Controllers;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class MeAccessProjectionTests
{
    private static (DefaultHttpContext Context, HttpCurrentUser Current, MeController Controller, Guid Subject, Guid Org)
        Create(string scheme, params Claim[] extra)
    {
        var subject = Guid.NewGuid(); var org = Guid.NewGuid();
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("sub", subject.ToString("D")), new Claim("org_id", org.ToString("D")),
                new Claim("permissions", "pedagora.learners.view")
            }.Concat(extra), scheme))
        };
        var current = new HttpCurrentUser(new HttpContextAccessor { HttpContext = context });
        var controller = new MeController { ControllerContext = new ControllerContext { HttpContext = context } };
        return (context, current, controller, subject, org);
    }

    [Theory]
    [InlineData("OrganizationAdministrator")]
    [InlineData("OrganizationDirection")]
    [InlineData("Jury")]
    public void Oidc_ui_roles_are_complete_without_expanding_handler_claims(string role)
    {
        var (context, current, controller, subject, org) = Create("AuthGateOidcBusiness");
        context.Items[typeof(VerifiedWorkspaceUiRoles)] = new VerifiedWorkspaceUiRoles(subject, org, [role]);
        var result = Assert.IsType<OkObjectResult>(controller.GetCurrentUser(current));
        var json = JsonSerializer.SerializeToElement(result.Value);
        Assert.Equal(role, json.GetProperty("Roles")[0].GetString());
        Assert.Equal("pedagora.learners.view", json.GetProperty("Permissions")[0].GetString());
        Assert.Empty(current.Roles);
        Assert.False(current.IsPlatformAdministrator);
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("subject")]
    [InlineData("org")]
    [InlineData("empty")]
    public void Missing_or_mismatched_ui_projection_is_not_replaced_by_partial_oidc_roles(string reason)
    {
        var (context, current, controller, subject, org) = Create("AuthGateOidcBusiness");
        if (reason != "missing") context.Items[typeof(VerifiedWorkspaceUiRoles)] = new VerifiedWorkspaceUiRoles(
            reason == "subject" ? Guid.NewGuid() : subject, reason == "org" ? Guid.NewGuid() : org,
            reason == "empty" ? [] : ["OrganizationAdministrator"]);
        var result = Assert.IsType<ObjectResult>(controller.GetCurrentUser(current));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
    }

    [Fact]
    public void Legacy_uses_the_existing_verified_principal_and_ignores_oidc_ui_metadata()
    {
        var (context, current, controller, subject, org) = Create("AuthGateLegacyBusiness", new Claim("roles", "ReadOnly"));
        context.Items[typeof(VerifiedWorkspaceUiRoles)] = new VerifiedWorkspaceUiRoles(subject, org, ["OrganizationAdministrator"]);
        var result = Assert.IsType<OkObjectResult>(controller.GetCurrentUser(current));
        var json = JsonSerializer.SerializeToElement(result.Value);
        Assert.Equal("ReadOnly", json.GetProperty("Roles")[0].GetString());
        Assert.False(current.IsPlatformAdministrator);
    }
}
