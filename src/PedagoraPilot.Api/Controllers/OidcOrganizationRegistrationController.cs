using System.ComponentModel.DataAnnotations;
using DomainRelay.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PedagoraPilot.Api.Services;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Access.Members;
using PedagoraPilot.Application.Organizations.Provision;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Api.Controllers;

[ApiController]
[Route("api/v1/oidc/registration/organization")]
[Authorize(AuthenticationSchemes = "AuthGateOidc")]
public sealed class OidcOrganizationRegistrationController(
    IConfiguration configuration, IHttpClientFactory clients, IMediator mediator,
    IOrganizationRepository organizations, IOrganizationMemberRepository members,
    ILogger<OidcOrganizationRegistrationController> logger) : ControllerBase
{
    private readonly OidcRegistrationAuthority authority = new(configuration, clients);
    public sealed record RegistrationBody([Required, StringLength(200, MinimumLength = 1)] string OrganizationName);
    private const string OwnerRole = PedagoraPilotRoleCodes.OrganizationAdministrator;
    private bool Enabled => configuration.GetValue<bool>("OidcApi:Enabled") &&
        configuration.GetValue<bool>("OidcApi:BusinessEnforcementEnabled") &&
        configuration.GetValue<bool>("OidcApi:SelfRegistrationEnabled");

    private bool AdditionalEnabled => configuration.GetValue<bool>("OidcApi:Enabled") &&
        configuration.GetValue<bool>("OidcApi:BusinessEnforcementEnabled") &&
        (configuration.GetValue<bool?>("OidcApi:AdditionalOrganizationEnabled") ?? true);

    private bool AsyncEnrollment => configuration.GetValue<bool>("OidcApi:EnableAsyncOrganizationEnrollment");

    public sealed record AdditionalBody([Required, StringLength(200, MinimumLength = 1)] string OrganizationName, Guid RequestId);

    [HttpGet("additional")]
    public async Task<IActionResult> AdditionalState(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!AdditionalEnabled) return NotFound();
        if (!TryIdentity(out _, out var token)) return Unauthorized();
        try
        {
            using var remote = await authority.AdditionalStateAsync(token, ct);
            var value = remote.RootElement;
            string? Get(string name) => value.TryGetProperty(name, out var item) && item.ValueKind == System.Text.Json.JsonValueKind.String ? item.GetString() : null;
            return Ok(new {
                enabled = value.TryGetProperty("additionalOrganizationEnabled", out var enabled) && enabled.ValueKind == System.Text.Json.JsonValueKind.True,
                operationId = Get("additionalOperationId"), status = Get("additionalState"), organizationId = Get("additionalOrganizationId")
            });
        }
        catch (OidcRegistrationAuthorityException e) { return AuthorityFailure(e.Status, e.Code); }
    }

    [HttpPost("additional")]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> CreateAdditional([FromBody] AdditionalBody request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!AdditionalEnabled) return NotFound();
        if (!TryIdentity(out _, out var token)) return Unauthorized();
        var name = request.OrganizationName?.Trim();
        if (request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(name) || name.Length > 200 || name.Any(char.IsControl))
            return BadRequest(new { code = "ORGANIZATION_NAME_INVALID" });
        try
        {
            var operationId = await authority.EnrollAsync(token, name, ct, request.RequestId);
            return Accepted(new { operationId, status = "pending_provisioning" });
        }
        catch (OidcRegistrationAuthorityException e) { return AuthorityFailure(e.Status, e.Code); }
    }

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!Enabled) return NotFound();
        if (!TryIdentity(out var subject, out var token)) return Unauthorized();
        if (!AsyncEnrollment && !authority.Configured) return Unavailable();
        try
        {
            var existing = await RecoverableOwnerOrganization(subject, ct);
            if (existing is not null)
            {
                var access = await CheckOwnerAccess(subject, existing.Id, ct);
                if (access.Denied) return Ok(new { state = "blocked" });
                if (!access.Resolved) return Unavailable();
                return Ok(new { state = HasOwnerPermissions(access) ? "recovery" : "blocked", organizationName = existing.LegalName });
            }
            if (AsyncEnrollment)
            {
                var remote = await authority.GetPolicyAsync(token, ct);
                if (!remote.OrganizationEnrollmentEnabled || remote.NextStep == "AccessDenied") return Ok(new { state = "blocked" });
                var registrationState = remote.ProvisioningState switch
                {
                    "pending" => "processing",
                    "failed" or "reconciliation_required" or "completed" => "review",
                    null => remote.CanCreate ? "available" : "blocked",
                    _ => "review"
                };
                return Ok(new { state = registrationState, operationId = remote.OperationId });
            }
            var state = await LocalState(subject, ct);
            if (state.Blocked) return Ok(new { state = "blocked" });
            var policy = await authority.GetPolicyAsync(token, ct);
            if (state.Organization is not null && policy.CanResume)
                return Ok(new { state = "pending", organizationName = state.Organization.LegalName });
            return Ok(new { state = state.Organization is null && policy.CanCreatePersonal ? "available" : "blocked" });
        }
        catch (OidcRegistrationAuthorityException e) { return AuthorityFailure(e.Status, e.Code); }
    }

    [HttpPost]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Register([FromBody] RegistrationBody request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!Enabled) return NotFound();
        if (!TryIdentity(out var subject, out var token)) return Unauthorized();
        if (!AsyncEnrollment && !authority.Configured) return Unavailable();
        var name = request.OrganizationName?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200 || name.Any(char.IsControl))
            return BadRequest(new { code = "ORGANIZATION_NAME_INVALID" });
        try
        {
            var existing = await RecoverableOwnerOrganization(subject, ct);
            if (existing is not null)
            {
                // Recovery is never a grant: the existing AuthGate entitlement must suffice.
                if (!string.Equals(name, existing.LegalName, StringComparison.Ordinal))
                    return Conflict(new { code = "REGISTRATION_STATE_CHANGED" });
                return await RecoverOwner(subject, token, existing.Id, ct);
            }
            if (AsyncEnrollment)
            {
                var operationId = await authority.EnrollAsync(token, name, ct);
                return Accepted(new { operationId, status = "pending_provisioning" });
            }
            var local = await LocalState(subject, ct);
            if (local.Blocked) return Conflict(new { code = "REGISTRATION_STATE_CHANGED" });
            var policy = await authority.GetPolicyAsync(token, ct);
            if (!(local.Organization is null ? policy.CanCreatePersonal : policy.CanResume)) return Forbid();
            var identity = await authority.GetIdentityAsync(subject, token, ct);
            var display = identity.DisplayName[..Math.Min(identity.DisplayName.Length, 100)];
            // The existing command commits its own unit of work and the owner has a unique DB index.
            var created = local.Organization is null;
            var orgId = local.Organization?.Id ?? (await mediator.Send(new ProvisionOrganizationCommand(
                subject, name, null, display, display, identity.Email, identity.Phone, RequireNew: true,
                VerifiedOwnerDisplayName: identity.DisplayName), ct)).OrganizationId;
            var current = await organizations.GetByOwnerUserIdAsync(subject, false, ct);
            if (current?.Id != orgId || current.Status is not (OrganizationStatus.Active or OrganizationStatus.Draft) ||
                await members.GetByAuthGateUserAsync(orgId, subject, false, ct) is not null)
                return Conflict(new { code = "REGISTRATION_STATE_CHANGED" });
            policy = await authority.GetPolicyAsync(token, ct);
            // Only a newly created organization or a previously eligible draft may request a grant.
            if (policy.CanCreatePersonal && (created || current.Status == OrganizationStatus.Draft))
                await authority.EnsureOwnerAsync(identity, orgId, ct);
            else if (!policy.CanResume) return Forbid();
            var access = await CheckOwnerAccess(subject, orgId, ct);
            if (access.Denied) return Forbid();
            if (!access.Resolved) return Unavailable();
            if (!HasOwnerPermissions(access)) return Forbid();
            await mediator.Send(new SyncOrganizationMemberCommand(orgId, subject, identity.Email, display, display,
                new[] { OwnerRole }, true, CreateOwnerOnly: true), ct);
            return Ok(new { status = "registered" });
        }
        catch (OidcRegistrationAuthorityException e) { return AuthorityFailure(e.Status, e.Code); }
    }

    private async Task<Organization?> RecoverableOwnerOrganization(Guid subject, CancellationToken ct)
    {
        var org = await organizations.GetByOwnerUserIdAsync(subject, false, ct);
        if (org is null || org.Status != OrganizationStatus.Active) return null;
        return await members.GetByAuthGateUserAsync(org.Id, subject, false, ct) is null ? org : null;
    }

    private Task<OidcEffectivePermissionGateway.Result> CheckOwnerAccess(Guid subject, Guid orgId, CancellationToken ct) =>
        OidcEffectivePermissionGateway.ResolveAsync(HttpContext, configuration, clients, subject, "pedagora-pilot", orgId, ct);

    private static bool HasOwnerPermissions(OidcEffectivePermissionGateway.Result access)
    {
        var required = PedagoraPilotRolePermissionDefaults.GetPermissions(OwnerRole);
        return access.Resolved && !access.Denied && required.Any() &&
            required.All(permission => access.Permissions.Contains(permission, StringComparer.OrdinalIgnoreCase));
    }

    private async Task<IActionResult> RecoverOwner(Guid subject, string token, Guid orgId, CancellationToken ct)
    {
        var identity = await authority.GetIdentityAsync(subject, token, ct);
        var access = await CheckOwnerAccess(subject, orgId, ct);
        if (access.Denied) return Forbid();
        if (!access.Resolved) return Unavailable();
        if (!HasOwnerPermissions(access)) return Forbid();
        var display = identity.DisplayName[..Math.Min(identity.DisplayName.Length, 100)];
        await mediator.Send(new SyncOrganizationMemberCommand(orgId, subject, identity.Email, display, display,
            new[] { OwnerRole }, true, CreateOwnerOnly: true), ct);
        logger.LogInformation("OIDC owner membership reconciled for organization {OrganizationId}", orgId);
        return Ok(new { status = "registered" });
    }

    private async Task<(bool Blocked, Organization? Organization)> LocalState(Guid subject, CancellationToken ct)
    {
        if ((await members.ListActiveOrganizationIdsByAuthGateUserAsync(subject, ct)).Count != 0)
            return (true, null);
        var org = await organizations.GetByOwnerUserIdAsync(subject, false, ct);
        if (org is null) return (false, null);
        // Never reactivate an existing (including inactive) local membership or a non-draft organization.
        if (org.Status != OrganizationStatus.Draft ||
            await members.GetByAuthGateUserAsync(org.Id, subject, false, ct) is not null)
            return (true, null);
        return (false, org);
    }

    private bool TryIdentity(out Guid subject, out string token)
    {
        token = string.Empty;
        if (!Guid.TryParse(User.FindFirst("sub")?.Value, out subject) || subject == Guid.Empty) return false;
        var audiences = User.FindAll("aud").Select(c => c.Value).Distinct(StringComparer.Ordinal).ToArray();
        if (audiences.Length != 1 || audiences[0] != "api://pedagora-pilot") return false;
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
        token = header[7..].Trim();
        return token.Length is > 0 and <= 16384;
    }
    private IActionResult AuthorityFailure(int status, string? code) => status switch
    {
        403 => Forbid(),
        409 => Conflict(new { code = code ?? "REGISTRATION_AUTHORITY_CONFLICT" }),
        _ => Unavailable()
    };
    private IActionResult Unavailable() => StatusCode(503, new { code = "REGISTRATION_AUTHORITY_UNAVAILABLE" });
}
