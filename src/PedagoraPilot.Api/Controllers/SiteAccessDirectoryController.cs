using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Access.Assignments;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Api.Controllers;

/// <summary>Read-only projection of local, site-bound memberships. Not the AuthGate
/// account administration directory. No grant, invitation or credential data is exposed.</summary>
[ApiController, Authorize, Route("api/v1/access/site-directory")]
public sealed class SiteAccessDirectoryController(ITrainingSiteRepository sites,
    IOrganizationMemberRepository members, IUserBusinessAssignmentService businessAssignments,
    BusinessCohortScopeReader scopeReader, ICurrentUser current) : ControllerBase
{
    public sealed record SiteRow(Guid Id, string Code, string Name);
    public sealed record MemberRow(Guid Id, string FirstName, string LastName, string Email,
        IReadOnlyCollection<string> Roles, Guid[] SiteIds);
    public sealed record DirectoryResponse(SiteRow[] Sites, MemberRow[] Members);

    [HttpGet]
    public async Task<ActionResult<DirectoryResponse>> Get(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        // Access.Manage is the existing AuthGate-authorized prerequisite, not a
        // global action grant for SiteDirection. The caller must pass ALL these checks.
        if (!current.IsAuthenticated || !EffectiveProductGrantPolicy.IsSiteDirectionOnly(current.Roles) ||
            !current.HasContextualScopeRestrictions ||
            !current.Permissions.Contains(PedagoraPilotPermissionCodes.Access.Manage) ||
            current.OrganizationId is not Guid org || org == Guid.Empty ||
            current.UserId is not Guid actor || actor == Guid.Empty ||
            User.Identity?.AuthenticationType is not ("AuthGateOidcBusiness" or "AuthGateLegacyBusiness")) return Forbid();

        var local = await scopeReader.ReadManagedSiteIdsAsync(org, actor, ct);
        var allowed = local.Where(current.CanViewSite).ToArray();
        if (allowed.Length == 0) return Ok(new DirectoryResponse([], []));
        var managed = await sites.Query(false).Where(s => s.OrganizationId == org &&
            s.ManagerAuthGateUserId == actor && allowed.Contains(s.Id) &&
            (s.Status == TrainingSiteStatus.Active || s.Status == TrainingSiteStatus.Attention))
            .OrderBy(s => s.Name).ToListAsync(ct);
        var visibleSites = managed.Select(s => new SiteRow(s.Id, s.Code.Value, s.Name)).ToArray();
        var visibleIds = visibleSites.Select(s => s.Id).ToHashSet();
        if (visibleIds.Count == 0) return Ok(new DirectoryResponse([], []));

        var assignments = await businessAssignments.ListForOrganizationAsync(org, ct);
        var links = assignments.ToDictionary(x => x.Key, x => x.Value
            .Where(a => a.Active && a.OrganizationId == org && a.UserId == x.Key && visibleIds.Contains(a.SiteId))
            .Select(a => a.SiteId).Distinct().ToArray());
        // The director's administrative responsibility is not a cohort assignment.
        links[actor] = visibleIds.ToArray();
        var memberIds = links.Where(x => x.Value.Length > 0).Select(x => x.Key).ToArray();
        var localMembers = await members.Query(false).Where(m => m.OrganizationId == org &&
            memberIds.Contains(m.AuthGateUserId) && m.IsActive && m.PendingRoleChangeTo == null &&
            (m.AccessLifecycleState == null || m.AccessLifecycleState == "Active"))
            .OrderBy(m => m.LastName).ThenBy(m => m.FirstName).ToListAsync(ct);
        var rows = new List<MemberRow>();
        foreach (var member in localMembers)
        {
            var roles = await members.GetRoleCodesAsync(org, member.AuthGateUserId, ct);
            if (roles.Count == 0) continue;
            rows.Add(new MemberRow(member.AuthGateUserId, member.FirstName, member.LastName,
                member.Email, roles, links[member.AuthGateUserId]));
        }
        return Ok(new DirectoryResponse(visibleSites, rows.ToArray()));
    }
}
