using AuthGate.Auth.Application.Features.Auth.Commands.RegisterWithTenant;
using AuthGate.Auth.Domain.Repositories;
using System.Text.Json;
using AuthGate.Auth.Oidc;
using AuthGate.Auth.Application.Common.Clients;
using AuthGate.Auth.Domain.Entities;
using AuthGate.Auth.Domain.Enums;
using AuthGate.Auth.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AuthGate.Auth.Controllers;

/// <summary>
/// Identity-proofed registration discovery. It never creates a membership or grants permissions.
/// The application is derived from the signed token audience, never from a request parameter.
/// </summary>
[ApiController]
[Route("api/oidc/registration")]
[Authorize(AuthenticationSchemes = "OidcPermissionResolution")]
public sealed class OidcApplicationRegistrationContextController(
    IConfiguration configuration,
    AuthDbContext db,
    UserManager<User> users, IUnitOfWork unitOfWork, IOutboxRepository outbox,
    IMfaSecretRepository mfaSecrets, IApplicationProviderResolver resolver) : ControllerBase
{
    /// <summary>
    /// Authenticated opt-in for organizationless applications only.
    /// Caller identity and application are derived solely from the validated OIDC access token.
    /// Tenant-oriented enrollments MUST follow their business-specific invitation/approval flow.
    /// </summary>
    [HttpPost("self-enroll")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("register")]
    public async Task<IActionResult> SelfEnroll(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!configuration.GetValue<bool>("Oidc:Enabled")) return NotFound();
        if (!Guid.TryParse(User.FindFirst("sub")?.Value, out var subject) || subject == Guid.Empty)
            return Unauthorized();

        var app = OidcApplicationRegistry.Resolve(configuration, User);
        if (app is null || !app.AllowSelfRegistration || app.RequiresOrganization) return Forbid();
        var clientId = app.ClientId;
        var appCode = app.ApplicationCode;

        var initial = await users.FindByIdAsync(subject.ToString("D"));
        var normalizedEmail = initial?.NormalizedEmail;
        if (string.IsNullOrWhiteSpace(normalizedEmail)) return Forbid();
        db.Entry(initial!).State = EntityState.Detached;
        await unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            // Serialize enrollment across clients of the same identity, including web/mobile aliases.
            await outbox.LockEmailConfirmationAsync(normalizedEmail, cancellationToken);
            var identity = await users.FindByIdAsync(subject.ToString("D"));
            if (!ApplicationEnrollmentPolicy.IsEligible(identity, DateTime.UtcNow) ||
                identity!.NormalizedEmail != normalizedEmail || await users.IsLockedOutAsync(identity))
                return Forbid();
            if (configuration.GetValue<bool>("Registration:RequireOidcForExistingIdentity") ||
                configuration.GetValue<bool>($"Provisioning:RequireRecentSelfEnrollmentClients:{clientId}"))
            {
                var evidence = OidcAuthenticationEvidence.FromAccessToken(User, subject,
                    await users.GetSecurityStampAsync(identity));
                if (evidence is null || !evidence.IsRecent(DateTimeOffset.UtcNow, OidcAuthenticationEvidence.EnrollmentMaxAge))
                    return Conflict(new { code = "APPLICATION_ENROLLMENT_RECENT_AUTH_REQUIRED" });
                if ((identity.MfaEnabled || await users.GetTwoFactorEnabledAsync(identity) ||
                    (await mfaSecrets.GetByUserIdAsync(subject, cancellationToken))?.IsEnabled == true) && !evidence.Mfa)
                    return Conflict(new { code = "APPLICATION_ENROLLMENT_MFA_PROOF_REQUIRED" });
            }
            var state = await ApplicationEnrollmentPolicy.ReadAsync(db, subject, appCode, clientId, false, cancellationToken);
            if (state == ApplicationEnrollmentState.Blocked)
                return Conflict(new { code = "APPLICATION_MEMBERSHIP_REQUIRES_APPROVAL" });
            if (state == ApplicationEnrollmentState.Active)
                return Ok(new { status = "AlreadyRegistered", applicationCode = appCode });

            var configuredOnly = await db.Set<UserAppAccess>().SingleOrDefaultAsync(
                x => x.UserId == subject && x.AppId == clientId, cancellationToken);
            if (configuredOnly is not null)
            {
                if (!configuredOnly.IsConfigurationOnly || configuredOnly.ApplicationCode != appCode ||
                    configuredOnly.OrganizationId.HasValue || configuredOnly.InitialRole is not null)
                    return Conflict(new { code = "APPLICATION_MEMBERSHIP_REQUIRES_APPROVAL" });
                // A separate, explicitly requested ordinary enrollment may coexist with the admin grant.
                configuredOnly.Status = "Active";
                configuredOnly.InitialRole = app.InitialRole;
                configuredOnly.IsDefault = true;
            }
            else
            {
                db.Set<UserAppAccess>().Add(new UserAppAccess
                {
                    UserId = subject, AppId = clientId, ApplicationCode = appCode,
                    OrganizationId = null, Status = "Active", InitialRole = app.InitialRole,
                    IsDefault = true, GrantedAtUtc = DateTime.UtcNow, CreatedAtUtc = DateTime.UtcNow
                });
            }
            await unitOfWork.CommitTransactionAsync(cancellationToken);
            return Ok(new { status = "Registered", applicationCode = appCode });
        }
        catch (DbUpdateException)
        {
            return Conflict(new { code = "APPLICATION_ENROLLMENT_CONFLICT" });
        }
        finally
        {
            await unitOfWork.RollbackTransactionAsync(CancellationToken.None);
        }
    }

    public sealed record OrganizationEnrollmentRequest(string OrganizationName, string? Phone, Guid? AdditionalRequestId = null);

    [HttpPost("organization-enroll")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("register")]
    public async Task<IActionResult> OrganizationEnroll([FromBody] OrganizationEnrollmentRequest request,
        CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var additional = request.AdditionalRequestId.HasValue;
        if (!configuration.GetValue<bool>("Oidc:Enabled") ||
            (!additional && (!configuration.GetValue<bool>("Provisioning:EnableOidcOrganizationEnrollment") ||
                  !configuration.GetValue<bool>("Registration:RequireOidcForExistingIdentity")))) return NotFound();
        if (!Guid.TryParse(User.FindFirst("sub")?.Value, out var subject) || subject == Guid.Empty)
            return Unauthorized();
        var app = OidcApplicationRegistry.Resolve(configuration, User);
        if (app is null || !app.RequiresOrganization ||
            (!additional && (!app.AllowSelfRegistration ||
                !configuration.GetValue<bool>($"Provisioning:OrganizationEnrollmentClients:{app.ClientId}")))) return Forbid();
        if (additional && !CanEnrollAdditional(app)) return Forbid();
        var descriptor = resolver.ResolveApplication(app.ClientId);
        if (descriptor.ClientId != app.ClientId || descriptor.ApplicationCode != app.ApplicationCode ||
            !descriptor.RequiresOrganization || (!additional && !descriptor.AllowSelfRegistration) ||
            string.IsNullOrWhiteSpace(descriptor.InitialRole)) return Forbid();
        if (string.IsNullOrWhiteSpace(request.OrganizationName) || request.OrganizationName.Length > 200 ||
            request.Phone?.Length > 50 || (request.AdditionalRequestId.HasValue && request.OrganizationName.Any(char.IsControl))) return BadRequest(new { code = "APPLICATION_ENROLLMENT_INVALID" });
        var initial = await users.FindByIdAsync(subject.ToString("D"));
        var normalizedEmail = initial?.NormalizedEmail;
        if (string.IsNullOrWhiteSpace(normalizedEmail)) return Forbid();
        // Reload under the same advisory lock as initial registration. The first lookup
        // only discovers the lock key, never authorizes a mutation.
        db.Entry(initial!).State = EntityState.Detached;
        await unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            await outbox.LockEmailConfirmationAsync(normalizedEmail, cancellationToken);
            var identity = await users.FindByIdAsync(subject.ToString("D"));
            if (identity is not { IsActive: true, EmailConfirmed: true } ||
                identity.Status != UserStatus.Active || identity.DeactivatedAtUtc.HasValue ||
                identity.NormalizedEmail != normalizedEmail || string.IsNullOrWhiteSpace(identity.Email) ||
                identity.IsLockedOut || await users.IsLockedOutAsync(identity) || identity.MustChangePassword ||
                (identity.MustChangePasswordBeforeUtc.HasValue && DateTime.UtcNow > identity.MustChangePasswordBeforeUtc.Value))
                return Forbid();
            var evidence = OidcAuthenticationEvidence.FromAccessToken(User, subject,
                await users.GetSecurityStampAsync(identity));
            if (evidence is null || !evidence.IsRecent(DateTimeOffset.UtcNow, OidcAuthenticationEvidence.EnrollmentMaxAge))
                return Conflict(new { code = "APPLICATION_ENROLLMENT_RECENT_AUTH_REQUIRED" });
            if ((identity.MfaEnabled || await users.GetTwoFactorEnabledAsync(identity) ||
                (await mfaSecrets.GetByUserIdAsync(subject, cancellationToken))?.IsEnabled == true) && !evidence.Mfa)
                return Conflict(new { code = "APPLICATION_ENROLLMENT_MFA_PROOF_REQUIRED" });
            if (additional && (request.AdditionalRequestId == Guid.Empty || !CanEnrollAdditional(app)))
                return Forbid();
            if (!additional && await ApplicationEnrollmentPolicy.ReadAsync(db, subject, app.ApplicationCode,
                    app.ClientId, true, cancellationToken) != ApplicationEnrollmentState.Missing)
                return Conflict(new { code = "APPLICATION_MEMBERSHIP_REQUIRES_APPROVAL" });
            var history = await outbox.ListProvisioningHistoryAsync(subject, cancellationToken);
            ProvisioningOperation[] operations;
            try { operations = history.Select(ProvisioningOperation.FromMessage).ToArray(); }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            { return Conflict(new { code = "APPLICATION_ENROLLMENT_RECONCILIATION_REQUIRED" }); }
            if (additional)
            {
                var scoped = operations.Where(o => o.ClientId == app.ClientId && o.Payload.AdditionalRequestId.HasValue).ToArray();
                var replays = scoped.Where(o => o.Payload.AdditionalRequestId == request.AdditionalRequestId).ToArray();
                if (replays.Length > 1)
                    return Conflict(new { code = "APPLICATION_ENROLLMENT_RECONCILIATION_REQUIRED" });
                if (replays.Length == 1)
                {
                    var replay = replays[0];
                    if (replay.Payload.OrganizationName != request.OrganizationName.Trim() ||
                        replay.Payload.Phone != request.Phone?.Trim())
                        return Conflict(new { code = "APPLICATION_ENROLLMENT_RECONCILIATION_REQUIRED" });
                    return Accepted(new { operationId = replay.OperationId, status = "pending_provisioning" });
                }
                // A failed operation may have created a remote tenant: reconcile before opening another.
                if (scoped.Any(o => o.State != ProvisioningOperationState.Completed) ||
                    operations.Any(o => BelongsToApplication(o.ClientId, app) && o.State != ProvisioningOperationState.Completed))
                    return Conflict(new { code = "APPLICATION_ENROLLMENT_RECONCILIATION_REQUIRED" });
            }
            var matching = additional ? Array.Empty<ProvisioningOperation>() :
                operations.Where(o => !o.Payload.AdditionalRequestId.HasValue && BelongsToApplication(o.ClientId, app)).ToArray();
            if (matching.Length > 1) return Conflict(new { code = "APPLICATION_ENROLLMENT_RECONCILIATION_REQUIRED" });
            if (matching.Length == 1)
            {
                var existing = matching[0];
                if (!string.Equals(existing.ClientId, app.ClientId, StringComparison.OrdinalIgnoreCase) ||
                    existing.State is ProvisioningOperationState.Failed or ProvisioningOperationState.Completed ||
                    existing.Payload.OrganizationName != request.OrganizationName.Trim() ||
                    existing.Payload.Phone != request.Phone?.Trim())
                    return Conflict(new { code = "APPLICATION_ENROLLMENT_RECONCILIATION_REQUIRED" });
                return Accepted(new { operationId = existing.OperationId, status = "pending_provisioning" });
            }
            var payload = new ProvisionOrganizationPayload
            {
                SchemaVersion = ProvisioningOperation.CurrentSchemaVersion,
                AdditionalRequestId = request.AdditionalRequestId,
                ClientId = app.ClientId, UserId = subject, Email = identity.Email,
                OrganizationName = request.OrganizationName.Trim(), Phone = request.Phone?.Trim(),
                FirstName = identity.FirstName ?? string.Empty, LastName = identity.LastName ?? string.Empty
            };
            var message = OutboxMessage.Create(OutboxMessageType.ProvisionOrganization,
                JsonSerializer.Serialize(payload), subject, Guid.NewGuid().ToString("N"));
            await outbox.AddAsync(message, cancellationToken);
            await unitOfWork.CommitTransactionAsync(cancellationToken);
            return Accepted(new { operationId = message.Id, status = "pending_provisioning" });
        }
        finally
        {
            // Also releases the lock for every early return; no-op after commit.
            await unitOfWork.RollbackTransactionAsync(CancellationToken.None);
        }
    }

    [HttpGet("context")]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!configuration.GetValue<bool>("Oidc:Enabled")) return NotFound();

        if (!Guid.TryParse(User.FindFirst("sub")?.Value, out var subject) || subject == Guid.Empty)
            return Unauthorized();

        var app = OidcApplicationRegistry.Resolve(configuration, User);
        if (app is null) return Forbid();
        var applicationCode = app.ApplicationCode;

        var identity = await users.FindByIdAsync(subject.ToString("D"));
        if (!ApplicationEnrollmentPolicy.IsEligible(identity, DateTime.UtcNow) ||
            await users.IsLockedOutAsync(identity!)) return Forbid();

        var state = await ApplicationEnrollmentPolicy.ReadAsync(db, subject, applicationCode,
            app.ClientId, app.RequiresOrganization, cancellationToken);
        var active = state == ApplicationEnrollmentState.Active;
        var denied = state == ApplicationEnrollmentState.Blocked;
        var nextStep = denied || (!active && !app.AllowSelfRegistration) ? "AccessDenied" :
            active ? "Bootstrap" : "PartielRegisterApplication";

        var enrollmentEnabled = app.RequiresOrganization && app.AllowSelfRegistration &&
            configuration.GetValue<bool>("Provisioning:EnableOidcOrganizationEnrollment") &&
            configuration.GetValue<bool>("Registration:RequireOidcForExistingIdentity") &&
            configuration.GetValue<bool>($"Provisioning:OrganizationEnrollmentClients:{app.ClientId}");
        var additionalEnabled = CanEnrollAdditional(app);
        string? provisioningState = null;
        Guid? additionalOperationId = null;
        Guid? additionalOrganizationId = null;
        string? additionalState = null;
        Guid? operationId = null;
        if ((enrollmentEnabled && !denied) || additionalEnabled)
        {
            var history = await outbox.ListProvisioningHistoryAsync(subject, cancellationToken);
            try
            {
                var scoped = history.Select(ProvisioningOperation.FromMessage)
                    .Where(o => BelongsToApplication(o.ClientId, app)).ToArray();
                var matching = scoped.Where(o => !o.Payload.AdditionalRequestId.HasValue).ToArray();
                var latest = scoped.LastOrDefault(o => o.Payload.AdditionalRequestId.HasValue && o.ClientId == app.ClientId);
                if (latest is not null)
                {
                    additionalOperationId = latest.OperationId;
                    additionalState = latest.State switch
                    {
                        ProvisioningOperationState.Completed => "completed",
                        ProvisioningOperationState.Failed => "failed",
                        _ => "pending"
                    };
                    if (latest.State == ProvisioningOperationState.Completed)
                        additionalOrganizationId = await db.ApplicationProvisioning.AsNoTracking()
                            .Where(x => x.Id == latest.OperationId && x.UserId == subject && x.ClientId == app.ClientId)
                            .Select(x => x.ResultOrganizationId).SingleOrDefaultAsync(cancellationToken);
                }
                if (!enrollmentEnabled || denied) { /* preserve initial registration policy */ }
                else if (matching.Length > 1) provisioningState = "reconciliation_required";
                else if (matching.Length == 1 && !string.Equals(matching[0].ClientId, app.ClientId, StringComparison.OrdinalIgnoreCase))
                    provisioningState = "reconciliation_required";
                else if (matching.Length == 1)
                {
                    operationId = matching[0].OperationId;
                    provisioningState = matching[0].State switch
                    {
                        ProvisioningOperationState.Failed => "failed",
                        ProvisioningOperationState.Completed => "completed",
                        _ => "pending"
                    };
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            { if (enrollmentEnabled && !denied) provisioningState = "reconciliation_required"; if (additionalEnabled) additionalState = "failed"; }
        }
        return Ok(new
        {
            organizationEnrollmentEnabled = enrollmentEnabled,
            additionalOrganizationEnabled = additionalEnabled,
            additionalOperationId, additionalState, additionalOrganizationId,
            provisioningState,
            operationId,
            nextStep,
            registrationAllowed = !denied && !active && app.AllowSelfRegistration &&
                provisioningState is not ("failed" or "completed" or "reconciliation_required"),
            personalRegistrationAllowed = ApplicationAccessPolicy.Resolve(configuration, applicationCode)
                .CanRequestScopedAccess(denied, app.AllowSelfRegistration, app.RequiresOrganization),
            requiresOrganization = app.RequiresOrganization,
            businessSessionEstablished = false,
            permissionsResolved = false
        });
    }
    private bool CanEnrollAdditional(OidcApplicationRegistry.Client app) =>
        app.RequiresOrganization &&
        configuration.GetValue<bool>($"ClientApplications:Clients:{app.ClientId}:AllowAdditionalOrganizationEnrollment") &&
        AdditionalOrganizationEnrollmentPolicy.IsEnabled(resolver, app.ClientId, app.ApplicationCode,
            ApplicationAccessPolicy.Resolve(configuration, app.ApplicationCode));

    private bool BelongsToApplication(string clientId, OidcApplicationRegistry.Client app) =>
        string.Equals(clientId, app.ClientId, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(configuration[$"ClientApplications:Clients:{clientId}:ApplicationCode"]?.Trim(),
            app.ApplicationCode, StringComparison.OrdinalIgnoreCase);
}
