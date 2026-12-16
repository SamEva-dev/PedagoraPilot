using Microsoft.EntityFrameworkCore;
using Itech.Security.AuthGate;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DomainRelay.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Identity;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Access.Invitations;
using PedagoraPilot.Application.Access.Members;
using PedagoraPilot.Application.Access.Assignments;
using PedagoraPilot.Security.Contracts;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Identifiers;

namespace PedagoraPilot.Api.Controllers;

/// <summary>
/// Product-facing access boundary. Product invitations are owned by PedagoraPilot.
/// AuthGate remains behind this boundary only for generic identity/application-access operations.
/// </summary>
[ApiController, Route("api/v1/access"), Authorize]
public sealed class AccessController(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    IOrganizationMemberRepository members,
    IOrganizationRepository organizations,
    IAccessInvitationRepository invitations,
    IWorkplaceTutorAssignmentRepository tutorAssignments,
    IUserBusinessAssignmentService businessAssignments,
    IApplicationIdentityAccess identityAccess,
    IUnitOfWork unitOfWork,
    ICurrentUser current,
    IMediator mediator,
    AuthGateServiceClient sharedClient,
    IAccessInvitationProcessor invitationProcessor) : ControllerBase
{
    [HttpGet, HasPermission(PedagoraPilotPermissionCodes.Access.Manage)]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (!current.OrganizationId.HasValue || current.OrganizationId.Value == Guid.Empty) return Forbid();
        var localAssignments = await businessAssignments.ListForOrganizationAsync(current.OrganizationId.Value, ct);
        var organization = await organizations.GetByIdAsync(current.OrganizationId.Value, false, ct);
        if (organization is null) return NotFound();

        Response.Headers.CacheControl = "no-store";
        if (IsOidcBusiness || (GuardedLifecycleEnabled && current.UserId == organization.OwnerUserId))
            return await ListOidcAsync(organization.OwnerUserId, localAssignments, ct);

        // During the migration of access administration, active membership details still come from
        // AuthGate. Pedagora invitations are stripped from that response and replaced by the product-owned
        // invitations below. This keeps the screen compatible while removing AuthGate invitation ownership.
        var authResult = await ForwardRawAsync(HttpMethod.Get, "/api/pedagora/access" + Request.QueryString, null, ct);
        if (!authResult.IsSuccessStatusCode)
            return new ContentResult { StatusCode = (int)authResult.StatusCode, Content = authResult.Content, ContentType = authResult.ContentType };

        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(authResult.Content) ? "{}" : authResult.Content);
        var root = document.RootElement;
        var items = new List<JsonObject>();
        if (root.TryGetProperty("items", out var authItems) && authItems.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in authItems.EnumerateArray())
            {
                if (item.TryGetProperty("isInvitation", out var invitationFlag) && invitationFlag.ValueKind == JsonValueKind.True)
                    continue;

                var node = JsonNode.Parse(item.GetRawText())?.AsObject();
                if (node is null) continue;

                if (node["id"]?.GetValue<string>() is { Length: > 0 } rawId && Guid.TryParse(rawId, out var authGateUserId))
                {
                    // AuthGate owns the effective authentication role. Keep that role when it is
                    // present and only fall back to the PedagoraPilot role profiles when AuthGate
                    // has no product role. This avoids stale legacy role-profile rows forcing the
                    // UI to display OrganizationAdministrator for every member.
                    var hasAuthGateRole = node["roles"] is JsonArray authRoles
                        && authRoles.Any(x => x is not null && !string.IsNullOrWhiteSpace(x.GetValue<string>()));
                    if (!hasAuthGateRole)
                    {
                        var productRoles = await members.GetRoleCodesAsync(current.OrganizationId.Value, authGateUserId, ct);
                        if (productRoles.Count > 0)
                            node["roles"] = JsonSerializer.SerializeToNode(productRoles);
                    }

                    // Server-derived per-tenant ownership, never inferred from role labels.
                    node["isOrganizationOwner"] = organization.OwnerUserId == authGateUserId;

                    // Business assignments belong to PedagoraPilot. Never expose AuthGate scope
                    // assignments in this product-facing list.
                    node["assignments"] = JsonSerializer.SerializeToNode(
                        localAssignments.TryGetValue(authGateUserId, out var assignments)
                            ? assignments
                            : Array.Empty<UserBusinessAssignmentDto>(),
                        new JsonSerializerOptions(JsonSerializerDefaults.Web));
                }

                items.Add(node);
            }
        }

        var pending = await invitations.ListForOrganizationAsync(current.OrganizationId.Value, false, ct);
        var localInvitationRows = pending.Where(x => !current.HasContextualScopeRestrictions ||
            (x.SiteId.HasValue && x.ProgramId.HasValue && x.CohortId.HasValue && current.CanViewCohort(x.SiteId.Value, x.ProgramId.Value, x.CohortId.Value)))
            .Select(x => PendingInvitationRow(x, organization.OwnerUserId)).ToArray();

        var rolesAvailable = root.TryGetProperty("rolesAvailable", out var roles) && roles.ValueKind == JsonValueKind.Array
            ? roles.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).Where(x => x is not null).Cast<string>().ToArray()
            : PedagoraPilotRoleCodes.All.Where(x => x != PedagoraPilotRoleCodes.PlatformAdministrator).ToArray();

        var active = items.Cast<object>().ToList();
        var merged = active.Concat(localInvitationRows.Cast<object>()).ToArray();
        return Ok(new
        {
            items = merged,
            rolesAvailable,
            totalCount = merged.Length,
            page = 1,
            pageSize = Math.Max(merged.Length, 1)
        });
    }

    private bool GuardedLifecycleEnabled => configuration.GetValue<bool>("AuthGate:EnableGuardedStatusWrites");

    private bool IsOidcBusiness => User.Identity?.AuthenticationType == "AuthGateOidcBusiness";

    private IActionResult LegacyWriteUnavailable() => Conflict(new { code = "AUTHGATE_ACCESS_WRITE_STANDARD_REQUIRED" });

    private async Task<IActionResult> ListOidcAsync(Guid ownerId,
        IReadOnlyDictionary<Guid, IReadOnlyCollection<UserBusinessAssignmentDto>> localAssignments, CancellationToken ct)
    {
        if (current.OrganizationId is not Guid org || org == Guid.Empty ||
            current.UserId is not Guid actor || actor == Guid.Empty ||
            !current.IsAuthenticated || !current.HasPermission(PedagoraPilotPermissionCodes.Access.Manage) ||
            current.HasContextualScopeRestrictions)
            return Forbid();
        var localMember = await members.GetByAuthGateUserAsync(org, actor, false, ct);
        var localRoles = await members.GetRoleCodesAsync(org, actor, ct);
        if (localMember is null || !localMember.IsActive || !OidcAccessDirectory.IsManager(localRoles)) return Forbid();

        if (!OidcAccessDirectory.TryReadPage(Request.Query, out var page, out var pageSize, out var search))
            return BadRequest(new { error = "invalid_pagination" });
        var result = await OidcAccessDirectory.ReadAsync(httpClientFactory, configuration, sharedClient,
            org, actor, page, pageSize, search, ct);
        if (result is null)
            return StatusCode(503, new { code = "AUTHGATE_UPSTREAM_UNAVAILABLE" });
        if (!OidcAccessDirectory.CanRead(result, org, actor)) return Forbid();

        var pageIds = result.Items.Select(x => x.UserId).ToArray();
        var transitions = await members.Query(false).Where(x => x.OrganizationId == org &&
            ((pageIds.Contains(x.AuthGateUserId) && (x.PendingRoleChangeTo != null || x.AccessLifecycleState != null)) ||
            (x.AccessLifecycleState == "Revoking" && page == 1)))
            .ToDictionaryAsync(x => x.AuthGateUserId, ct);
        var items = new List<object>();
        foreach (var row in result.Items)
        {
            transitions.TryGetValue(row.UserId, out var local);
            var pendingRole = local?.PendingRoleChangeTo is not null;
            var lifecycle = local?.AccessLifecycleState == "Active" ? null : local?.AccessLifecycleState;
            if (lifecycle == "Revoked") continue;
            var role = NormalizeRole(pendingRole ? local?.PendingRoleChangeFrom : local?.AccessLifecyclePrimaryRole ?? row.PrimaryRole);
            var blocked = pendingRole || lifecycle is not null;
            IReadOnlyCollection<string> productRoles = lifecycle is not null ? (local?.AccessLifecycleRoles ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries) :
                pendingRole ? Array.Empty<string>() : await members.GetRoleCodesAsync(org, row.UserId, ct);
            items.Add(new
            {
                id = row.UserId.ToString("D"), email = row.Email, firstName = row.FirstName, lastName = row.LastName,
                status = blocked ? "Suspended" : row.Status, primaryRole = role ?? string.Empty,
                roles = productRoles.Count != 0 ? productRoles.ToArray() : role is null ? Array.Empty<string>() : new[] { role },
                pendingRoleChange = local?.PendingRoleChangeTo, accessLifecycleState = lifecycle,
                permissions = OidcAccessDirectory.GroupPermissions(blocked ? Array.Empty<string>() :
                    EffectiveProductGrantPolicy.IsReadOnlyOnly(productRoles)
                        ? EffectiveProductGrantPolicy.Resolve(productRoles, row.Permissions, Array.Empty<string>()) : row.Permissions),
                assignments = localAssignments.TryGetValue(row.UserId, out var assignments)
                    ? assignments : Array.Empty<UserBusinessAssignmentDto>(),
                isInvitation = false, isOrganizationOwner = ownerId == row.UserId
            });
        }
        // A lost revocation response may remove the remote row before local finalization.
        // Show only a locally persisted pending intent, never an active access grant.
        var pendingRemovalCount = 0;
        if (page == 1 && actor == ownerId)
            foreach (var local in transitions.Values.Where(x => x.AccessLifecycleState == "Revoking" && !pageIds.Contains(x.AuthGateUserId) &&
                (string.IsNullOrEmpty(search) || x.Email.Contains(search, StringComparison.OrdinalIgnoreCase) || x.AuthGateUserId.ToString("D").Equals(search, StringComparison.OrdinalIgnoreCase))))
            {
                pendingRemovalCount++;
                items.Add(new { id = local.AuthGateUserId.ToString("D"), email = local.Email, firstName = local.FirstName, lastName = local.LastName,
                    status = "Suspended", primaryRole = local.AccessLifecyclePrimaryRole ?? string.Empty,
                    roles = (local.AccessLifecycleRoles ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries), accessLifecycleState = local.AccessLifecycleState,
                    permissions = Array.Empty<object>(), assignments = Array.Empty<object>(), isInvitation = false, isOrganizationOwner = false });
            }
        // Invitations remain product-owned. Never list or mutate AuthGate invitations here.
        var pending = await invitations.ListForOrganizationAsync(org, false, ct);
        var localInvitationRows = pending.Where(x => string.IsNullOrEmpty(search) ||
            x.Email.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            x.FirstName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            x.LastName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            x.Id.Value.ToString("D").Equals(search, StringComparison.OrdinalIgnoreCase)).ToArray();
        // Preserve the existing screen's product invitations on the first page only.
        if (page == 1)
            items.AddRange(localInvitationRows.Select(x => PendingInvitationRow(x, ownerId)));
        return Ok(new { items, rolesAvailable = result.RolesAvailable.Select(NormalizeRole).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), totalCount = result.TotalCount + localInvitationRows.Length + pendingRemovalCount,
            page, pageSize });
    }

    private bool CanManageQaRecovery(Guid ownerId) => current.IsAuthenticated &&
        current.UserId == ownerId && ownerId != Guid.Empty && !current.HasContextualScopeRestrictions &&
        current.HasPermission(PedagoraPilotPermissionCodes.Access.Manage) &&
        current.HasPermission(PedagoraPilotPermissionCodes.Access.PrivilegedManage);

    private object PendingInvitationRow(AccessInvitation invitation, Guid ownerId) => new
    {
        id = invitation.Id.Value.ToString("D"), email = invitation.Email,
        firstName = invitation.FirstName, lastName = invitation.LastName,
        status = "Invited", primaryRole = invitation.RequestedRole, roles = new[] { invitation.RequestedRole },
        permissions = Array.Empty<object>(), assignments = Array.Empty<object>(), isInvitation = true,
        // Requested cohort is NOT a persisted enrollment or business assignment.
        invitationCohortId = invitation.CohortId,
        waitingForCapacity = invitation.Status == AccessInvitationStatus.WaitingForCapacity,
        invitationExpiresAtUtc = invitation.Status == AccessInvitationStatus.WaitingForCapacity ? (DateTime?)null : invitation.ExpiresAtUtc,
        invitationNeedsReview = !string.IsNullOrWhiteSpace(invitation.FailureReason) ||
            (invitation.ReinvitedAuthGateUserId.HasValue && invitation.LastAttemptAtUtc.HasValue &&
             invitation.Status != AccessInvitationStatus.Accepted),
        qaRecoveryAvailable = CanManageQaRecovery(ownerId) && invitationProcessor.CanRecoverQaInvitation(invitation)
    };

    [HttpGet("trainers"), HasPermission(PedagoraPilotPermissionCodes.Sessions.Manage)]
    public async Task<IActionResult> Trainers(CancellationToken ct)
    {
        if (!current.OrganizationId.HasValue || current.OrganizationId.Value == Guid.Empty) return Forbid();
        var rows = await members.GetTrainerDirectoryAsync(current.OrganizationId.Value, ct);
        if (EffectiveProductGrantPolicy.IsSiteDirectionOnly(current.Roles))
        {
            var scoped = await businessAssignments.ListForOrganizationAsync(current.OrganizationId.Value, ct);
            var allowed = scoped.Where(x => x.Value.Any(a => a.Active && a.UserId == x.Key &&
                a.OrganizationId == current.OrganizationId.Value && a.Role == "trainer" && current.CanViewSite(a.SiteId)))
                .Select(x => x.Key).ToHashSet();
            rows = rows.Where(x => allowed.Contains(x.AuthGateUserId)).ToArray();
        }
        return Ok(rows.Select(x => new
        {
            id = x.AuthGateUserId.ToString("D"), email = x.Email, firstName = x.FirstName, lastName = x.LastName,
            status = "Active", roles = x.Roles, permissions = Array.Empty<object>(), assignments = Array.Empty<object>(), isInvitation = false
        }));
    }

    public sealed record InviteRequest(string FirstName, string LastName, string Email, string Role,
        Guid? SiteId, Guid? ProgramId, Guid? CohortId, Guid? ExamSessionId,
        string? Phone = null, DateOnly? BirthDate = null, DateOnly? EnrolledOn = null);

    [PedagoraPilot.Api.Middleware.RequireOrganizationOnboarding]
    [HttpPost("invite"), HasPermission(PedagoraPilotPermissionCodes.Access.Manage)]
    public async Task<IActionResult> Invite([FromBody] InviteRequest body, CancellationToken ct)
    {
        var result = await mediator.Send(new CreateAccessInvitationCommand(body.FirstName, body.LastName, body.Email, body.Role,
            body.SiteId, body.ProgramId, body.CohortId, body.ExamSessionId,
            body.Phone, body.BirthDate, body.EnrolledOn), ct);
        return Ok(new { id = result.Id, result.Email, result.FirstName, result.LastName, role = result.Role, status = result.Status });
    }

    public sealed record PrepareInvitationRequest(string Token);

    [AllowAnonymous, HttpPost("invitations/prepare")]
    public async Task<IActionResult> PrepareInvitation([FromBody] PrepareInvitationRequest body,
        [FromServices] IAccessInvitationProcessor processor, CancellationToken ct)
    {
        var result = await processor.PrepareAsync(body.Token, ct);
        Response.Headers.CacheControl = "no-store";
        return Ok(new { email = result.Email, existingActiveIdentity = result.ExistingActiveIdentity });
    }

    public sealed record AcceptInvitationRequest(string Token, string? Password);

    [AllowAnonymous, HttpPost("invitations/accept")]
    public async Task<IActionResult> AcceptInvitation([FromBody] AcceptInvitationRequest body, [FromServices] IAccessInvitationProcessor processor, CancellationToken ct)
    {
        // The bearer principal is optional for first-time invitees, but required
        // by the processor when an identity already exists in AuthGate.
        var authenticatedEmail = User.Identity?.IsAuthenticated == true
            ? User.FindFirst("email")?.Value ?? User.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value
            : null;
        var preparation = await processor.PrepareAsync(body.Token, ct);
        if (preparation.ExistingActiveIdentity &&
            !string.Equals(authenticatedEmail?.Trim(), preparation.Email, StringComparison.OrdinalIgnoreCase))
            return Unauthorized(new { code = "ACCESS_INVITATION_AUTHENTICATION_REQUIRED" });
        var authenticatedSubject = User.Identity?.IsAuthenticated == true && preparation.ExistingActiveIdentity
            ? current.UserId : null;
        if (preparation.ExistingActiveIdentity && (!authenticatedSubject.HasValue || authenticatedSubject.Value == Guid.Empty))
            return Unauthorized(new { code = "ACCESS_INVITATION_AUTHENTICATION_REQUIRED" });
        var result = await processor.AcceptAsync(body.Token, body.Password, authenticatedEmail, ct, authenticatedSubject);
        return Ok(new { userId = result.UserId, email = result.Email, status = "Accepted" });
    }

    [HttpPost("invitations/{id:guid}/qa-recover"), HasPermission(PedagoraPilotPermissionCodes.Access.Manage)]
    public async Task<IActionResult> RecoverQaInvitation(Guid id, CancellationToken ct)
    {
        if (current.OrganizationId is not Guid org || org == Guid.Empty || current.UserId is not Guid actor)
            return Forbid();
        var organization = await organizations.GetByIdAsync(org, false, ct);
        if (organization is null || !organization.IsLoginAllowed || !CanManageQaRecovery(organization.OwnerUserId))
            return Forbid();
        var owner = await members.GetByAuthGateUserAsync(org, actor, false, ct);
        if (owner is null || !owner.IsActive || owner.PendingRoleChangeTo is not null ||
            owner.AccessLifecycleState is not (null or "Active")) return Forbid();
        var invitation = await invitations.GetByIdAsync(new AccessInvitationId(id), false, ct);
        if (invitation is null || invitation.OrganizationId != org) return NotFound();
        if (!invitationProcessor.CanRecoverQaInvitation(invitation))
            return StatusCode(403, new { code = "ACCESS_QA_RECOVERY_DISABLED" });
        // Reuse the original persisted invitation and the normal provisioning pipeline.
        // No token, password, new invitation or arbitrary cohort is accepted from the client.
        var result = await invitationProcessor.RecoverQaAsync(org, id, ct);
        Response.Headers.CacheControl = "no-store";
        return Ok(new { invitationId = id, userId = result.UserId, status = "Accepted" });
    }

    [HttpDelete("invitations/{id:guid}"), HasPermission(PedagoraPilotPermissionCodes.Access.Manage)]
    public async Task<IActionResult> RevokeInvitation(Guid id, CancellationToken ct)
    {
        await mediator.Send(new CancelAccessInvitationCommand(id), ct);
        return NoContent();
    }

    public sealed record SetRolesRequest(IReadOnlyList<string> Roles);

    [HttpPut("{userId:guid}/roles"), HasPermission(PedagoraPilotPermissionCodes.Access.Manage)]
    public async Task<IActionResult> SetRoles(Guid userId, [FromBody] SetRolesRequest body, CancellationToken ct)
    {
        if (IsOidcBusiness || GuardedAccessPermissionWriter.Enabled(configuration)) return await SetOidcRoleAsync(userId, body, ct);
        if (!current.OrganizationId.HasValue || current.OrganizationId.Value == Guid.Empty) return Forbid();
        if (!current.UserId.HasValue || current.UserId.Value == Guid.Empty) return Forbid();
        if (userId == current.UserId.Value) return BadRequest(new { error = "cannot_change_own_roles" });

        // Roles are product-owned. AuthGate retains one primary access role for the
        // membership; secondary pedagogical roles are stored in PedagoraPilot.
        var requested = body?.Roles?
            .Select(NormalizeRole).ToArray() ?? [];
        if (requested.Length == 0 || requested.Any(role => role is null))
            return BadRequest(new { error = "invalid_product_role" });
        var desired = requested.Select(role => role!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!OrganizationRoleCompatibilityPolicy.IsAllowed(desired))
            return Conflict(new { error = OrganizationRoleCompatibilityPolicy.ConflictKey });

        var organizationId = current.OrganizationId.Value;
        var member = await members.GetByAuthGateUserAsync(organizationId, userId, true, ct);
        if (member is null) return NotFound(new { error = "member_not_found" });

        if (member.PendingRoleChangeTo is not null) return Conflict(new { code = "ACCESS_ROLE_TRANSITION_PENDING" });
        if (member.AccessLifecycleState is not (null or "Active")) return Conflict(new { code = "ACCESS_LIFECYCLE_REVIEW" });
        var currentRoles = await members.GetRoleCodesAsync(organizationId, userId, ct);
        var targetIsAdministrator = currentRoles.Contains(PedagoraPilotRoleCodes.OrganizationAdministrator, StringComparer.OrdinalIgnoreCase);
        var newIsAdministrator = desired.Contains(PedagoraPilotRoleCodes.OrganizationAdministrator, StringComparer.OrdinalIgnoreCase);
        if ((targetIsAdministrator || newIsAdministrator) &&
            !current.HasPermission(PedagoraPilotPermissionCodes.Access.PrivilegedManage))
            return Forbid();
        if (targetIsAdministrator && !newIsAdministrator &&
            await members.CountActiveRoleAsync(organizationId, PedagoraPilotRoleCodes.OrganizationAdministrator, ct) <= 1)
            return Conflict(new { error = "last_administrator" });

        // Preserve the authenticated primary role whenever it still belongs to the desired
        // set. Never change AuthGate's primary role solely because the request ordering changed.
        var snapshot = await GetAuthGateMemberSnapshotAsync(userId, ct);
        if (snapshot is null) return NotFound(new { error = "membership_not_found" });
        var previousPrimary = snapshot.Roles.FirstOrDefault();
        var nextPrimary = desired.FirstOrDefault(role =>
            string.Equals(role, previousPrimary, StringComparison.OrdinalIgnoreCase)) ?? desired[0];

        if (!string.Equals(previousPrimary, nextPrimary, StringComparison.OrdinalIgnoreCase))
            await identityAccess.SetRoleAsync(new SetApplicationRoleRequest(organizationId, userId, nextPrimary), ct);

        // No silent truncation: persist all validated pedagogical roles, not just the
        // generic AuthGate primary role.
        await members.SyncRoleProfilesAsync(member, desired, true, ct);
        member.RegisterRoleChange(nextPrimary);
        await unitOfWork.SaveChangesAsync(ct);
        return NoContent();
    }

    // First guarded write: ordinary single-role members only. This intentionally does not
    // implement status, revocation, override editing or ownership transfer.
    private async Task<IActionResult> SetOidcRoleAsync(Guid userId, SetRolesRequest body, CancellationToken ct)
    {
        // Opt in after the schema and the generic IAM contract have passed staging tests.
        if (!configuration.GetValue<bool>("AuthGate:EnableGuardedRoleWrites")) return LegacyWriteUnavailable();
        if (current.OrganizationId is not Guid org || org == Guid.Empty || current.UserId is not Guid actor ||
            actor == Guid.Empty || actor == userId || !current.IsAuthenticated || current.HasContextualScopeRestrictions ||
            !current.HasPermission(PedagoraPilotPermissionCodes.Access.Manage) ||
            !current.HasPermission(PedagoraPilotPermissionCodes.Access.PrivilegedManage)) return Forbid();
        var organization = await organizations.GetByIdAsync(org, false, ct);
        if (organization is null || organization.OwnerUserId != actor || organization.OwnerUserId == userId) return Forbid();
        var actorMember = await members.GetByAuthGateUserAsync(org, actor, false, ct);
        var actorRoles = await members.GetRoleCodesAsync(org, actor, ct);
        if (actorMember is not { IsActive: true } || !actorRoles.Contains(PedagoraPilotRoleCodes.OrganizationAdministrator, StringComparer.OrdinalIgnoreCase)) return Forbid();
        var desired = body?.Roles?.Select(NormalizeRole).ToArray() ?? [];
        if (desired.Length != 1 || desired[0] is not string next || !OidcAccessDirectory.IsOrdinaryRole(next))
            return Conflict(new { code = "ACCESS_ROLE_TRANSITION_REVIEW" });
        var member = await members.GetByAuthGateUserAsync(org, userId, true, ct);
        if (member is null) return NotFound(new { error = "member_not_found" });
        if (member.AccessLifecycleState is not (null or "Active")) return Conflict(new { code = "ACCESS_LIFECYCLE_REVIEW" });
        var directory = await OidcAccessDirectory.ReadAsync(httpClientFactory, configuration, sharedClient, org, actor, 1, 100, userId.ToString("D"), ct);
        if (directory is null) return StatusCode(503, new { code = "AUTHGATE_UPSTREAM_UNAVAILABLE" });
        if (!OidcAccessDirectory.CanRead(directory, org, actor)) return Forbid();
        if (!directory.GuardedRoleWrites) return StatusCode(503, new { code = "AUTHGATE_UPSTREAM_UNAVAILABLE" });
        if (!OidcAccessDirectory.CanWriteRole(directory, org, actor, userId))
            return Conflict(new { code = member.PendingRoleChangeTo is null ? "ACCESS_ROLE_TRANSITION_REVIEW" : "ACCESS_ROLE_TRANSITION_PENDING" });
        var target = directory.Items[0];
        var primary = NormalizeRole(target.PrimaryRole);
        if (primary is null || !string.Equals(primary, target.PrimaryRole, StringComparison.OrdinalIgnoreCase))
            return Conflict(new { code = "ACCESS_ROLE_TRANSITION_REVIEW" });
        string from;
        if (member.PendingRoleChangeTo is not null)
        {
            if (member.IsActive || member.PendingRoleChangeFrom is not string savedFrom ||
                member.PendingRoleChangeTo != next || !OidcAccessDirectory.IsOrdinaryRole(savedFrom) ||
                !(string.Equals(primary, savedFrom, StringComparison.OrdinalIgnoreCase) || string.Equals(primary, next, StringComparison.OrdinalIgnoreCase)))
                return Conflict(new { code = "ACCESS_ROLE_TRANSITION_PENDING" });
            from = savedFrom;
        }
        else
        {
            if (!member.IsActive) return Conflict(new { code = "ACCESS_ROLE_TRANSITION_REVIEW" });
            var localRoles = await members.GetRoleCodesAsync(org, userId, ct);
            if (localRoles.Count != 1 || !localRoles.Contains(primary, StringComparer.OrdinalIgnoreCase))
                return Conflict(new { code = "ACCESS_ROLE_TRANSITION_REVIEW" });
            if (string.Equals(primary, next, StringComparison.OrdinalIgnoreCase)) return NoContent();
            if (!directory.RolesAvailable.Contains(next, StringComparer.OrdinalIgnoreCase) ||
                await HasRoleChangeDependenciesAsync(org, userId, ct))
                return Conflict(new { code = "ACCESS_ROLE_TRANSITION_REVIEW" });
            from = primary;
            // Persist the deny boundary and intent BEFORE any external write. A timeout,
            // process crash or failed local finalization leaves the member inactive.
            member.BeginRoleChange(from, next);
            await members.SyncRoleProfilesAsync(member, Array.Empty<string>(), false, ct);
            await unitOfWork.SaveChangesAsync(ct);
        }
        // Recheck local dependencies on explicit resume, including historical links.
        if (await HasRoleChangeDependenciesAsync(org, userId, ct))
            return Conflict(new { code = "ACCESS_ROLE_TRANSITION_PENDING" });
        var result = await OidcAccessDirectory.WriteRoleAsync(httpClientFactory, configuration, sharedClient, org, userId, from, next, ct);
        if (result != System.Net.HttpStatusCode.NoContent)
            return StatusCode(result == System.Net.HttpStatusCode.Conflict ? 409 : 503, new { code = "ACCESS_ROLE_TRANSITION_PENDING" });
        // Verify remote state again, including actor rights and the absence of stale grants.
        var confirmed = await OidcAccessDirectory.ReadAsync(httpClientFactory, configuration, sharedClient, org, actor, 1, 100, userId.ToString("D"), ct);
        if (confirmed is null || !OidcAccessDirectory.CanWriteRole(confirmed, org, actor, userId) ||
            !string.Equals(confirmed.Items[0].PrimaryRole, next, StringComparison.OrdinalIgnoreCase))
            return StatusCode(503, new { code = "ACCESS_ROLE_TRANSITION_PENDING" });
        member.CompleteRoleChange(from, next);
        await members.SyncRoleProfilesAsync(member, new[] { next }, true, ct);
        await unitOfWork.SaveChangesAsync(ct);
        return NoContent();
    }

    private Task<bool> HasRoleChangeDependenciesAsync(Guid org, Guid userId, CancellationToken ct) =>
        OwnershipTransferDependencies.HasAsync(HttpContext.RequestServices, org, userId, ct);

    private sealed record OwnershipPreflightData(Guid OrganizationId, Guid ActorId, Guid TargetId, string TargetRole);

    private bool OwnershipInitiationEnabled => OwnershipTransferWorkflowGate.InitiationEnabled(configuration,
        HttpContext.RequestServices.GetRequiredService<IHostEnvironment>().EnvironmentName);

    private async Task<(IActionResult? Error, OwnershipPreflightData? Data)> CheckOwnershipAsync(Guid userId, CancellationToken ct)
    {
        if (current.OrganizationId is not Guid org || org == Guid.Empty || current.UserId is not Guid actor ||
            actor == Guid.Empty || !current.IsAuthenticated || current.HasContextualScopeRestrictions ||
            !current.HasPermission(PedagoraPilotPermissionCodes.Access.Manage) ||
            !current.HasPermission(PedagoraPilotPermissionCodes.Access.PrivilegedManage) ||
            !current.HasPermission(PedagoraPilotPermissionCodes.Organization.OwnershipTransfer)) return (Forbid(), null);
        var organization = await organizations.GetByIdAsync(org, false, ct);
        if (organization is null || organization.OwnerUserId != actor) return (Forbid(), null);
        if (!GuardedAccessPermissionWriter.Ready(configuration) || userId == Guid.Empty || actor == userId ||
            organization.Status != PedagoraPilot.Domain.Organizations.OrganizationStatus.Active)
            return (Conflict(new { code = OwnershipTransferPreflight.ReviewCode }), null);
        var actorMember = await members.GetByAuthGateUserAsync(org, actor, false, ct);
        if (!OwnershipTransferPreflight.IsStableMember(actorMember, org, actor)) return (Forbid(), null);
        var targetMember = await members.GetByAuthGateUserAsync(org, userId, false, ct);
        if (targetMember is null) return (NotFound(new { code = OwnershipTransferPreflight.ReviewCode }), null);
        if (!OwnershipTransferPreflight.IsStableMember(targetMember, org, userId) ||
            await organizations.GetByOwnerUserIdAsync(userId, false, ct) is not null ||
            await members.Query(false).AnyAsync(x => x.OrganizationId == org &&
                (x.PendingRoleChangeTo != null || x.PendingRoleChangeFrom != null ||
                 x.AccessLifecycleState == "Suspending" || x.AccessLifecycleState == "Reactivating" || x.AccessLifecycleState == "Revoking" || x.AccessLifecycleState == "OwnershipTransferPending"), ct))
            return (Conflict(new { code = OwnershipTransferPreflight.ReviewCode }), null);
        var directory = await OidcAccessDirectory.ReadAsync(httpClientFactory, configuration, sharedClient, org, actor, 1, 100, userId.ToString("D"), ct);
        if (directory is null) return (StatusCode(503, new { code = "AUTHGATE_UPSTREAM_UNAVAILABLE" }), null);
        if (!OwnershipTransferPreflight.CanReadCandidate(directory, org, actor, userId))
            return (Conflict(new { code = OwnershipTransferPreflight.ReviewCode }), null);
        var targetRole = directory.Items[0].PrimaryRole;
        var actorRoles = await members.GetRoleCodesAsync(org, actor, ct);
        var targetRoles = await members.GetRoleCodesAsync(org, userId, ct);
        var activeAdmins = await members.CountActiveRoleAsync(org, PedagoraPilotRoleCodes.OrganizationAdministrator, ct);
        var activeDirections = await members.CountActiveRoleAsync(org, PedagoraPilotRoleCodes.OrganizationDirection, ct);
        if (!OwnershipTransferPreflight.CanReserveRoles(actorRoles, targetRoles, targetRole, activeAdmins, activeDirections) ||
            await HasRoleChangeDependenciesAsync(org, actor, ct) || await HasRoleChangeDependenciesAsync(org, userId, ct))
            return (Conflict(new { code = OwnershipTransferPreflight.ReviewCode }), null);
        return (null, new OwnershipPreflightData(org, actor, userId, targetRole));
    }

    [HttpGet("ownership/transfer/preflight/{userId:guid}"), HasPermission(PedagoraPilotPermissionCodes.Organization.OwnershipTransfer)]
    public async Task<IActionResult> OwnershipPreflight(Guid userId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        var (error, data) = await CheckOwnershipAsync(userId, ct);
        if (error is not null) return error;
        if (data is null) return Conflict(new { code = OwnershipTransferPreflight.ReviewCode });
        return Ok(new { preflightPassed = true, transferEnabled = OwnershipInitiationEnabled, organizationId = data.OrganizationId,
            previousOwnerUserId = data.ActorId, newOwnerUserId = data.TargetId, expectedTargetRole = data.TargetRole,
            previousOwnerNextRole = PedagoraPilotRoleCodes.OrganizationDirection,
            newOwnerNextRole = PedagoraPilotRoleCodes.OrganizationAdministrator });
    }

    public sealed record OwnershipTransferRequest(Guid OperationId, Guid NewOwnerUserId, string? ExpectedTargetRole, bool Confirmed);

    [HttpPost("ownership/transfer"), HasPermission(PedagoraPilotPermissionCodes.Organization.OwnershipTransfer)]
    public async Task<IActionResult> TransferOwnership([FromBody] OwnershipTransferRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        // No IAM-only legacy path. New reservations are locked in this release, even if a flag is accidentally set.
        if (!OwnershipInitiationEnabled) return Conflict(new { code = OwnershipTransferPreflight.ReviewCode });
        if (!request.Confirmed || request.OperationId == Guid.Empty || request.NewOwnerUserId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.ExpectedTargetRole)) return BadRequest(new { code = OwnershipTransferPreflight.ReviewCode });
        // A preview response is never trusted as authorization: repeat all IAM and product checks.
        var (error, data) = await CheckOwnershipAsync(request.NewOwnerUserId, ct);
        if (error is not null) return error;
        if (data is null || data.TargetRole != request.ExpectedTargetRole)
            return Conflict(new { code = OwnershipTransferPreflight.ReviewCode });
        var intent = PedagoraPilot.Domain.Access.OwnershipTransferIntent.Reserve(
            new PedagoraPilot.Domain.Identifiers.OwnershipTransferId(request.OperationId), OidcAccessDirectory.AppId,
            data.OrganizationId, data.ActorId, data.TargetId, PedagoraPilotRoleCodes.OrganizationAdministrator,
            data.TargetRole, PedagoraPilotRoleCodes.OrganizationDirection);
        // Fresh DbContext, independent of the idempotency middleware's request scope. The worker only sees a committed intent.
        await using var scope = HttpContext.RequestServices.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        if (!await scope.ServiceProvider.GetRequiredService<OwnershipTransferLocalTransaction>().ReserveAsync(intent, ct))
            return Conflict(new { code = OwnershipTransferPreflight.ReviewCode });
        // Accepted means durable reservation, never a successful transfer. The browser may lose its session immediately.
        return Accepted(new { operationId = intent.Id.Value, organizationId = intent.OrganizationId,
            previousOwnerUserId = intent.ActorId, newOwnerUserId = intent.TargetId, state = "Reserved" });
    }

    [HttpGet("ownership/transfer/latest")]
    public async Task<IActionResult> LatestOwnershipTransfer(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (current.OrganizationId is not Guid org || org == Guid.Empty || current.UserId is not Guid actor || actor == Guid.Empty ||
            !current.IsAuthenticated) return Forbid();
        // Existing workspace middleware remains in place. No participant can bypass the temporary access block.
        if (!OwnershipTransferWorkflowGate.RecoveryEnabled(configuration,
            HttpContext.RequestServices.GetRequiredService<IHostEnvironment>().EnvironmentName)) return NoContent();
        var repository = HttpContext.RequestServices.GetRequiredService<IOwnershipTransferIntentRepository>();
        var intent = await repository.GetLatestForParticipantAsync(org, actor, ct);
        if (intent is null) return NoContent();
        if (intent.OrganizationId != org || (intent.ActorId != actor && intent.TargetId != actor)) return Forbid();
        return Ok(new { operationId = intent.Id.Value, organizationId = org, previousOwnerUserId = intent.ActorId,
            newOwnerUserId = intent.TargetId, state = intent.State.ToString() });
    }

    // Preflight for access removal. Counts only assignments in the caller's organization.
    [HttpGet("{userId:guid}/removal-impact"), HasPermission(PedagoraPilotPermissionCodes.Access.Manage)]
    public async Task<IActionResult> RemovalImpact(Guid userId, CancellationToken ct)
    {
        if (current.OrganizationId is not Guid organizationId || organizationId == Guid.Empty) return Forbid();
        var member = await members.GetByAuthGateUserAsync(organizationId, userId, false, ct);
        if (member is null) return NotFound(new { error = "member_not_found" });
        var assigned = await tutorAssignments.GetByUserAsync(organizationId, userId, ct);
        var activeTutors = assigned.Count(x => x.Status == PedagoraPilot.Domain.Workplace.WorkplaceTutorAssignmentStatus.Active);
        var dependencies = GuardedLifecycleEnabled ? await GetRemovalDependenciesAsync(organizationId, userId, ct) : new RemovalDependencyCounts(0, 0, 0, 0, 0, 0, 0, 0);
        return Ok(new
        {
            userId,
            activeTutorAssignments = assigned.Count(x => x.Status == PedagoraPilot.Domain.Workplace.WorkplaceTutorAssignmentStatus.Active),
            revokedTutorAssignments = assigned.Count(x => x.Status == PedagoraPilot.Domain.Workplace.WorkplaceTutorAssignmentStatus.Revoked),
            requiresTutorReassignment = activeTutors > 0,
            hasBlockingDependencies = dependencies.HasBlockingDependencies || activeTutors > 0,
            ownedOrganizations = dependencies.OwnedOrganizations, responsiblePrograms = dependencies.ResponsiblePrograms,
            managedCohorts = dependencies.ManagedCohorts, activeTrainerAssignments = dependencies.ActiveTrainerAssignments,
            upcomingTrainingSessions = dependencies.UpcomingTrainingSessions, openJuryAssignments = dependencies.OpenJuryAssignments,
            openLearnerEnrollments = dependencies.OpenLearnerEnrollments, managedSites = dependencies.ManagedSites
        });
    }

    private async Task<IActionResult> SetGuardedLifecycleAsync(Guid userId, string desired, CancellationToken ct)
    {
        if (current.OrganizationId is not Guid org || org == Guid.Empty || current.UserId is not Guid actor ||
            actor == Guid.Empty || userId == Guid.Empty || actor == userId || !current.IsAuthenticated || current.HasContextualScopeRestrictions ||
            !current.HasPermission(PedagoraPilotPermissionCodes.Access.Manage) ||
            !current.HasPermission(PedagoraPilotPermissionCodes.Access.PrivilegedManage)) return Forbid();
        var organization = await organizations.GetByIdAsync(org, false, ct);
        if (organization is null || organization.OwnerUserId != actor || organization.OwnerUserId == userId) return Forbid();
        var actorMember = await members.GetByAuthGateUserAsync(org, actor, false, ct);
        var actorRoles = await members.GetRoleCodesAsync(org, actor, ct);
        if (actorMember is not { IsActive: true } || !actorRoles.Contains(PedagoraPilotRoleCodes.OrganizationAdministrator, StringComparer.OrdinalIgnoreCase)) return Forbid();
        var member = await members.GetByAuthGateUserAsync(org, userId, true, ct);
        if (member is null) return NotFound(new { error = "member_not_found" });
        if (member.PendingRoleChangeTo is not null) return Conflict(new { code = "ACCESS_ROLE_TRANSITION_PENDING" });
        if (member.AccessLifecycleState == "Revoked") return desired == "Revoked" ? NoContent() : Conflict(new { code = "ACCESS_LIFECYCLE_REVIEW" });

        var pending = desired switch { "Active" => "Reactivating", "Suspended" => "Suspending", _ => "Revoking" };
        var resuming = member.AccessLifecycleState == pending;
        if ((member.AccessLifecycleState is "Suspending" or "Reactivating" or "Revoking") && !resuming)
            return Conflict(new { code = "ACCESS_LIFECYCLE_PENDING" });
        var directory = await OidcAccessDirectory.ReadAsync(httpClientFactory, configuration, sharedClient, org, actor, 1, 100, userId.ToString("D"), ct, includeRevoked: true);
        if (directory is null || !directory.GuardedStatusWrites) return StatusCode(503, new { code = "AUTHGATE_UPSTREAM_UNAVAILABLE" });
        if (!OidcAccessDirectory.CanRead(directory, org, actor) ||
            !string.Equals(directory.Actor.PrimaryRole, PedagoraPilotRoleCodes.OrganizationAdministrator, StringComparison.OrdinalIgnoreCase) ||
            !directory.Actor.Permissions.Contains(PedagoraPilotPermissionCodes.Access.PrivilegedManage, StringComparer.OrdinalIgnoreCase)) return Forbid();
        if (directory.Items.Length != 1 || directory.Items[0].UserId != userId) return Conflict(new { code = "ACCESS_LIFECYCLE_REVIEW" });
        var target = directory.Items[0];
        if (!OidcAccessDirectory.CanWriteStatus(directory, org, actor, userId)) return Conflict(new { code = resuming ? "ACCESS_LIFECYCLE_PENDING" : "ACCESS_LIFECYCLE_REVIEW" });
        if (member.AccessLifecycleState == "Suspended" && desired == "Suspended" && target.MembershipStatus == "Suspended" &&
            member.AccessLifecyclePrimaryRole == target.PrimaryRole) return NoContent();
        if ((member.AccessLifecycleState is null or "Active") && member.IsActive && desired == "Active" && target.MembershipStatus == "Active") return NoContent();

        var roles = member.AccessLifecycleState is null or "Active"
            ? (await members.GetRoleCodesAsync(org, userId, ct)).ToArray()
            : (member.AccessLifecycleRoles ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries);
        if (roles.Length == 0 || roles.Any(r => !OidcAccessDirectory.IsOrdinaryRole(r)) ||
            !OrganizationRoleCompatibilityPolicy.IsAllowed(roles) || !roles.Contains(target.PrimaryRole, StringComparer.OrdinalIgnoreCase) ||
            (member.AccessLifecycleState is not (null or "Active") && member.AccessLifecyclePrimaryRole != target.PrimaryRole))
            return Conflict(new { code = "ACCESS_LIFECYCLE_REVIEW" });
        var from = resuming ? member.AccessLifecycleFrom : member.IsActive && (member.AccessLifecycleState is null or "Active") ? "Active" :
            member.AccessLifecycleState == "Suspended" && !member.IsActive ? "Suspended" : null;
        if (from is null || (from, desired) is not (("Active", "Suspended") or ("Suspended", "Active") or ("Active", "Revoked") or ("Suspended", "Revoked")) ||
            (target.MembershipStatus != from && (!resuming || target.MembershipStatus != desired)))
            return Conflict(new { code = "ACCESS_LIFECYCLE_REVIEW" });

        // Tutor reassignment and active business dependency removal are separate explicit operations.
        if ((await tutorAssignments.GetByUserAsync(org, userId, ct)).Any(x => x.Status == PedagoraPilot.Domain.Workplace.WorkplaceTutorAssignmentStatus.Active))
            return Conflict(new { code = "ACCESS_LIFECYCLE_DEPENDENCIES" });
        if (desired == "Revoked" && await HasActiveRemovalDependenciesAsync(org, userId, ct))
            return Conflict(new { code = "ACCESS_LIFECYCLE_DEPENDENCIES" });
        // Old invitations must not resurrect this member. Acceptance start and invitation
        // creation use this same organization/email lock. Processing rows are blockers too.
        var ready = await unitOfWork.ExecuteInTransactionAsync(async txCt =>
        {
            await invitations.AcquireCreationLockAsync(org, member.Email, txCt);
            if (await invitations.Query(false).AnyAsync(x => x.OrganizationId == org && x.Email == member.Email &&
                ((x.Status == PedagoraPilot.Domain.Access.AccessInvitationStatus.Pending && x.ExpiresAtUtc > DateTime.UtcNow) ||
                 x.Status == PedagoraPilot.Domain.Access.AccessInvitationStatus.Processing ||
                 (desired == "Revoked" && x.Status == AccessInvitationStatus.WaitingForCapacity)), txCt)) return false;
            if (!resuming)
            {
                member.BeginAccessLifecycle(desired, target.PrimaryRole, roles);
                if (desired == "Revoked")
                {
                    var viewerLinks = await HttpContext.RequestServices.GetRequiredService<ICohortViewerAssignmentRepository>()
                        .Query(true).Where(x => x.OrganizationId == org && x.MemberId == member.Id &&
                            x.AuthGateUserId == userId && x.IsActive).ToListAsync(txCt);
                    foreach (var link in viewerLinks) link.Deactivate();
                }
                await members.SyncRoleProfilesAsync(member, Array.Empty<string>(), false, txCt);
                await unitOfWork.SaveChangesAsync(txCt);
            }
            return true;
        }, ct);
        if (!ready) return Conflict(new { code = "ACCESS_LIFECYCLE_DEPENDENCIES" });
        if (desired == "Revoked" && await HasActiveRemovalDependenciesAsync(org, userId, ct))
            return Conflict(new { code = "ACCESS_LIFECYCLE_PENDING" });
        var result = await OidcAccessDirectory.WriteStatusAsync(httpClientFactory, configuration, sharedClient, org, userId, target.PrimaryRole, from, desired, ct);
        if (result != System.Net.HttpStatusCode.NoContent)
            return StatusCode(result == System.Net.HttpStatusCode.Conflict ? 409 : 503, new { code = "ACCESS_LIFECYCLE_PENDING" });
        var confirmed = await OidcAccessDirectory.ReadAsync(httpClientFactory, configuration, sharedClient, org, actor, 1, 100, userId.ToString("D"), ct, includeRevoked: true);
        if (confirmed is null || !OidcAccessDirectory.CanWriteStatus(confirmed, org, actor, userId) ||
            confirmed.Items[0].MembershipStatus != desired || confirmed.Items[0].PrimaryRole != target.PrimaryRole ||
            (desired == "Active" && confirmed.Items[0].Status != "Active"))
            return StatusCode(503, new { code = "ACCESS_LIFECYCLE_PENDING" });
        member.CompleteAccessLifecycle(desired);
        await members.SyncRoleProfilesAsync(member, desired == "Active" ? roles : Array.Empty<string>(), desired == "Active", ct);
        await unitOfWork.SaveChangesAsync(ct);
        return NoContent();
    }

    private sealed record RemovalDependencyCounts(int OwnedOrganizations, int ResponsiblePrograms, int ManagedCohorts,
        int ActiveTrainerAssignments, int UpcomingTrainingSessions, int OpenJuryAssignments, int OpenLearnerEnrollments, int ManagedSites)
    {
        public bool HasBlockingDependencies => OwnedOrganizations + ResponsiblePrograms + ManagedCohorts + ActiveTrainerAssignments +
            UpcomingTrainingSessions + OpenJuryAssignments + OpenLearnerEnrollments + ManagedSites > 0;
    }

    private async Task<bool> HasActiveRemovalDependenciesAsync(Guid org, Guid userId, CancellationToken ct) =>
        (await GetRemovalDependenciesAsync(org, userId, ct)).HasBlockingDependencies;

    private async Task<RemovalDependencyCounts> GetRemovalDependenciesAsync(Guid org, Guid userId, CancellationToken ct)
    {
        var services = HttpContext.RequestServices;
        var userKey = userId.ToString("D");
        var learnerIds = services.GetRequiredService<ILearnerProfileRepository>().Query(false)
            .Where(x => x.AuthGateUserId == userId).Select(x => x.Id);
        var openCohorts = services.GetRequiredService<ICohortRepository>().Query(false).Where(x => x.OrganizationId == org &&
            x.Status != PedagoraPilot.Domain.Training.CohortStatus.Completed && x.Status != PedagoraPilot.Domain.Training.CohortStatus.Cancelled);
        var openCohortIds = openCohorts.Select(x => x.Id);
        var openExamIds = services.GetRequiredService<ICertificationExamSessionRepository>().Query(false).Where(x => x.OrganizationId == org &&
            x.Status != PedagoraPilot.Domain.Certification.CertificationExamSessionStatus.Completed &&
            x.Status != PedagoraPilot.Domain.Certification.CertificationExamSessionStatus.Published &&
            x.Status != PedagoraPilot.Domain.Certification.CertificationExamSessionStatus.Cancelled).Select(x => x.Id);
        var organization = await organizations.GetByIdAsync(org, false, ct);
        return new RemovalDependencyCounts(organization?.OwnerUserId == userId ? 1 : 0,
            await services.GetRequiredService<ITrainingProgramRepository>().Query(false).CountAsync(x => x.OrganizationId == org && x.ResponsibleTrainerAuthGateUserId == userId && x.Status != PedagoraPilot.Domain.Catalog.ProgramStatus.Inactive, ct),
            await openCohorts.CountAsync(x => x.PedagogicalManagerAuthGateUserId == userId, ct),
            await services.GetRequiredService<ICohortTrainerAssignmentRepository>().Query(false).CountAsync(x => x.OrganizationId == org && x.AuthGateUserId == userId && x.IsActive && openCohortIds.Contains(x.CohortId), ct),
            await services.GetRequiredService<ITrainingSessionRepository>().Query(false).CountAsync(x => x.OrganizationId == org && x.TrainerAuthGateUserId != null && x.TrainerAuthGateUserId.ToLower() == userKey &&
                (x.Status == PedagoraPilot.Domain.Training.Delivery.TrainingSessionStatus.Planned || x.Status == PedagoraPilot.Domain.Training.Delivery.TrainingSessionStatus.InProgress), ct),
            await services.GetRequiredService<IJuryAssignmentRepository>().Query(false).CountAsync(x => x.OrganizationId == org && x.AuthGateUserId == userId && openExamIds.Contains(x.ExamSessionId), ct),
            await services.GetRequiredService<IEnrollmentRepository>().Query(false).CountAsync(x => x.OrganizationId == org && learnerIds.Contains(x.LearnerProfileId) &&
                (x.Status == PedagoraPilot.Domain.Training.EnrollmentStatus.Pending || x.Status == PedagoraPilot.Domain.Training.EnrollmentStatus.Active || x.Status == PedagoraPilot.Domain.Training.EnrollmentStatus.Suspended), ct),
            await services.GetRequiredService<ITrainingSiteRepository>().QueryByOrganization(org, false).CountAsync(x => x.ManagerAuthGateUserId == userId && x.Status != PedagoraPilot.Domain.Organizations.TrainingSiteStatus.Archived, ct));
    }

    private Task<bool> HasUnresolvedReinvitationAsync(Guid organizationId, Guid userId, CancellationToken ct) =>
        invitations.Query(false).AnyAsync(x => x.OrganizationId == organizationId && x.ReinvitedAuthGateUserId == userId &&
            (x.Status == AccessInvitationStatus.WaitingForCapacity || x.Status == AccessInvitationStatus.Processing ||
             (x.Status == AccessInvitationStatus.Pending && x.ExpiresAtUtc > DateTime.UtcNow) ||
             (x.LastAttemptAtUtc != null && x.Status != AccessInvitationStatus.Accepted)), ct);

    public sealed record SetStatusRequest(bool Active);

    [HttpPut("{userId:guid}/status"), HasPermission(PedagoraPilotPermissionCodes.Access.Manage)]
    public async Task<IActionResult> SetStatus(Guid userId, [FromBody] SetStatusRequest body, CancellationToken ct)
    {
        if (GuardedAccessPermissionWriter.Enabled(configuration) && !GuardedAccessPermissionWriter.Ready(configuration))
            return Conflict(new { code = "ACCESS_PERMISSION_REVIEW" });
        if (GuardedLifecycleEnabled) return await SetGuardedLifecycleAsync(userId, body.Active ? "Active" : "Suspended", ct);
        if (IsOidcBusiness) return LegacyWriteUnavailable();
        if (!current.OrganizationId.HasValue || current.OrganizationId.Value == Guid.Empty) return Forbid();
        if (!current.UserId.HasValue || current.UserId.Value == Guid.Empty) return Forbid();
        if (userId == current.UserId.Value) return BadRequest(new { error = "cannot_change_own_access" });

        var organization = await organizations.GetByIdAsync(current.OrganizationId.Value, false, ct);
        if (organization is null || organization.OwnerUserId == userId) return Forbid();

        var member = await members.GetByAuthGateUserAsync(current.OrganizationId.Value, userId, true, ct);
        if (member is null) return NotFound(new { error = "member_not_found" });
        if (await HasUnresolvedReinvitationAsync(member.OrganizationId, userId, ct))
            return Conflict(new { code = "ACCESS_REINVITATION_REVIEW" });

        if (member.PendingRoleChangeTo is not null) return Conflict(new { code = "ACCESS_ROLE_TRANSITION_PENDING" });
        if (member.AccessLifecycleState is not null) return Conflict(new { code = "ACCESS_LIFECYCLE_REVIEW" });

        // Capture the canonical role before AuthGate changes the membership status. A suspended
        // Pedagora profile has inactive role rows, so the local projection alone cannot restore
        // the role on reactivation.
        var snapshot = await GetAuthGateMemberSnapshotAsync(userId, ct);
        if (snapshot is null) return NotFound(new { error = "membership_not_found" });

        // Resolve the full product role set before changing the AuthGate membership status.
        // A status change must never collapse Trainer + PedagogicalManager + Jury to one role.
        if (body.Active && !OrganizationRoleCompatibilityPolicy.IsAllowed(snapshot.Roles))
            return Conflict(new { error = OrganizationRoleCompatibilityPolicy.ConflictKey });

        // A suspension closes tutor access locally before calling the external identity provider.
        // Reactivation never silently restores revoked period assignments.
        if (!body.Active)
        {
            var assigned = await tutorAssignments.GetByUserAsync(current.OrganizationId.Value, userId, ct);
            foreach (var assignment in assigned) assignment.Revoke();
            member.SynchronizeIdentity(member.Email, member.FirstName, member.LastName, false);
            await members.SyncRoleProfilesAsync(member, snapshot.Roles, false, ct);
            member.RegisterStatusChange(false);
            await unitOfWork.SaveChangesAsync(ct);
        }

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new { active = body.Active }));
        var raw = await ForwardRawAsync(HttpMethod.Put, $"/api/pedagora/access/{userId:D}/status", json.RootElement, ct);
        if (!raw.IsSuccessStatusCode)
            return new ContentResult { StatusCode = (int)raw.StatusCode, Content = raw.Content, ContentType = raw.ContentType };

        member.SynchronizeIdentity(snapshot.Email, snapshot.FirstName, snapshot.LastName, body.Active);
        await members.SyncRoleProfilesAsync(member, snapshot.Roles, body.Active, ct);
        member.RegisterStatusChange(body.Active);
        await unitOfWork.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpDelete("{userId:guid}"), HasPermission(PedagoraPilotPermissionCodes.Access.Manage)]
    public async Task<IActionResult> Revoke(Guid userId, CancellationToken ct)
    {
        if (GuardedAccessPermissionWriter.Enabled(configuration) && !GuardedAccessPermissionWriter.Ready(configuration))
            return Conflict(new { code = "ACCESS_PERMISSION_REVIEW" });
        if (GuardedLifecycleEnabled) return await SetGuardedLifecycleAsync(userId, "Revoked", ct);
        if (IsOidcBusiness) return LegacyWriteUnavailable();
        if (!current.OrganizationId.HasValue || current.OrganizationId.Value == Guid.Empty) return Forbid();
        if (!current.UserId.HasValue || current.UserId.Value == Guid.Empty) return Forbid();
        if (userId == current.UserId.Value) return BadRequest(new { error = "cannot_revoke_own_access" });

        var organization = await organizations.GetByIdAsync(current.OrganizationId.Value, false, ct);
        if (organization is null || organization.OwnerUserId == userId) return Forbid();

        var member = await members.GetByAuthGateUserAsync(current.OrganizationId.Value, userId, true, ct);
        if (member is null) return NotFound(new { error = "member_not_found" });
        if (await HasUnresolvedReinvitationAsync(member.OrganizationId, userId, ct))
            return Conflict(new { code = "ACCESS_REINVITATION_REVIEW" });

        if (member.PendingRoleChangeTo is not null) return Conflict(new { code = "ACCESS_ROLE_TRANSITION_PENDING" });
        if (member.AccessLifecycleState is not null) return Conflict(new { code = "ACCESS_LIFECYCLE_REVIEW" });

        var tutorLinks = await tutorAssignments.GetByUserAsync(current.OrganizationId.Value, userId, ct);
        if (tutorLinks.Any(x => x.Status == PedagoraPilot.Domain.Workplace.WorkplaceTutorAssignmentStatus.Active))
            return Conflict(new { error = "ACCESS_ACTIVE_TUTOR_ASSIGNMENTS", activeTutorAssignments = tutorLinks.Count(x => x.Status == PedagoraPilot.Domain.Workplace.WorkplaceTutorAssignmentStatus.Active) });

        // Close the local authorization boundary first: AuthGate is a separate database.
        // If external revocation fails, the account remains blocked locally until retry.
        foreach (var link in tutorLinks) link.Revoke();
        var viewerLinks = await HttpContext.RequestServices.GetRequiredService<ICohortViewerAssignmentRepository>()
            .Query(true).Where(x => x.OrganizationId == member.OrganizationId && x.MemberId == member.Id &&
                x.AuthGateUserId == userId && x.IsActive).ToListAsync(ct);
        foreach (var link in viewerLinks) link.Deactivate();
        member.SynchronizeIdentity(member.Email, member.FirstName, member.LastName, false);
        await members.SyncRoleProfilesAsync(member, Array.Empty<string>(), false, ct);
        member.RegisterRevoked();
        await unitOfWork.SaveChangesAsync(ct);

        var raw = await ForwardRawAsync(HttpMethod.Delete, $"/api/pedagora/access/{userId:D}", null, ct);
        if (!raw.IsSuccessStatusCode)
            return new ContentResult { StatusCode = (int)raw.StatusCode, Content = raw.Content, ContentType = raw.ContentType };

        // Revoke immediately in the product projection. AuthGate's SyncPedagoraMember outbox is
        // retained as a reconciliation mechanism, but the UI and business directories no longer
        // wait for that asynchronous message to become consistent.
        return NoContent();
    }

    [HttpPut("{userId:guid}/permissions/{key}"), HasPermission(PedagoraPilotPermissionCodes.Access.Manage)]
    public async Task<IActionResult> SetPermission(Guid userId, string key, [FromBody] JsonElement body, CancellationToken ct)
    {
        if (GuardedAccessPermissionWriter.Enabled(configuration))
            return await SetGuardedPermissionAsync(userId, key, body, ct);
        if (IsOidcBusiness) return LegacyWriteUnavailable();
        if (current.OrganizationId is not Guid org || org == Guid.Empty) return Forbid();
        var member = await members.GetByAuthGateUserAsync(org, userId, false, ct);
        if (member?.PendingRoleChangeTo is not null) return Conflict(new { code = "ACCESS_ROLE_TRANSITION_PENDING" });
        if (member?.AccessLifecycleState is not (null or "Active")) return Conflict(new { code = "ACCESS_LIFECYCLE_REVIEW" });
        if (EffectiveProductGrantPolicy.IsReadOnlyOnly(await members.GetRoleCodesAsync(org, userId, ct)))
            return Conflict(new { code = "ACCESS_PERMISSION_REVIEW" });
        return await ForwardAsync(HttpMethod.Put, $"/api/pedagora/access/{userId:D}/permissions/{Uri.EscapeDataString(key)}", body, ct);
    }

    private async Task<IActionResult> SetGuardedPermissionAsync(Guid userId, string key, JsonElement body, CancellationToken ct)
    {
        if (!GuardedAccessPermissionWriter.Ready(configuration)) return Conflict(new { code = "ACCESS_PERMISSION_REVIEW" });
        if (current.OrganizationId is not Guid org || org == Guid.Empty || current.UserId is not Guid actor ||
            actor == Guid.Empty || userId == Guid.Empty || actor == userId || !current.IsAuthenticated || current.HasContextualScopeRestrictions ||
            !current.HasPermission(PedagoraPilotPermissionCodes.Access.Manage) ||
            !current.HasPermission(PedagoraPilotPermissionCodes.Access.PrivilegedManage)) return Forbid();
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("key", out var keyValue) || keyValue.ValueKind != JsonValueKind.String ||
            keyValue.GetString() != key || !body.TryGetProperty("enabled", out var enabledValue) ||
            enabledValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return BadRequest(new { code = "ACCESS_PERMISSION_REVIEW" });
        var codes = GuardedAccessPermissionWriter.Codes(key);
        if (codes.Length == 0) return Conflict(new { code = "ACCESS_PERMISSION_REVIEW" });
        var organization = await organizations.GetByIdAsync(org, false, ct);
        if (organization is null || organization.OwnerUserId != actor || organization.OwnerUserId == userId) return Forbid();
        var actorMember = await members.GetByAuthGateUserAsync(org, actor, false, ct);
        var actorRoles = await members.GetRoleCodesAsync(org, actor, ct);
        if (actorMember is not { IsActive: true, PendingRoleChangeTo: null } || actorMember.AccessLifecycleState is not (null or "Active") ||
            !actorRoles.Contains(PedagoraPilotRoleCodes.OrganizationAdministrator, StringComparer.OrdinalIgnoreCase)) return Forbid();
        var member = await members.GetByAuthGateUserAsync(org, userId, false, ct);
        if (member is not { IsActive: true, PendingRoleChangeTo: null } || member.AccessLifecycleState is not (null or "Active"))
            return Conflict(new { code = "ACCESS_PERMISSION_REVIEW" });
        var localRoles = await members.GetRoleCodesAsync(org, userId, ct);
        // The current group writer mixes read and write codes. Viewer customization needs
        // a dedicated read-only grant editor, not the existing broad group switch.
        if (EffectiveProductGrantPolicy.IsReadOnlyOnly(localRoles)) return Conflict(new { code = "ACCESS_PERMISSION_REVIEW" });
        var directory = await OidcAccessDirectory.ReadAsync(httpClientFactory, configuration, sharedClient, org, actor, 1, 100, userId.ToString("D"), ct);
        if (directory is null) return StatusCode(503, new { code = "AUTHGATE_UPSTREAM_UNAVAILABLE" });
        if (!GuardedAccessPermissionWriter.CanWrite(directory, org, actor, userId) || localRoles.Count != 1 ||
            !localRoles.Contains(directory.Items[0].PrimaryRole, StringComparer.OrdinalIgnoreCase))
            return Conflict(new { code = "ACCESS_PERMISSION_REVIEW" });
        var target = directory.Items[0];
        var expected = target.Permissions.Where(c => codes.Contains(c, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var enabled = enabledValue.GetBoolean();
        // The existing group toggle represents any current effective grant. A stale toggle is rejected.
        if ((expected.Length != 0) == enabled) return Conflict(new { code = "ACCESS_PERMISSION_CHANGED" });
        var result = await GuardedAccessPermissionWriter.WriteAsync(httpClientFactory, configuration, org, actor, userId,
            target.PrimaryRole, key, expected, enabled, ct);
        if (result != System.Net.HttpStatusCode.NoContent)
            return StatusCode(result == System.Net.HttpStatusCode.Conflict ? 409 : 503,
                new { code = result == System.Net.HttpStatusCode.Conflict ? "ACCESS_PERMISSION_REVIEW" : "AUTHGATE_UPSTREAM_UNAVAILABLE" });
        var confirmed = await OidcAccessDirectory.ReadAsync(httpClientFactory, configuration, sharedClient, org, actor, 1, 100, userId.ToString("D"), ct);
        if (confirmed is null || !GuardedAccessPermissionWriter.CanWrite(confirmed, org, actor, userId) ||
            confirmed.Items[0].PrimaryRole != target.PrimaryRole ||
            confirmed.Items[0].Permissions.Any(c => codes.Contains(c, StringComparer.OrdinalIgnoreCase)) != enabled)
            return StatusCode(503, new { code = "ACCESS_PERMISSION_CHANGED" });
        return NoContent();
    }

    public sealed record AddBusinessAssignmentRequest(string Role, Guid CohortId, bool MakePedagogicalManager = false);

    [PedagoraPilot.Api.Middleware.RequireOrganizationOnboarding]
    [HttpPost("{userId:guid}/assignments"), HasPermission(PedagoraPilotPermissionCodes.Access.Manage)]
    public async Task<IActionResult> AddAssignment(Guid userId, [FromBody] AddBusinessAssignmentRequest body, CancellationToken ct)
    {
        if (!current.OrganizationId.HasValue || current.OrganizationId.Value == Guid.Empty) return Forbid();
        if (body.CohortId == Guid.Empty) return BadRequest(new { code = "ACCESS_ASSIGNMENT_COHORT_REQUIRED" });
        var invitation = await invitations.GetByIdAsync(new AccessInvitationId(userId), false, ct);
        if (invitation is not null && invitation.OrganizationId == current.OrganizationId.Value &&
            invitation.IsUsable(DateTime.UtcNow))
            return Conflict(new { code = "ACCESS_INVITATION_ACCEPTANCE_REQUIRED" });
        var result = await businessAssignments.AddAsync(current.OrganizationId.Value, userId, body.CohortId, body.Role, body.MakePedagogicalManager, ct);
        return Ok(result);
    }

    [HttpDelete("{userId:guid}/assignments/{assignmentId:guid}"), HasPermission(PedagoraPilotPermissionCodes.Access.Manage)]
    public async Task<IActionResult> RemoveAssignment(Guid userId, Guid assignmentId, CancellationToken ct)
    {
        if (!current.OrganizationId.HasValue || current.OrganizationId.Value == Guid.Empty) return Forbid();
        await businessAssignments.RemoveAsync(current.OrganizationId.Value, userId, assignmentId, ct);
        return NoContent();
    }

    private sealed record AuthGateMemberSnapshot(string Email, string FirstName, string LastName, IReadOnlyCollection<string> Roles);

    private async Task<AuthGateMemberSnapshot?> GetAuthGateMemberSnapshotAsync(Guid userId, CancellationToken ct)
    {
        var raw = await ForwardRawAsync(HttpMethod.Get,
            $"/api/pedagora/access?page=1&pageSize=100&search={Uri.EscapeDataString(userId.ToString("D"))}", null, ct);
        if (!raw.IsSuccessStatusCode || string.IsNullOrWhiteSpace(raw.Content)) return null;

        using var document = JsonDocument.Parse(raw.Content);
        if (!document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in items.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out var idNode) || !Guid.TryParse(idNode.GetString(), out var id) || id != userId) continue;
            // Preserve all assigned roles, not merely the primary role. Older AuthGate
            // instances may return primaryRole only; keep that backward-compatible fallback.
            var snapshotRoles = new List<string>();
            if (item.TryGetProperty("roles", out var rolesNode) && rolesNode.ValueKind == JsonValueKind.Array)
            {
                foreach (var roleNode in rolesNode.EnumerateArray())
                {
                    if (roleNode.ValueKind != JsonValueKind.String) continue;
                    var normalized = NormalizeRole(roleNode.GetString());
                    if (normalized is not null && !snapshotRoles.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                        snapshotRoles.Add(normalized);
                }
            }
            if (snapshotRoles.Count == 0 && item.TryGetProperty("primaryRole", out var primaryRoleNode))
            {
                var normalized = NormalizeRole(primaryRoleNode.GetString());
                if (normalized is not null) snapshotRoles.Add(normalized);
            }
            if (snapshotRoles.Count == 0) return null;
            return new AuthGateMemberSnapshot(
                item.TryGetProperty("email", out var email) ? email.GetString() ?? string.Empty : string.Empty,
                item.TryGetProperty("firstName", out var firstName) ? firstName.GetString() ?? string.Empty : string.Empty,
                item.TryGetProperty("lastName", out var lastName) ? lastName.GetString() ?? string.Empty : string.Empty,
                snapshotRoles);
        }
        return null;
    }

    private static string? NormalizeRole(string? raw)
    {
        var value = (raw ?? string.Empty).Trim();
        if (value.Length == 0) return null;
        var roles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["organization_admin"] = PedagoraPilotRoleCodes.OrganizationAdministrator,
            ["organization_direction"] = PedagoraPilotRoleCodes.OrganizationDirection,
            ["site_direction"] = PedagoraPilotRoleCodes.SiteDirection,
            ["pedagogical_manager"] = PedagoraPilotRoleCodes.PedagogicalManager,
            ["secretariat"] = PedagoraPilotRoleCodes.Secretariat,
            ["trainer"] = PedagoraPilotRoleCodes.Trainer,
            ["student"] = PedagoraPilotRoleCodes.Student,
            ["jury"] = PedagoraPilotRoleCodes.Jury,
            ["read_only"] = PedagoraPilotRoleCodes.ReadOnly,
            ["readonly"] = PedagoraPilotRoleCodes.ReadOnly,
            ["direction"] = PedagoraPilotRoleCodes.OrganizationDirection,
            ["formateur"] = PedagoraPilotRoleCodes.Trainer,
            ["stagiaire"] = PedagoraPilotRoleCodes.Student
        };
        if (roles.TryGetValue(value, out var mapped)) return mapped;
        return PedagoraPilotRoleCodes.All.Contains(value, StringComparer.OrdinalIgnoreCase)
               && !string.Equals(value, PedagoraPilotRoleCodes.PlatformAdministrator, StringComparison.OrdinalIgnoreCase)
            ? value
            : null;
    }

    private async Task<IActionResult> ForwardAsync(HttpMethod method, string path, JsonElement? body, CancellationToken ct)
    {
        var raw = await ForwardRawAsync(method, path, body, ct);
        return new ContentResult { StatusCode = (int)raw.StatusCode, Content = raw.Content, ContentType = raw.ContentType };
    }

    private async Task<(System.Net.HttpStatusCode StatusCode, bool IsSuccessStatusCode, string Content, string ContentType)> ForwardRawAsync(HttpMethod method, string path, JsonElement? body, CancellationToken ct)
    {
        var baseUrl = configuration["AuthGate:BaseUrl"]?.TrimEnd('/') ?? throw new InvalidOperationException("AuthGate:BaseUrl is required.");
        using var request = new HttpRequestMessage(method, baseUrl + path);
        var authorization = Request.Headers["Authorization"].ToString();
        if (!string.IsNullOrWhiteSpace(authorization)) request.Headers.TryAddWithoutValidation("Authorization", authorization);
        // Never forward the browser's workspace header. Use the context already
        // authorized by the product middleware, and let AuthGate recheck membership.
        if (User.Identity?.AuthenticationType == "AuthGateOidcBusiness")
        {
            if (current.OrganizationId is not Guid workspace || workspace == Guid.Empty)
                return (System.Net.HttpStatusCode.Forbidden, false,
                    "{\"code\":\"OIDC_WORKSPACE_REQUIRED\"}", "application/json");
            request.Headers.Add("X-Workspace-Id", workspace.ToString("D"));
        }
        if (body.HasValue) request.Content = new StringContent(body.Value.GetRawText(), Encoding.UTF8, "application/json");
        var client = httpClientFactory.CreateClient("AuthGateAccess");
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var content = response.Content is null ? string.Empty : await response.Content.ReadAsStringAsync(ct);
            return (response.StatusCode, response.IsSuccessStatusCode, content,
                response.Content?.Headers.ContentType?.ToString() ?? "application/json");
        }
        catch (HttpRequestException)
        {
            // Do not expose upstream addresses, bearer credentials or exception details.
            return (System.Net.HttpStatusCode.ServiceUnavailable, false,
                "{\"code\":\"AUTHGATE_UPSTREAM_UNAVAILABLE\"}", "application/json");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return (System.Net.HttpStatusCode.ServiceUnavailable, false,
                "{\"code\":\"AUTHGATE_UPSTREAM_UNAVAILABLE\"}", "application/json");
        }
    }
}
