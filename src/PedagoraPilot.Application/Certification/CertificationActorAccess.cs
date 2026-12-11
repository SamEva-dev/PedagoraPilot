using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Domain.Certification;
using PedagoraPilot.Contracts.Certification;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Application.Certification;

internal static class CertificationActorAccess
{
    public static bool IsStudent(ICurrentUser current) => current.Roles.Any(role =>
        string.Equals(role, PedagoraPilotRoleCodes.Student, StringComparison.OrdinalIgnoreCase));

    public static bool IsJury(ICurrentUser current) => current.Roles.Any(role =>
        string.Equals(role, PedagoraPilotRoleCodes.Jury, StringComparison.OrdinalIgnoreCase));

    // A contextual jury permission may survive a role-name projection (e.g. multi-role tokens).
    // Either signal must trigger jury assignment and access-window checks.
    public static bool HasJuryCapability(ICurrentUser current) =>
        IsJury(current) || current.HasPermission(PedagoraPilotPermissionCodes.Jury.Evaluate);

    // The trainee may see the dossier before publication, but not the confidential
    // jury grid, comments or decision. Keep the existing eligibility/status data.
    public static CertificationCandidateDto ApplyStudentResultVisibility(
        CertificationCandidateDto candidate, CertificationExamSessionStatus sessionStatus)
    {
        if (sessionStatus == CertificationExamSessionStatus.Published &&
            candidate.Status == nameof(CertificationCandidateStatus.Published)) return candidate;
        return candidate with
        {
            Decision = nameof(CertificationDecision.Pending),
            DecisionComment = null,
            DecisionAtUtc = null,
            Assessments = Array.Empty<CertificationAssessmentDto>()
        };
    }

    public static bool IsWithinJuryWindow(CertificationExamSession session, DateTimeOffset nowUtc, JuryAccessWindowPolicy policy)
        => policy.Allows(session, nowUtc);

    // Role projection is tenant-local and GetRoleCodesAsync excludes inactive members.
    public static async Task<bool> HasActiveJuryRoleAsync(
        IOrganizationMemberRepository members, Guid organizationId, Guid userId, CancellationToken ct)
    {
        var roles = await members.GetRoleCodesAsync(organizationId, userId, ct);
        return roles.Any(role => string.Equals(role, PedagoraPilotRoleCodes.Jury, StringComparison.OrdinalIgnoreCase));
    }

    // Never attribute an evaluation to a display name supplied in an HTTP body.
    public static async Task<string> ResolveAssessmentAuthorAsync(
        CertificationExamSession session, IOrganizationMemberRepository members,
        ICurrentUser current, CancellationToken ct)
    {
        if (!current.UserId.HasValue)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        var member = await members.GetByAuthGateUserAsync(session.OrganizationId, current.UserId.Value, false, ct);
        var name = member is { IsActive: true } ? member.DisplayName
            : current.IsPlatformAdministrator && current.HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)
                ? current.DisplayName : null;
        if (string.IsNullOrWhiteSpace(name) || name.Length > 240)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        return name;
    }

    public static async Task EnsureJuryAssignmentIfRequiredAsync(
        CertificationExamSession session,
        IJuryAssignmentRepository juries,
        IOrganizationMemberRepository members,
        ICurrentUser current,
        JuryAccessWindowPolicy policy,
        CancellationToken ct,
        bool requireJuryAuthorization = false)
    {
        // Privileges are additive. A user who is also an organization administrator/direction
        // can use their certification management rights without being constrained by the jury role.
        if (current.HasPermission(PedagoraPilotPermissionCodes.Certification.Manage)
            || (!requireJuryAuthorization && !HasJuryCapability(current)))
            return;

        if (!IsWithinJuryWindow(session, DateTimeOffset.UtcNow, policy))
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);

        if (!current.UserId.HasValue || !await HasActiveJuryRoleAsync(members, session.OrganizationId, current.UserId.Value, ct))
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);

        var assigned = await juries.Query(false).AnyAsync(x =>
            x.OrganizationId == session.OrganizationId
            && x.ExamSessionId == session.Id
            && x.AuthGateUserId == current.UserId.Value, ct);

        if (!assigned)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
    }
}
