using PedagoraPilot.Security.Contracts;
using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Learning;
using PedagoraPilot.Domain.Organizations;
using PedagoraPilot.Domain.Training;

namespace PedagoraPilot.Application.Access.Assignments;

/// <summary>Read-only projection of product-owned, current cohort assignments.</summary>
public sealed class BusinessCohortScopeReader(
    IOrganizationMemberRepository members,
    ILearnerProfileRepository profiles,
    IEnrollmentRepository enrollments,
    ICohortTrainerAssignmentRepository trainerAssignments,
    ICohortRepository cohorts,
    IProgramOfferingRepository offerings,
    ITrainingSiteRepository sites,
    ITrainingProgramRepository programs,
    ICohortViewerAssignmentRepository viewerAssignments)
{
    /// <summary>Active site responsibilities are independent of cohort assignments.
    /// A site director may manage several sites, but never inherits the whole tenant.</summary>
    public async Task<Guid[]> ReadManagedSiteIdsAsync(Guid organizationId, Guid subject, CancellationToken ct)
    {
        if (organizationId == Guid.Empty || subject == Guid.Empty) return [];
        var member = await members.GetByAuthGateUserAsync(organizationId, subject, false, ct);
        if (member is null || !member.IsActive || member.OrganizationId != organizationId ||
            member.AuthGateUserId != subject || member.PendingRoleChangeTo is not null ||
            member.AccessLifecycleState is not (null or "Active")) return [];
        var roles = (await members.GetRoleCodesAsync(organizationId, subject, ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (roles.Count != 1 || !roles.Contains(PedagoraPilotRoleCodes.SiteDirection)) return [];

        return await sites.Query(false)
            .Where(x => x.OrganizationId == organizationId && x.ManagerAuthGateUserId == subject &&
                (x.Status == TrainingSiteStatus.Active || x.Status == TrainingSiteStatus.Attention))
            .Select(x => x.Id).Distinct().ToArrayAsync(ct);
    }

    public async Task<ContextualScopeAssignment[]> ReadAsync(Guid organizationId, Guid subject,
        bool isStudent, CancellationToken ct, bool isViewer = false)
    {
        if (organizationId == Guid.Empty || subject == Guid.Empty) return [];
        var member = await members.GetByAuthGateUserAsync(organizationId, subject, false, ct);
        if (member is null || !member.IsActive || member.OrganizationId != organizationId ||
            member.AuthGateUserId != subject) return [];

        IQueryable<CohortId> assignedCohorts;
        if (isViewer)
        {
            var roles = await members.GetRoleCodesAsync(organizationId, subject, ct);
            if (member.PendingRoleChangeTo is not null || member.AccessLifecycleState is not (null or "Active") ||
                (roles.Count != 1 || !roles.Contains(PedagoraPilotRoleCodes.ReadOnly, StringComparer.OrdinalIgnoreCase))) return [];
            assignedCohorts = viewerAssignments.Query(false)
                .Where(x => x.OrganizationId == organizationId && x.AuthGateUserId == subject &&
                    x.MemberId == member.Id && x.IsActive)
                .Select(x => x.CohortId);
        }
        else if (isStudent)
        {
            // No email fallback for authorization. Ambiguous profile links fail closed.
            var linked = await profiles.Query(false)
                .Where(x => x.AuthGateUserId == subject).Take(2).ToListAsync(ct);
            if (linked.Count != 1 || linked[0].Status != LearnerProfileStatus.Active) return [];
            var learnerId = linked[0].Id;
            assignedCohorts = enrollments.Query(false)
                .Where(x => x.OrganizationId == organizationId && x.LearnerProfileId == learnerId &&
                    x.Status == EnrollmentStatus.Active)
                .Select(x => x.CohortId);
        }
        else
        {
            var memberId = member.Id;
            assignedCohorts = trainerAssignments.Query(false)
                .Where(x => x.OrganizationId == organizationId && x.AuthGateUserId == subject &&
                    x.MemberId == memberId && x.IsActive)
                .Select(x => x.CohortId);
        }

        // Join on mapped IDs, not their .Value members, to keep EF/Npgsql translation
        // on the server. Validate the entire cohort -> offering -> site/program chain.
        var rows = await (from cohort in cohorts.Query(false)
                          join assigned in assignedCohorts on cohort.Id equals assigned
                          join offering in offerings.Query(false) on cohort.ProgramOfferingId equals offering.Id
                          join site in sites.Query(false) on cohort.SiteId equals site.Id
                          join program in programs.Query(false) on offering.ProgramId equals program.Id
                          where cohort.OrganizationId == organizationId && cohort.Status != CohortStatus.Cancelled &&
                              site.OrganizationId == organizationId &&
                              (site.Status == TrainingSiteStatus.Active || site.Status == TrainingSiteStatus.Attention) &&
                              offering.SiteId == cohort.SiteId && offering.IsActive &&
                              (program.OrganizationId == null || program.OrganizationId == organizationId)
                          select new { CohortId = cohort.Id, SiteId = site.Id, ProgramId = program.Id })
            .Distinct().ToListAsync(ct);

        return rows.Select(x => new ContextualScopeAssignment(ContextualScopeLevel.Cohort,
            x.SiteId, x.ProgramId, x.CohortId.Value)).ToArray();
    }
}
