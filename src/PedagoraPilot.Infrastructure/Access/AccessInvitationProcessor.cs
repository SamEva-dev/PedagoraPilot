using Microsoft.EntityFrameworkCore;
using Itech.Emailing.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PedagoraPilot.Application.Abstractions.Identity;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Access.Invitations;
using PedagoraPilot.Application.Access.Members;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Training;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Infrastructure.Access;

public sealed class AccessInvitationProcessor(
    IAccessInvitationRepository invitations,
    IApplicationIdentityAccess identity,
    IOrganizationMemberRepository members,
    IStudentMemberProvisioner studentMembers,
    ICohortRepository cohorts,
    IProgramOfferingRepository offerings,
    ITrainingSiteRepository sites,
    ITrainingProgramRepository programs,
    ICohortTrainerAssignmentRepository trainerAssignments,
    ICohortViewerAssignmentRepository viewerAssignments,
    IReinvitationBusinessGuard reinvitationGuard,
    IWorkplaceTutorAssignmentRepository tutorAssignments,
    IUnitOfWork unitOfWork,
    PedagoraPilot.Infrastructure.Persistence.PedagoraPilotDbContext db,
    IIdempotentEmailingService emailing,
    IConfiguration configuration,
    IHostEnvironment environment,
    ILogger<AccessInvitationProcessor> logger) : IAccessInvitationProcessor
{
    public async Task ProcessCreatedAsync(Guid invitationId, string token, Guid eventId, CancellationToken ct = default)
    {
        var invitation = await invitations.GetByIdAsync(new AccessInvitationId(invitationId), true, ct);
        if (invitation is null || !invitation.IsUsable(DateTime.UtcNow) || !invitation.MatchesToken(token)) return;

        var bypass = IsInvitationBypassEnabled();
        if (bypass)
        {
            // QA bypass is restricted to explicit staging configuration. It bypasses
            // email acceptance, NOT AuthGate authentication or tenant authorization.
            var stagingQa = environment.IsStaging();
            var password = stagingQa
                ? configuration["QA:InvitationInitialPassword"]
                : configuration["AccessInvitations:DevelopmentDefaultPassword"];
            if (string.IsNullOrWhiteSpace(password) || (stagingQa && password.Length < 8))
                throw new InvalidOperationException(stagingQa
                    ? "QA:InvitationInitialPassword must be configured with at least 8 characters in staging."
                    : "AccessInvitations:DevelopmentDefaultPassword is required when bypass is enabled.");
            // The configured QA bypass may accept an explicitly authorized reinvitation;
            // it must never supply a replacement password to an existing identity.
            await AcceptCoreAsync(invitation, invitation.ReinvitedAuthGateUserId.HasValue ? null : password,
                emailConfirmed: true, ct, invitation.ReinvitedAuthGateUserId);
            return;
        }

        var acceptBase = configuration["AccessInvitations:FrontendAcceptUrl"]?.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(acceptBase))
            throw new InvalidOperationException("AccessInvitations:FrontendAcceptUrl is required when email acceptance is enabled.");

        // Production links must not disclose a single-use invitation token over HTTP.
        if (!Uri.TryCreate(acceptBase, UriKind.Absolute, out var acceptUri) ||
            (!environment.IsDevelopment() && acceptUri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException("ACCESS_INVITATION_HTTPS_URL_REQUIRED");
        var url = $"{acceptBase}/{Uri.EscapeDataString(token)}";
        var displayName = string.Join(' ', new[] { invitation.FirstName, invitation.LastName }.Where(x => !string.IsNullOrWhiteSpace(x))).Trim();
        if (displayName.Length == 0) displayName = invitation.Email;
        await emailing.QueueHtmlOnceAsync(
            invitation.Email,
            "Invitation à rejoindre Pedagora Pilot",
            $"<p>Bonjour {System.Net.WebUtility.HtmlEncode(displayName)},</p><p>Vous êtes invité à rejoindre Pedagora Pilot.</p><p><a href=\"{System.Net.WebUtility.HtmlEncode(url)}\">Accepter l'invitation</a></p>",
            $"Bonjour {displayName}, vous êtes invité à rejoindre Pedagora Pilot : {url}",
            attachments: null,
            tags: EmailUseCaseTags.AccessInviteUser,
            idempotencyKey: $"pedagora:invite:{invitation.OrganizationId:N}:{eventId:N}",
            tenantId: invitation.OrganizationId,
            cancellationToken: ct);
    }

    public bool CanRecoverQaInvitation(AccessInvitation invitation) =>
        QaInvitationRecoveryPolicy.CanRecover(invitation,
            QaInvitationRecoveryPolicy.IsEnabled(environment.IsStaging(),
                configuration.GetValue<bool>("QA:Enabled"),
                configuration.GetValue<bool>("QA:BypassInvitationAcceptance"),
                configuration.GetValue<bool>("QA:InvitationRecoveryEnabled"),
                configuration.GetValue<bool>("AccessInvitations:BypassEmailAcceptance"),
                configuration["QA:InvitationInitialPassword"]),
            configuration.GetSection("QA:InvitationRecoveryAllowedEmails").GetChildren().Select(x => x.Value),
            DateTime.UtcNow);

    public async Task<AcceptedAccessInvitationResult> RecoverQaAsync(Guid organizationId, Guid invitationId, CancellationToken ct = default)
    {
        var invitation = await invitations.GetByIdAsync(new AccessInvitationId(invitationId), true, ct);
        if (invitation is null || invitation.OrganizationId != organizationId)
            throw new NotFoundApplicationException("ACCESS_INVITATION_NOT_FOUND");
        if (!CanRecoverQaInvitation(invitation))
            throw new ForbiddenApplicationException("ACCESS_QA_RECOVERY_DISABLED");
        // Existing identities must accept with the original token and their own authenticated session.
        if (await identity.ExistingActiveIdentityAsync(invitation.Email, ct))
            throw new ConflictApplicationException("ACCESS_QA_RECOVERY_EXISTING_IDENTITY");
        try
        {
            // AuthGate also checks RejectExistingIdentity inside its email lock: the
            // preliminary lookup alone would race with a concurrent registration.
            var userId = await AcceptCoreAsync(invitation, configuration["QA:InvitationInitialPassword"],
                emailConfirmed: true, ct, rejectExistingIdentity: true);
            return new AcceptedAccessInvitationResult(userId, invitation.Email);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            throw new ConflictApplicationException("ACCESS_QA_RECOVERY_IDENTITY_CONFLICT");
        }
    }

    public async Task<AccessInvitationPreparation> PrepareAsync(string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("ACCESS_INVITATION_INVALID_OR_EXPIRED");
        var hash = AccessInvitation.ComputeTokenHash(token);
        var invitation = await invitations.GetByTokenHashAsync(hash, false, ct)
            ?? throw new InvalidOperationException("ACCESS_INVITATION_NOT_FOUND");
        if (!invitation.MatchesToken(token) || !invitation.IsUsable(DateTime.UtcNow))
            throw new InvalidOperationException("ACCESS_INVITATION_INVALID_OR_EXPIRED");
        // An obsolete tutor invitation must not even offer a password enrollment page.
        if (string.Equals(invitation.RequestedRole, PedagoraPilotRoleCodes.InternshipTutor, StringComparison.OrdinalIgnoreCase))
        {
            var linked = await tutorAssignments.GetByInvitationAsync(invitation.OrganizationId, invitation.Id.Value, ct);
            if (!linked.Any(x => x.Status == PedagoraPilot.Domain.Workplace.WorkplaceTutorAssignmentStatus.Pending))
                throw new UnauthorizedAccessException("WORKPLACE_TUTOR_INVITATION_REVOKED");
        }
        var existingActive = await identity.ExistingActiveIdentityAsync(invitation.Email, ct);
        return new AccessInvitationPreparation(invitation.Email, existingActive);
    }

    public async Task<AcceptedAccessInvitationResult> AcceptAsync(string token, string? password, string? authenticatedEmail, CancellationToken ct = default, Guid? authenticatedSubject = null)
    {
        var hash = AccessInvitation.ComputeTokenHash(token);
        var invitation = await invitations.GetByTokenHashAsync(hash, true, ct)
            ?? throw new InvalidOperationException("ACCESS_INVITATION_NOT_FOUND");
        if (!invitation.MatchesToken(token) || !invitation.IsUsable(DateTime.UtcNow))
            throw new InvalidOperationException("ACCESS_INVITATION_INVALID_OR_EXPIRED");
        // Prevent an obsolete invitation from provisioning a role after tutor reassignment.
        if (string.Equals(invitation.RequestedRole, PedagoraPilotRoleCodes.InternshipTutor, StringComparison.OrdinalIgnoreCase))
        {
            var attached = await tutorAssignments.GetByInvitationAsync(invitation.OrganizationId, invitation.Id.Value, ct);
            if (attached.Count == 0 || attached.All(x => x.Status != PedagoraPilot.Domain.Workplace.WorkplaceTutorAssignmentStatus.Pending))
                throw new UnauthorizedAccessException("WORKPLACE_TUTOR_INVITATION_REVOKED");
        }
        var bypass = IsInvitationBypassEnabled();
        var existingActive = await identity.ExistingActiveIdentityAsync(invitation.Email, ct);
        if (!bypass && !existingActive && string.IsNullOrWhiteSpace(password))
            throw new InvalidOperationException("ACCESS_INVITATION_PASSWORD_REQUIRED");
        // A forwarded invitation link proves possession of the email message, not the
        // identity owning an existing account. Require an authenticated subject with
        // the exact verified email before granting an application membership.
        if (existingActive && !string.Equals(authenticatedEmail?.Trim(), invitation.Email, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("ACCESS_INVITATION_AUTHENTICATION_REQUIRED");
        // Existing AuthGate identities retain their password; never overwrite or reset it.
        if (existingActive) password = null;
        if (authenticatedSubject.HasValue && (!existingActive || authenticatedSubject.Value == Guid.Empty))
            throw new UnauthorizedAccessException("ACCESS_INVITATION_OIDC_SUBJECT_INVALID");
        if (invitation.ReinvitedAuthGateUserId.HasValue &&
            (!existingActive || authenticatedSubject != invitation.ReinvitedAuthGateUserId))
            throw new UnauthorizedAccessException("ACCESS_INVITATION_AUTHENTICATION_REQUIRED");
        // Possession of the valid, single-use invitation token proves control of the invited address.
        // The identity must therefore be confirmed for this invitation even when bypass is disabled.
        var userId = await AcceptCoreAsync(invitation, password, emailConfirmed: true, ct, authenticatedSubject);
        return new AcceptedAccessInvitationResult(userId, invitation.Email);
    }

    private bool IsInvitationBypassEnabled()
    {
        // Never silently allow the legacy local-development bypass in staging.
        var legacyBypass = configuration.GetValue<bool>("AccessInvitations:BypassEmailAcceptance");
        if (legacyBypass && !environment.IsDevelopment())
            throw new InvalidOperationException("AccessInvitations:BypassEmailAcceptance is permitted only in Development.");

        var qaBypass = configuration.GetValue<bool>("QA:BypassInvitationAcceptance");
        if (qaBypass && (!environment.IsStaging() || !configuration.GetValue<bool>("QA:Enabled")))
            throw new InvalidOperationException("QA:BypassInvitationAcceptance requires QA:Enabled in Staging.");

        return legacyBypass || qaBypass;
    }

    private static bool IsCohortStaffInvitation(AccessInvitation invitation) =>
        invitation.CohortId.HasValue &&
        (string.Equals(invitation.RequestedRole, PedagoraPilotRoleCodes.Trainer, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(invitation.RequestedRole, PedagoraPilotRoleCodes.PedagogicalManager, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(invitation.RequestedRole, PedagoraPilotRoleCodes.ReadOnly, StringComparison.OrdinalIgnoreCase));

    private async Task<Cohort?> ValidateInvitedCohortAsync(AccessInvitation invitation, CancellationToken ct)
    {
        if (!IsCohortStaffInvitation(invitation)) return null;
        var cohort = await cohorts.GetByIdAsync(new CohortId(invitation.CohortId!.Value), false, ct);
        if (cohort is null || cohort.OrganizationId != invitation.OrganizationId ||
            cohort.Status is CohortStatus.Completed or CohortStatus.Cancelled)
            throw new ConflictApplicationException("ACCESS_INVITATION_SCOPE_INVALID");
        var offering = await offerings.GetByIdAsync(cohort.ProgramOfferingId, false, ct);
        var site = await sites.GetByIdAsync(cohort.SiteId, false, ct);
        var program = offering is null ? null : await programs.GetByIdAsync(offering.ProgramId, false, ct);
        if (offering is null || !offering.IsActive || offering.SiteId != cohort.SiteId ||
            site is null || site.OrganizationId != invitation.OrganizationId ||
            site.Status is not (TrainingSiteStatus.Active or TrainingSiteStatus.Attention) ||
            program is null || (program.OrganizationId.HasValue && program.OrganizationId.Value != invitation.OrganizationId) ||
            invitation.SiteId != cohort.SiteId || invitation.ProgramId != offering.ProgramId)
            throw new ConflictApplicationException("ACCESS_INVITATION_SCOPE_INVALID");
        return cohort;
    }

    private async Task EnsureInvitedCohortAssignmentAsync(AccessInvitation invitation, OrganizationMember member,
        Guid subject, CancellationToken ct)
    {
        if (!IsCohortStaffInvitation(invitation)) return;
        // Serialize with the existing cohort lock; revalidate live hierarchy inside the commit.
        await cohorts.LockForEnrollmentCapacityAsync(new CohortId(invitation.CohortId!.Value), ct);
        var cohort = await ValidateInvitedCohortAsync(invitation, ct)
            ?? throw new ConflictApplicationException("ACCESS_INVITATION_SCOPE_INVALID");
        if (member.OrganizationId != invitation.OrganizationId || member.AuthGateUserId != subject || !member.IsActive)
            throw new ConflictApplicationException("ASSIGNMENT_ROLE_MISMATCH");
        if (string.Equals(invitation.RequestedRole, PedagoraPilotRoleCodes.ReadOnly, StringComparison.OrdinalIgnoreCase))
        {
            var assignment = await viewerAssignments.GetByUserAndCohortAsync(invitation.OrganizationId, subject, cohort.Id, true, ct);
            if (assignment is null)
                await viewerAssignments.AddAsync(CohortViewerAssignment.Create(invitation.OrganizationId, cohort.Id, member.Id, subject), ct);
            else
            {
                if (assignment.MemberId != member.Id) throw new ConflictApplicationException("ASSIGNMENT_ROLE_MISMATCH");
                assignment.Activate();
            }
            return;
        }
        var trainer = await trainerAssignments.GetByUserAndCohortAsync(invitation.OrganizationId, subject, cohort.Id, true, ct);
        if (trainer is null)
            await trainerAssignments.AddAsync(CohortTrainerAssignment.Create(invitation.OrganizationId, cohort.Id, member.Id, subject), ct);
        else
        {
            if (trainer.MemberId != member.Id) throw new ConflictApplicationException("ASSIGNMENT_ROLE_MISMATCH");
            trainer.Activate();
        }
        // A pedagogical manager's specific manager-of-cohort designation is a separate action.
        // Never displace the existing manager when accepting an invitation.
    }

    private async Task<Guid> AcceptCoreAsync(AccessInvitation invitation, string? password, bool emailConfirmed, CancellationToken ct, Guid? expectedOidcSubject = null, bool rejectExistingIdentity = false)
    {
        await unitOfWork.ExecuteInTransactionAsync(async txCt =>
        {
            await invitations.AcquireCreationLockAsync(invitation.OrganizationId, invitation.Email, txCt);
            if (invitation.CohortId.HasValue && invitation.RequestedRole == PedagoraPilotRoleCodes.Student)
                await cohorts.LockForEnrollmentCapacityAsync(new CohortId(invitation.CohortId.Value), txCt);
            var persisted = await invitations.GetByIdAsync(invitation.Id, false, txCt);
            if (persisted is null || !persisted.IsUsable(DateTime.UtcNow))
                throw new ConflictApplicationException("ACCESS_INVITATION_INVALID_OR_EXPIRED");
            var matchingMembers = await members.Query(false).Where(x => x.OrganizationId == invitation.OrganizationId &&
                x.Email.ToLower() == invitation.Email).Take(2).ToListAsync(txCt);
            if (matchingMembers.Count > 1) throw new ConflictApplicationException("ACCESS_REINVITATION_REVIEW");
            var previous = matchingMembers.SingleOrDefault();
            if (invitation.ReinvitedAuthGateUserId.HasValue)
            {
                if (rejectExistingIdentity || previous is null || !invitation.MatchesReinvitation(previous) ||
                    !ReinvitationRoles.IsOrdinary(invitation.RequestedRole) ||
                    expectedOidcSubject != invitation.ReinvitedAuthGateUserId || !string.IsNullOrWhiteSpace(password))
                    throw new ConflictApplicationException("ACCESS_REINVITATION_REVIEW");
                await reinvitationGuard.ValidateAsync(previous, txCt);
            }
            else if (previous is not null && (!previous.IsActive || previous.AccessLifecycleState is not null ||
                previous.PendingRoleChangeTo is not null))
                throw new ConflictApplicationException("ACCESS_LIFECYCLE_REVIEW");
            invitation.MarkProcessing();
            await unitOfWork.SaveChangesAsync(txCt);
            return true;
        }, ct);
        var reservationVersion = invitation.Version;
        Guid? authGateProvisionedUserId = null;
        try
        {
            // A prior invitation can become impossible to honor when the cohort
            // fills before acceptance. Check before calling AuthGate.EnsureAsync.
            // The final enrollment still rechecks capacity under its DB row lock.
            if (string.Equals(invitation.RequestedRole, PedagoraPilotRoleCodes.Student, StringComparison.OrdinalIgnoreCase))
            {
                if (!invitation.CohortId.HasValue || invitation.CohortId.Value == Guid.Empty)
                    throw new ValidationApplicationException("ACCESS_STUDENT_COHORT_REQUIRED");
                await studentMembers.ValidateInvitationCapacityAsync(invitation.OrganizationId, invitation.CohortId.Value, ct, invitation.Id);
            }

            // Validate scoped staff/viewer invitations before external IAM provisioning.
            await ValidateInvitedCohortAsync(invitation, ct);
            var provisioned = await identity.EnsureAsync(new EnsureApplicationIdentityRequest(
                invitation.OrganizationId, invitation.Email, invitation.FirstName, invitation.LastName,
                invitation.RequestedRole, password, emailConfirmed, expectedOidcSubject,
                ReactivateRevokedMembership: invitation.ReinvitedAuthGateUserId.HasValue,
                RejectExistingIdentity: rejectExistingIdentity,
                ReactivationOperationId: invitation.ReinvitedAuthGateUserId.HasValue ? invitation.Id.Value : null), ct);

            // AuthGate is the authority for application access. A provisioning response
            // describing inactive application access must never authorize a local membership,
            // even if the identity itself is valid. Do not consume this invitation.
            if (provisioned.UserId == Guid.Empty || !provisioned.AccessActive)
                throw new UnauthorizedAccessException("ACCESS_APPLICATION_MEMBERSHIP_INACTIVE");
            if (invitation.ReinvitedAuthGateUserId.HasValue &&
                (!provisioned.ExistingIdentity || provisioned.UserId != invitation.ReinvitedAuthGateUserId.Value))
                throw new ConflictApplicationException("ACCESS_REINVITATION_REVIEW");

            // AuthGate has already persisted an external access grant. If the product
            // transaction fails later, retain a structured correlation trail for a
            // read-only reconciliation. Never revoke here: Ensure is idempotent and
            // can return an existing, legitimate membership.
            authGateProvisionedUserId = provisioned.UserId;

            // Keep member, learner, enrollment and invitation acceptance in ONE local DB transaction.
            // AuthGate is an external system and cannot participate in that transaction.
            return await unitOfWork.ExecuteInTransactionAsync(async txCt =>
            {
                if (invitation.ReinvitedAuthGateUserId.HasValue)
                    await invitations.AcquireCreationLockAsync(invitation.OrganizationId, invitation.Email, txCt);
                var member = await members.GetByAuthGateUserAsync(invitation.OrganizationId, provisioned.UserId, true, txCt);
                if (invitation.ReinvitedAuthGateUserId.HasValue)
                {
                    if (member is null || !invitation.MatchesReinvitation(member))
                        throw new ConflictApplicationException("ACCESS_REINVITATION_REVIEW");
                    await reinvitationGuard.ValidateAsync(member, txCt);
                    await reinvitationGuard.DeactivateOldCohortGrantsAsync(member, txCt);
                    member.AcceptReinvitation(invitation, provisioned.UserId);
                }
                else if (member is null)
                {
                    member = OrganizationMember.Create(invitation.OrganizationId, provisioned.UserId, invitation.Email, invitation.FirstName, invitation.LastName);
                    await members.AddAsync(member, txCt);
                }
                else
                {
                    // A new invitation explicitly issued by an Access.Manage administrator
                    // is the reinstatement workflow. Never resurrect other organization scopes.
                    member.SynchronizeIdentity(invitation.Email, invitation.FirstName, invitation.LastName, true);
                }

                // SyncRoleProfilesAsync synchronizes *all* role profile tables and deactivates
                // roles absent from its input. Preserve existing active roles when accepting
                // an additional invitation in the same organization.
                var roleCodes = invitation.ReinvitedAuthGateUserId.HasValue
                    ? new[] { invitation.RequestedRole }
                    : (await members.GetRoleCodesAsync(invitation.OrganizationId, provisioned.UserId, txCt))
                        .Append(invitation.RequestedRole)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                if (!OrganizationRoleCompatibilityPolicy.IsAllowed(roleCodes))
                    throw new ConflictApplicationException(OrganizationRoleCompatibilityPolicy.ConflictKey);
                await members.SyncRoleProfilesAsync(member, roleCodes, true, txCt);

                if (string.Equals(invitation.RequestedRole, PedagoraPilotRoleCodes.Student, StringComparison.OrdinalIgnoreCase))
                    await studentMembers.EnsureAsync(invitation.OrganizationId, provisioned.UserId, invitation.Email, invitation.FirstName, invitation.LastName, invitation.CohortId, invitation.Phone, invitation.BirthDate, invitation.EnrolledOn, txCt, invitation.Id);

                if (string.Equals(invitation.RequestedRole, PedagoraPilotRoleCodes.InternshipTutor, StringComparison.OrdinalIgnoreCase))
                {
                    var assignments = await tutorAssignments.GetByInvitationAsync(invitation.OrganizationId, invitation.Id.Value, txCt);
                    if (assignments.Count == 0) throw new ConflictApplicationException("WORKPLACE_TUTOR_ASSIGNMENT_NOT_FOUND");
                    var pendingAssignments = assignments.Where(x => x.Status == PedagoraPilot.Domain.Workplace.WorkplaceTutorAssignmentStatus.Pending).ToArray();
                    if (pendingAssignments.Length == 0) throw new ConflictApplicationException("WORKPLACE_TUTOR_INVITATION_REVOKED");
                    foreach (var assignment in pendingAssignments)
                        assignment.Activate(provisioned.UserId, invitation.Email);
                }
                await EnsureInvitedCohortAssignmentAsync(invitation, member, provisioned.UserId, txCt);
                invitation.Accept(provisioned.UserId);
                await unitOfWork.SaveChangesAsync(txCt);
                return provisioned.UserId;
            }, ct);
        }
        catch (Exception ex)
        {
            if (authGateProvisionedUserId.HasValue)
            {
                logger.LogError(ex,
                    "QA39C_AUTHGATE_PRODUCT_DIVERGENCE: invitation={InvitationId} organization={OrganizationId} authGateUser={AuthGateUserId} role={RequestedRole}; product transaction did not finish. Reconcile before any access change.",
                    invitation.Id.Value, invitation.OrganizationId, authGateProvisionedUserId.Value, invitation.RequestedRole);
            }
            // A rolled-back transaction leaves EF entities tracked as if they had persisted.
            // Detach them before recording retry state, or SaveChanges could commit an enrollment
            // that failed the capacity/invitation transaction.
            db.ChangeTracker.Clear();
            try
            {
                // A disconnected browser must not prevent a bounded attempt to record
                // the failure. Only restore the exact Processing reservation we own.
                using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var persistedInvitation = await invitations.GetByIdAsync(invitation.Id, true, recovery.Token);
                if (persistedInvitation is not null &&
                    QaInvitationRecoveryPolicy.CanRecordRetryableFailure(persistedInvitation, reservationVersion))
                {
                    persistedInvitation.RecordRetryableFailure(ex is ApplicationExceptionBase applicationError
                        ? applicationError.ErrorKey : "ACCESS_INVITATION_ACCEPTANCE_FAILED");
                    await unitOfWork.SaveChangesAsync(recovery.Token);
                }
            }
            catch (Exception recoveryError)
            {
                // Do not guess whether the commit succeeded or overwrite a terminal decision.
                logger.LogWarning("Invitation recovery state requires review: invitation={InvitationId} errorType={ErrorType}",
                    invitation.Id.Value, recoveryError.GetType().Name);
            }
            throw;
        }
    }

}
