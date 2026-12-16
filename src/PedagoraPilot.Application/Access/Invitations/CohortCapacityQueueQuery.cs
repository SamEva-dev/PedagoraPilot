using DomainRelay.Abstractions;
using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Messaging;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Abstractions.Security;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Application.Access.Invitations;

public sealed record CohortCapacityQueueEntry(Guid Id, string FirstName, string LastName,
    string Status, DateTime CreatedAtUtc, bool ExistingMember);
public sealed record CohortCapacityQueueSnapshot(int Capacity, int OccupiedSeats, int ReservedSeats,
    int WaitingCount, bool CanViewCandidates, bool CanCancel, IReadOnlyCollection<CohortCapacityQueueEntry> Waiting);
public sealed record GetCohortCapacityQueueQuery(CohortId CohortId) : IQuery<CohortCapacityQueueSnapshot>;

public sealed class GetCohortCapacityQueueQueryHandler(ICurrentUser current, ICohortRepository cohorts,
    IProgramOfferingRepository offerings, IEnrollmentRepository enrollments, IAccessInvitationRepository invitations)
    : IRequestHandler<GetCohortCapacityQueueQuery, CohortCapacityQueueSnapshot>
{
    public async Task<CohortCapacityQueueSnapshot> Handle(GetCohortCapacityQueueQuery request, CancellationToken ct)
    {
        var organizationId = current.OrganizationId ?? throw new ForbiddenApplicationException("AUTH_FORBIDDEN");
        var cohort = await cohorts.GetByIdAsync(request.CohortId, false, ct)
            ?? throw new NotFoundApplicationException(ErrorKeys.CohortNotFound);
        if (cohort.OrganizationId != organizationId) throw new ForbiddenApplicationException("AUTH_FORBIDDEN");
        var programId = await ContextualScope.EnsureCanViewCohortAsync(current, cohort, offerings, ct);
        var manages = current.CanManageCohort(cohort.SiteId, programId, cohort.Id.Value);
        var canViewCandidates = manages && (current.HasPermission(PedagoraPilotPermissionCodes.Cohorts.Manage) ||
            current.HasPermission(PedagoraPilotPermissionCodes.Learners.Create) || current.HasPermission(PedagoraPilotPermissionCodes.Access.Manage));
        var canCancel = manages && current.HasPermission(PedagoraPilotPermissionCodes.Cohorts.Manage);
        var waitingQuery = invitations.Query(false).Where(x => x.OrganizationId == organizationId &&
            x.CohortId == cohort.Id.Value && x.RequestedRole == PedagoraPilotRoleCodes.Student &&
            x.Status == AccessInvitationStatus.WaitingForCapacity);
        var waitingCount = await waitingQuery.CountAsync(ct);
        IReadOnlyCollection<CohortCapacityQueueEntry> waiting = Array.Empty<CohortCapacityQueueEntry>();
        if (canViewCandidates)
        {
            var rows = await waitingQuery.ToListAsync(ct);
            waiting = rows.OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id.Value)
                .Select(x => new CohortCapacityQueueEntry(x.Id.Value, x.FirstName, x.LastName,
                    x.Status.ToString(), x.CreatedAtUtc, x.AssignmentAuthGateUserId.HasValue)).ToArray();
            waitingCount = waiting.Count;
        }
        var occupied = await enrollments.CountSeatOccupyingByCohortAsync(cohort.Id, ct);
        var reserved = await invitations.CountReservedStudentSeatsAsync(organizationId, cohort.Id.Value, ct);
        return new CohortCapacityQueueSnapshot(cohort.Capacity, occupied, reserved, waitingCount, canViewCandidates, canCancel, waiting);
    }
}
