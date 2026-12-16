using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Training;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Application.Access.Invitations;

/// <summary>
/// One FIFO for account invitations and existing-member assignments. Callers must
/// hold ICohortRepository.LockForEnrollmentCapacityAsync in their UnitOfWork transaction.
/// Saving each allocation inside that transaction makes later seat counts accurate;
/// the outbox is committed atomically, never dispatched from this service.
/// </summary>
public sealed class CohortCapacityQueue(
    IAccessInvitationRepository invitations,
    IEnrollmentRepository enrollments,
    IOrganizationMemberRepository members,
    ILearnerProfileRepository learners,
    IProgramOfferingRepository offerings,
    IUnitOfWork unitOfWork)
{
    public async Task<int> OccupiedAndReservedAsync(Cohort cohort, CancellationToken ct, AccessInvitationId? exceptInvitationId = null)
        => await enrollments.CountSeatOccupyingByCohortAsync(cohort.Id, ct)
           + await invitations.CountReservedStudentSeatsAsync(cohort.OrganizationId, cohort.Id.Value, ct, exceptInvitationId);

    public async Task<int> DrainLockedAsync(Cohort cohort, CancellationToken ct, Action<AccessInvitation, string>? activated = null)
    {
        if (cohort.Status is CohortStatus.Completed or CohortStatus.Cancelled) return 0;
        var offering = await offerings.GetByIdAsync(cohort.ProgramOfferingId, false, ct);
        if (offering is null || !offering.IsActive || offering.SiteId != cohort.SiteId) return 0;
        var available = Math.Max(0, cohort.Capacity - await OccupiedAndReservedAsync(cohort, ct));
        if (available == 0) return 0;

        var queued = await invitations.Query(true).Where(x => x.OrganizationId == cohort.OrganizationId &&
            x.CohortId == cohort.Id.Value && x.Status == AccessInvitationStatus.WaitingForCapacity &&
            x.RequestedRole == PedagoraPilotRoleCodes.Student).ToListAsync(ct);
        foreach (var request in queued.OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id.Value))
        {
            if (available == 0) break;
            if (request.SiteId != cohort.SiteId || request.ProgramId != offering.ProgramId)
                continue; // Never dispatch an inconsistent scope.
            if (request.AssignmentAuthGateUserId is Guid userId)
            {
                var member = await members.GetByAuthGateUserAsync(cohort.OrganizationId, userId, false, ct);
                if (member is null || !member.IsActive || member.PendingRoleChangeTo is not null ||
                    member.AccessLifecycleState is not (null or "Active")) continue;
                var roles = await members.GetRoleCodesAsync(cohort.OrganizationId, userId, ct);
                if (!roles.Contains(PedagoraPilotRoleCodes.Student, StringComparer.OrdinalIgnoreCase)) continue;
                var profiles = await learners.Query(false).Where(x => x.AuthGateUserId == userId).Take(2).ToListAsync(ct);
                if (profiles.Count != 1) continue; // Ambiguous/missing identity requires manual review.
                var learner = profiles[0];
                var existing = await enrollments.GetByLearnerAndCohortAsync(learner.Id, cohort.Id, true, ct);
                if (existing is not null && existing.Status is (EnrollmentStatus.Completed or EnrollmentStatus.Withdrawn or EnrollmentStatus.Cancelled))
                    continue; // Never resurrect a closed enrollment.
                if (existing is null)
                {
                    await enrollments.AddAsync(Enrollment.Create(cohort.OrganizationId, learner.Id, cohort.Id,
                        request.EnrolledOn ?? cohort.StartDate), ct);
                    available--;
                }
                else if (existing.Status == EnrollmentStatus.Pending)
                {
                    existing.ChangeStatus(EnrollmentStatus.Active);
                    available--;
                }
                // An existing Active/Suspended enrollment already occupies its place.
                request.CompleteCapacityAssignment(userId);
            }
            else
            {
                // Recheck local membership before inviting; stale/revoked generations
                // remain visible for manual cancellation instead of sending a bad link.
                var matching = await members.Query(false).Where(x => x.OrganizationId == cohort.OrganizationId &&
                    x.Email.ToLower() == request.Email).Take(2).ToListAsync(ct);
                if (matching.Count > 1) continue;
                var previous = matching.SingleOrDefault();
                if (request.ReinvitedAuthGateUserId.HasValue ? previous is null || !request.MatchesReinvitation(previous) : previous is not null)
                    continue;
                var token = request.ActivateForCapacity();
                activated?.Invoke(request, token);
                available--;
            }
            await unitOfWork.SaveChangesAsync(ct);
        }
        return available;
    }
}
