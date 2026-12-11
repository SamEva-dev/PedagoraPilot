using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Api.Authorization;

namespace PedagoraPilot.Api.Controllers;
[ApiController]
[Route("api/v1/me")]
[Authorize]
public sealed class MeController : ControllerBase
{
    [HttpGet]
    public IActionResult GetCurrentUser([FromServices] ICurrentUser currentUser)
    {
        Response.Headers.CacheControl = "no-store";
        IEnumerable<string> roles = currentUser.Roles;
        if (User.Identity?.AuthenticationType == "AuthGateOidcBusiness")
        {
            // Do not reintroduce the full role list into the authorization principal.
            if (!HttpContext.Items.TryGetValue(typeof(VerifiedWorkspaceUiRoles), out var value) ||
                value is not VerifiedWorkspaceUiRoles ui || ui.Subject != currentUser.UserId ||
                ui.OrganizationId != currentUser.OrganizationId || ui.Roles.Length == 0)
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { code = "WORKSPACE_AUTHORIZATION_UNAVAILABLE" });
            roles = ui.Roles;
        }
        return Ok(new { currentUser.UserId, currentUser.OrganizationId, currentUser.Application,
            Roles = roles.Order(StringComparer.OrdinalIgnoreCase), Permissions = currentUser.Permissions.Order(StringComparer.OrdinalIgnoreCase) });
    }
    // Display data only: never grants permissions or selects a workspace.
    [HttpGet("profile")]
    public async Task<IActionResult> GetProfile(
        [FromServices] ICurrentUser currentUser,
        [FromServices] IOrganizationMemberRepository members,
        CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!currentUser.IsAuthenticated || currentUser.UserId is not Guid userId || userId == Guid.Empty)
            return Unauthorized();
        if (currentUser.OrganizationId is not Guid organizationId || organizationId == Guid.Empty)
            return Forbid();

        var member = await members.GetByAuthGateUserAsync(organizationId, userId, false, ct);
        if (member is null || !member.IsActive || member.AuthGateUserId != userId || member.OrganizationId != organizationId)
            return Forbid();

        return Ok(new { userId, organizationId, member.FirstName, member.LastName, member.Email });
    }
}
