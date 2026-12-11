using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Application.Access.Invitations;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Certification;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Domain.Training;
using PedagoraPilot.Domain.Training.Delivery;
using PedagoraPilot.Domain.Workplace;
using PedagoraPilot.Infrastructure.Persistence;

namespace PedagoraPilot.Infrastructure.Access;

/// <summary>Checks live business dependencies in the invitation tenant; never deletes training history.</summary>
public sealed class ReinvitationBusinessGuard(PedagoraPilotDbContext db) : IReinvitationBusinessGuard
{
    public async Task ValidateAsync(OrganizationMember member, CancellationToken ct)
    {
        var org = member.OrganizationId;
        var user = member.AuthGateUserId;
        var userKey = user.ToString("D");
        var openCohorts = db.Cohorts.AsNoTracking().Where(x => x.OrganizationId == org &&
            x.Status != CohortStatus.Completed && x.Status != CohortStatus.Cancelled);
        var openCohortIds = openCohorts.Select(x => x.Id);
        var openExamIds = db.CertificationExamSessions.AsNoTracking().Where(x => x.OrganizationId == org &&
            x.Status != CertificationExamSessionStatus.Completed && x.Status != CertificationExamSessionStatus.Published &&
            x.Status != CertificationExamSessionStatus.Cancelled).Select(x => x.Id);
        var learnerIds = db.LearnerProfiles.AsNoTracking().Where(x => x.AuthGateUserId == user).Select(x => x.Id);
        if (await db.Organizations.AsNoTracking().AnyAsync(x => x.Id == org && x.OwnerUserId == user, ct) ||
            await db.TrainingPrograms.AsNoTracking().AnyAsync(x => x.OrganizationId == org && x.ResponsibleTrainerAuthGateUserId == user && x.Status != ProgramStatus.Inactive, ct) ||
            await openCohorts.AnyAsync(x => x.PedagogicalManagerAuthGateUserId == user, ct) ||
            await db.CohortTrainerAssignments.AsNoTracking().AnyAsync(x => x.OrganizationId == org && x.AuthGateUserId == user && x.IsActive && openCohortIds.Contains(x.CohortId), ct) ||
            await db.TrainingSessions.AsNoTracking().AnyAsync(x => x.OrganizationId == org && x.TrainerAuthGateUserId != null && x.TrainerAuthGateUserId.ToLower() == userKey &&
                (x.Status == TrainingSessionStatus.Planned || x.Status == TrainingSessionStatus.InProgress), ct) ||
            await db.JuryAssignments.AsNoTracking().AnyAsync(x => x.OrganizationId == org && x.AuthGateUserId == user && openExamIds.Contains(x.ExamSessionId), ct) ||
            await db.Enrollments.AsNoTracking().AnyAsync(x => x.OrganizationId == org && learnerIds.Contains(x.LearnerProfileId) &&
                (x.Status == EnrollmentStatus.Pending || x.Status == EnrollmentStatus.Active || x.Status == EnrollmentStatus.Suspended), ct) ||
            await db.TrainingSites.AsNoTracking().AnyAsync(x => x.OrganizationId == org && x.ManagerAuthGateUserId == user && x.Status != TrainingSiteStatus.Archived, ct) ||
            await db.WorkplaceTutorAssignments.AsNoTracking().AnyAsync(x => x.OrganizationId == org && x.AuthGateUserId == user && x.Status == WorkplaceTutorAssignmentStatus.Active, ct))
            throw new ConflictApplicationException("ACCESS_LIFECYCLE_DEPENDENCIES");
    }

    public async Task DeactivateOldCohortGrantsAsync(OrganizationMember member, CancellationToken ct)
    {
        var trainers = await db.CohortTrainerAssignments.Where(x => x.OrganizationId == member.OrganizationId &&
            x.MemberId == member.Id && x.AuthGateUserId == member.AuthGateUserId && x.IsActive).ToListAsync(ct);
        foreach (var assignment in trainers) assignment.Deactivate();
        var viewers = await db.CohortViewerAssignments.Where(x => x.OrganizationId == member.OrganizationId &&
            x.MemberId == member.Id && x.AuthGateUserId == member.AuthGateUserId && x.IsActive).ToListAsync(ct);
        foreach (var assignment in viewers) assignment.Deactivate();
    }
}
