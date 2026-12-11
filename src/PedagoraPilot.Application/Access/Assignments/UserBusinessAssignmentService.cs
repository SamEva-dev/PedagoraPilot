using PedagoraPilot.Security.Contracts;
using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Access.Members;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Training;
using PedagoraPilot.Domain.Organizations;

namespace PedagoraPilot.Application.Access.Assignments;

public sealed record UserBusinessAssignmentDto(
    Guid Id,
    Guid UserId,
    string Role,
    string Scope,
    Guid OrganizationId,
    Guid SiteId,
    Guid ProgramId,
    Guid CohortId,
    bool Active,
    bool IsPedagogicalManager,
    string? WarningKey = null);

public interface IUserBusinessAssignmentService
{
    Task<IReadOnlyDictionary<Guid, IReadOnlyCollection<UserBusinessAssignmentDto>>> ListForOrganizationAsync(Guid organizationId, CancellationToken ct = default);
    Task<UserBusinessAssignmentDto> AddAsync(Guid organizationId, Guid authGateUserId, Guid cohortId, string role, bool makePedagogicalManager, CancellationToken ct = default);
    Task RemoveAsync(Guid organizationId, Guid authGateUserId, Guid assignmentId, CancellationToken ct = default);
}

public sealed class UserBusinessAssignmentService(
    IOrganizationMemberRepository members,
    IStudentMemberProvisioner studentProvisioner,
    ILearnerProfileRepository learnerProfiles,
    IEnrollmentRepository enrollments,
    ICohortRepository cohorts,
    IProgramOfferingRepository offerings,
    ICohortTrainerAssignmentRepository trainerAssignments,
    ICohortViewerAssignmentRepository viewerAssignments,
    ITrainingSiteRepository sites,
    ITrainingProgramRepository programs,
    IUnitOfWork unitOfWork,
    ICurrentUser current) : IUserBusinessAssignmentService
{
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyCollection<UserBusinessAssignmentDto>>> ListForOrganizationAsync(Guid organizationId, CancellationToken ct = default)
    {
        EnsureCurrentOrganization(organizationId);
        var cohortRows = await cohorts.Query(false)
            .Where(x => x.OrganizationId == organizationId)
            .ToListAsync(ct);
        if (cohortRows.Count == 0)
            return new Dictionary<Guid, IReadOnlyCollection<UserBusinessAssignmentDto>>();

        var activeStudentIds = (await members.GetStudentDirectoryAsync(organizationId, ct))
            .Select(x => x.AuthGateUserId).ToHashSet();
        var activeTrainerIds = (await members.GetTrainerDirectoryAsync(organizationId, ct))
            .Select(x => x.AuthGateUserId).ToHashSet();

        var cohortIds = cohortRows.Select(x => x.Id).ToArray();
        var offeringIds = cohortRows.Select(x => x.ProgramOfferingId).Distinct().ToArray();
        var offeringRows = await offerings.Query(false)
            .Where(x => offeringIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, ct);
        var cohortById = cohortRows.ToDictionary(x => x.Id);

        var result = new Dictionary<Guid, List<UserBusinessAssignmentDto>>();

        var learnerRows = await learnerProfiles.Query(false)
            .Where(x => x.AuthGateUserId.HasValue)
            .ToListAsync(ct);
        var learnerById = learnerRows.ToDictionary(x => x.Id);
        var enrollmentRows = await enrollments.Query(false)
            .Where(x => x.OrganizationId == organizationId
                && cohortIds.Contains(x.CohortId)
                && (x.Status == EnrollmentStatus.Pending || x.Status == EnrollmentStatus.Active || x.Status == EnrollmentStatus.Suspended))
            .ToListAsync(ct);

        foreach (var enrollment in enrollmentRows)
        {
            if (!learnerById.TryGetValue(enrollment.LearnerProfileId, out var learner) || !learner.AuthGateUserId.HasValue
                || !activeStudentIds.Contains(learner.AuthGateUserId.Value))
                continue;
            if (!cohortById.TryGetValue(enrollment.CohortId, out var cohort) || !offeringRows.TryGetValue(cohort.ProgramOfferingId, out var offering))
                continue;

            if (!current.CanViewCohort(cohort.SiteId, offering.ProgramId, cohort.Id.Value)) continue;
            Add(result, learner.AuthGateUserId.Value, new UserBusinessAssignmentDto(
                enrollment.Id.Value,
                learner.AuthGateUserId.Value,
                "student",
                "cohort",
                organizationId,
                cohort.SiteId,
                offering.ProgramId,
                cohort.Id.Value,
                true,
                false));
        }

        var trainerRows = await trainerAssignments.Query(false)
            .Where(x => x.OrganizationId == organizationId && x.IsActive && cohortIds.Contains(x.CohortId))
            .ToListAsync(ct);
        foreach (var assignment in trainerRows)
        {
            if (!activeTrainerIds.Contains(assignment.AuthGateUserId))
                continue;
            if (!cohortById.TryGetValue(assignment.CohortId, out var cohort) || !offeringRows.TryGetValue(cohort.ProgramOfferingId, out var offering))
                continue;
            if (!current.CanViewCohort(cohort.SiteId, offering.ProgramId, cohort.Id.Value)) continue;
            var isManager = cohort.PedagogicalManagerAuthGateUserId == assignment.AuthGateUserId;
            Add(result, assignment.AuthGateUserId, new UserBusinessAssignmentDto(
                assignment.Id.Value,
                assignment.AuthGateUserId,
                "trainer",
                "cohort",
                organizationId,
                cohort.SiteId,
                offering.ProgramId,
                cohort.Id.Value,
                true,
                isManager));
        }

        var viewerRows = await viewerAssignments.Query(false)
            .Where(x => x.OrganizationId == organizationId && x.IsActive && cohortIds.Contains(x.CohortId))
            .ToListAsync(ct);
        foreach (var group in viewerRows.GroupBy(x => x.AuthGateUserId))
        {
            var viewer = await members.GetByAuthGateUserAsync(organizationId, group.Key, false, ct);
            if (viewer is null || !viewer.IsActive || viewer.PendingRoleChangeTo is not null ||
                viewer.AccessLifecycleState is not (null or "Active")) continue;
            var roles = await members.GetRoleCodesAsync(organizationId, group.Key, ct);
            if (roles.Count != 1 || !roles.Contains(PedagoraPilotRoleCodes.ReadOnly, StringComparer.OrdinalIgnoreCase)) continue;
            foreach (var row in group)
            {
                if (row.MemberId != viewer.Id || !cohortById.TryGetValue(row.CohortId, out var cohort) ||
                    !offeringRows.TryGetValue(cohort.ProgramOfferingId, out var offering) ||
                    !current.CanViewCohort(cohort.SiteId, offering.ProgramId, cohort.Id.Value)) continue;
                Add(result, group.Key, new UserBusinessAssignmentDto(row.Id.Value, group.Key, "read_only", "cohort",
                    organizationId, cohort.SiteId, offering.ProgramId, cohort.Id.Value, true, false));
            }
        }

        return result.ToDictionary(x => x.Key, x => (IReadOnlyCollection<UserBusinessAssignmentDto>)x.Value.OrderBy(y => y.CohortId).ToArray());
    }

    public async Task<UserBusinessAssignmentDto> AddAsync(Guid organizationId, Guid authGateUserId, Guid cohortId, string role, bool makePedagogicalManager, CancellationToken ct = default)
    {
        EnsureCurrentOrganization(organizationId);
        var member = await members.GetByAuthGateUserAsync(organizationId, authGateUserId, true, ct)
            ?? throw new NotFoundApplicationException("MEMBER_NOT_FOUND");
        if (!member.IsActive)
            throw new ConflictApplicationException("MEMBER_INACTIVE");
        if (member.PendingRoleChangeTo is not null || member.AccessLifecycleState is not (null or "Active"))
            throw new ConflictApplicationException("ACCESS_LIFECYCLE_PENDING");

        var cohort = await cohorts.GetByIdAsync(new CohortId(cohortId), true, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.CohortNotFound);
        if (cohort.OrganizationId != organizationId)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        if (cohort.Status is CohortStatus.Completed or CohortStatus.Cancelled)
            throw new ConflictApplicationException(ErrorKeys.CohortClosed);

        var offering = await offerings.GetByIdAsync(cohort.ProgramOfferingId, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.ProgramOfferingNotFound);
        if (!offering.IsActive || offering.SiteId != cohort.SiteId)
            throw new ConflictApplicationException("ACCESS_INVITATION_SCOPE_INVALID");
        ContextualScope.EnsureCanManageCohort(current, cohort.SiteId, offering.ProgramId, cohort.Id.Value);
        var actualRoles = await members.GetRoleCodesAsync(organizationId, authGateUserId, ct);
        var normalizedRole = NormalizeRole(role);

        if (normalizedRole == "student")
        {
            if (!actualRoles.Any(x => x.EndsWith(".Student", StringComparison.OrdinalIgnoreCase)))
                throw new ConflictApplicationException("ASSIGNMENT_ROLE_MISMATCH");

            return await unitOfWork.ExecuteInTransactionAsync(async txCt =>
            {
                var learnerId = await studentProvisioner.EnsureAsync(
                    organizationId, authGateUserId, member.Email, member.FirstName, member.LastName,
                    cohort.Id.Value, enrolledOn: cohort.StartDate, ct: txCt);
                await unitOfWork.SaveChangesAsync(txCt);
                var enrollment = await enrollments.GetByLearnerAndCohortAsync(learnerId, cohort.Id, false, txCt)
                    ?? throw new NotFoundApplicationException(ErrorKeys.EnrollmentNotFound);
                return new UserBusinessAssignmentDto(
                    enrollment.Id.Value, authGateUserId, "student", "cohort", organizationId,
                    cohort.SiteId, offering.ProgramId, cohort.Id.Value, true, false);
            }, ct);
        }

        if (normalizedRole == "read_only")
        {
            if (makePedagogicalManager || actualRoles.Count != 1 || !actualRoles.Contains(PedagoraPilotRoleCodes.ReadOnly, StringComparer.OrdinalIgnoreCase))
                throw new ConflictApplicationException("ASSIGNMENT_ROLE_MISMATCH");
            return await unitOfWork.ExecuteInTransactionAsync(async txCt =>
            {
                // Serialize duplicate additions using the existing cohort lock; the unique index is a second guard.
                await cohorts.LockForEnrollmentCapacityAsync(cohort.Id, txCt);
                var liveCohort = await cohorts.GetByIdAsync(cohort.Id, false, txCt)
                    ?? throw new NotFoundApplicationException(ErrorKeys.CohortNotFound);
                if (liveCohort.OrganizationId != organizationId) throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
                if (liveCohort.Status is CohortStatus.Completed or CohortStatus.Cancelled)
                    throw new ConflictApplicationException(ErrorKeys.CohortClosed);
                var liveOffering = await offerings.GetByIdAsync(liveCohort.ProgramOfferingId, false, txCt)
                    ?? throw new NotFoundApplicationException(ErrorKeys.ProgramOfferingNotFound);
                var liveSite = await sites.GetByIdAsync(liveCohort.SiteId, false, txCt);
                var liveProgram = await programs.GetByIdAsync(liveOffering.ProgramId, false, txCt);
                if (!liveOffering.IsActive || liveOffering.SiteId != liveCohort.SiteId ||
                    liveSite is null || liveSite.OrganizationId != organizationId ||
                    liveSite.Status is not (TrainingSiteStatus.Active or TrainingSiteStatus.Attention) ||
                    liveProgram is null || (liveProgram.OrganizationId.HasValue && liveProgram.OrganizationId.Value != organizationId))
                    throw new ConflictApplicationException("ACCESS_INVITATION_SCOPE_INVALID");
                ContextualScope.EnsureCanManageCohort(current, liveCohort.SiteId, liveOffering.ProgramId, liveCohort.Id.Value);
                var liveMember = await members.GetByAuthGateUserAsync(organizationId, authGateUserId, false, txCt);
                var liveRoles = await members.GetRoleCodesAsync(organizationId, authGateUserId, txCt);
                if (liveMember is null || liveMember.Id != member.Id || !liveMember.IsActive ||
                    liveMember.PendingRoleChangeTo is not null || liveMember.AccessLifecycleState is not (null or "Active") ||
                    liveRoles.Count != 1 || !liveRoles.Contains(PedagoraPilotRoleCodes.ReadOnly, StringComparer.OrdinalIgnoreCase))
                    throw new ConflictApplicationException("ASSIGNMENT_ROLE_MISMATCH");
                var viewerAssignment = await viewerAssignments.GetByUserAndCohortAsync(organizationId, authGateUserId, cohort.Id, true, txCt);
                if (viewerAssignment is null)
                {
                    viewerAssignment = CohortViewerAssignment.Create(organizationId, cohort.Id, member.Id, authGateUserId);
                    await viewerAssignments.AddAsync(viewerAssignment, txCt);
                }
                else
                {
                    if (viewerAssignment.MemberId != member.Id) throw new ConflictApplicationException("ASSIGNMENT_ROLE_MISMATCH");
                    viewerAssignment.Activate();
                }
                await unitOfWork.SaveChangesAsync(txCt);
                return new UserBusinessAssignmentDto(viewerAssignment.Id.Value, authGateUserId, "read_only", "cohort",
                    organizationId, liveCohort.SiteId, liveOffering.ProgramId, liveCohort.Id.Value, true, false);
            }, ct);
        }

        if (normalizedRole != "trainer" && normalizedRole != "pedagogical_manager")
            throw new ConflictApplicationException("ASSIGNMENT_ROLE_NOT_SUPPORTED");
        if (!actualRoles.Any(x => x.EndsWith(".Trainer", StringComparison.OrdinalIgnoreCase) || x.EndsWith(".PedagogicalManager", StringComparison.OrdinalIgnoreCase)))
            throw new ConflictApplicationException("ASSIGNMENT_ROLE_MISMATCH");

        // A management assignment must fail before creating or activating a trainer assignment.
        // It cannot silently succeed with a warning when another manager holds the cohort.
        if (makePedagogicalManager && cohort.PedagogicalManagerAuthGateUserId.HasValue
            && cohort.PedagogicalManagerAuthGateUserId.Value != authGateUserId)
            throw new ConflictApplicationException("COHORT_PEDAGOGICAL_MANAGER_ALREADY_ASSIGNED");

        var assignment = await trainerAssignments.GetByUserAndCohortAsync(organizationId, authGateUserId, cohort.Id, true, ct);
        if (assignment is null)
        {
            assignment = CohortTrainerAssignment.Create(organizationId, cohort.Id, member.Id, authGateUserId);
            await trainerAssignments.AddAsync(assignment, ct);
        }
        else
        {
            assignment.Activate();
        }

        string? warningKey = null;
        if (makePedagogicalManager && !cohort.TryAssignPedagogicalManager(authGateUserId, member.DisplayName))
            throw new ConflictApplicationException("COHORT_PEDAGOGICAL_MANAGER_ALREADY_ASSIGNED");

        await unitOfWork.SaveChangesAsync(ct);
        return new UserBusinessAssignmentDto(
            assignment.Id.Value, authGateUserId, "trainer", "cohort", organizationId,
            cohort.SiteId, offering.ProgramId, cohort.Id.Value, true,
            cohort.PedagogicalManagerAuthGateUserId == authGateUserId,
            warningKey);
    }

    public async Task RemoveAsync(Guid organizationId, Guid authGateUserId, Guid assignmentId, CancellationToken ct = default)
    {
        EnsureCurrentOrganization(organizationId);
        var member = await members.GetByAuthGateUserAsync(organizationId, authGateUserId, false, ct)
            ?? throw new NotFoundApplicationException("MEMBER_NOT_FOUND");
        if (member.PendingRoleChangeTo is not null || member.AccessLifecycleState is not (null or "Active" or "Suspended"))
            throw new ConflictApplicationException("ACCESS_LIFECYCLE_PENDING");
        var viewerAssignment = await viewerAssignments.GetByIdAsync(new CohortViewerAssignmentId(assignmentId), true, ct);
        if (viewerAssignment is not null)
        {
            if (viewerAssignment.OrganizationId != organizationId || viewerAssignment.AuthGateUserId != authGateUserId ||
                viewerAssignment.MemberId != member.Id) throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
            var viewerCohort = await cohorts.GetByIdAsync(viewerAssignment.CohortId, false, ct)
                ?? throw new NotFoundApplicationException(ErrorKeys.CohortNotFound);
            if (viewerCohort.OrganizationId != organizationId) throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
            await ContextualScope.EnsureCanManageCohortAsync(current, viewerCohort, offerings, ct);
            viewerAssignment.Deactivate();
            await unitOfWork.SaveChangesAsync(ct);
            return;
        }
        var trainerAssignment = await trainerAssignments.GetByIdAsync(new CohortTrainerAssignmentId(assignmentId), true, ct);
        if (trainerAssignment is not null)
        {
            if (trainerAssignment.OrganizationId != organizationId || trainerAssignment.AuthGateUserId != authGateUserId)
                throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
            var cohort = await cohorts.GetByIdAsync(trainerAssignment.CohortId, false, ct)
                ?? throw new NotFoundApplicationException(ErrorKeys.CohortNotFound);
            if (cohort.OrganizationId != organizationId)
                throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
            await ContextualScope.EnsureCanManageCohortAsync(current, cohort, offerings, ct);
            if (cohort.PedagogicalManagerAuthGateUserId == authGateUserId)
                throw new ConflictApplicationException("TRAINER_ASSIGNMENT_IS_PEDAGOGICAL_MANAGER");
            trainerAssignment.Deactivate();
            await unitOfWork.SaveChangesAsync(ct);
            return;
        }

        var enrollment = await enrollments.GetByIdAsync(new EnrollmentId(assignmentId), true, ct)
            ?? throw new NotFoundApplicationException("ASSIGNMENT_NOT_FOUND");
        if (enrollment.OrganizationId != organizationId)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        var learner = await learnerProfiles.GetByIdAsync(enrollment.LearnerProfileId, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.LearnerNotFound);
        if (learner.AuthGateUserId != authGateUserId)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        var enrollmentCohort = await cohorts.GetByIdAsync(enrollment.CohortId, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.CohortNotFound);
        if (enrollmentCohort.OrganizationId != organizationId)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
        await ContextualScope.EnsureCanManageCohortAsync(current, enrollmentCohort, offerings, ct);
        if (enrollment.Status == EnrollmentStatus.Completed)
            throw new ConflictApplicationException("COMPLETED_ENROLLMENT_ASSIGNMENT_LOCKED");

        enrollment.ChangeStatus(EnrollmentStatus.Withdrawn, DateOnly.FromDateTime(DateTime.UtcNow));
        await unitOfWork.SaveChangesAsync(ct);
    }

    private void EnsureCurrentOrganization(Guid organizationId)
    {
        if (!current.IsAuthenticated || organizationId == Guid.Empty || current.OrganizationId != organizationId)
            throw new ForbiddenApplicationException(ErrorKeys.Forbidden);
    }

    private static void Add(Dictionary<Guid, List<UserBusinessAssignmentDto>> result, Guid userId, UserBusinessAssignmentDto value)
    {
        if (!result.TryGetValue(userId, out var items)) result[userId] = items = [];
        items.Add(value);
    }

    private static string NormalizeRole(string? value)
    {
        var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        return normalized switch
        {
            "stagiaire" => "student",
            "viewer" or "readonly" or "pedagorapilot.readonly" => "read_only",
            "formateur" => "trainer",
            "pedagorapilot.student" => "student",
            "pedagorapilot.trainer" => "trainer",
            "pedagorapilot.pedagogicalmanager" => "pedagogical_manager",
            _ => normalized
        };
    }
}
