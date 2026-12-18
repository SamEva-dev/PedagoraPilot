using Microsoft.EntityFrameworkCore;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Training;
using PedagoraPilot.Domain.Training.Delivery;

namespace PedagoraPilot.Application.Training.Delivery;

/// <summary>Reserve trainers and individual learners, not entire promotions by identity.</summary>
public static class TrainingSessionScheduleGuard
{
    public static bool Overlaps(DateTimeOffset existingStart, DateTimeOffset existingEnd,
        DateTimeOffset proposedStart, DateTimeOffset proposedEnd)
        => existingStart < proposedEnd && proposedStart < existingEnd;

    public static DateTimeOffset CurrentMinute(DateTimeOffset now)
    {
        var utc = now.ToUniversalTime();
        return utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerMinute));
    }

    public static bool IsStartWindow(DateTimeOffset start, DateTimeOffset end, DateTimeOffset now)
        => start <= now && now < end;

    public static void EnsureCreationWindow(DateTimeOffset start, DateTimeOffset end, DateTimeOffset now)
    {
        if (start < CurrentMinute(now) || end <= now)
            throw new ConflictApplicationException("SESSION_DATE_IN_PAST");
    }

    public static void EnsureStartWindow(TrainingSession session, DateTimeOffset now)
    {
        if (!IsStartWindow(session.StartsAtUtc, session.EndsAtUtc, now))
            throw new ConflictApplicationException(now < session.StartsAtUtc ? "SESSION_START_TOO_EARLY" : "SESSION_START_TOO_LATE");
    }

    public static async Task EnsureTrainerAvailableAsync(
        ITrainingSessionRepository sessions, Guid organizationId, string? trainerId,
        DateTimeOffset start, DateTimeOffset end, TrainingSessionId? excludedSessionId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(trainerId) || end <= start) return;
        var startUtc = start.ToUniversalTime();
        var endUtc = end.ToUniversalTime();
        var query = sessions.Query(false).Where(session =>
            session.OrganizationId == organizationId &&
            session.TrainerAuthGateUserId == trainerId &&
            (session.Status == TrainingSessionStatus.Planned || session.Status == TrainingSessionStatus.InProgress) &&
            session.StartsAtUtc < endUtc && startUtc < session.EndsAtUtc);
        if (excludedSessionId.HasValue)
            query = query.Where(session => session.Id != excludedSessionId.Value);
        if (await query.AnyAsync(cancellationToken))
            throw new ConflictApplicationException(ErrorKeys.SessionTrainerScheduleConflict);
    }

    // Compare learner profiles, not enrollment IDs: a learner may have several enrollments.
    private sealed record LearnerReservation(EnrollmentId EnrollmentId, LearnerProfileId LearnerId, CohortId CohortId, bool Active);
    private static async Task<LearnerReservation[]> LoadLearners(IEnrollmentRepository enrollments,
        Guid organizationId, CohortId[] cohorts, CancellationToken ct)
        => await enrollments.Query(false).Where(e => e.OrganizationId == organizationId &&
            cohorts.Contains(e.CohortId))
            .Select(e => new LearnerReservation(e.Id, e.LearnerProfileId, e.CohortId, e.Status == EnrollmentStatus.Active)).ToArrayAsync(ct);

    private static HashSet<LearnerProfileId> Audience(LearnerReservation[] learners, CohortId cohort,
        SessionAudienceMode mode, IEnumerable<EnrollmentId> selected)
    {
        var ids = selected.ToHashSet();
        return learners.Where(e => e.Active && e.CohortId == cohort &&
            (mode == SessionAudienceMode.WholeCohort || ids.Contains(e.EnrollmentId)))
            .Select(e => e.LearnerId).ToHashSet();
    }

    private static HashSet<LearnerProfileId> Audience(LearnerReservation[] learners, TrainingSession session)
        => Audience(learners, session.CohortId, session.AudienceMode, session.Participants.Select(p => p.EnrollmentId));

    // Only disclose reservations for the requested audience, never the other session's roster.
    // Other cohorts (or a driving session without Driving.View) disclose availability/time only.
    private static object[] ConflictDetails(LearnerReservation[] learners, CohortId cohort,
        HashSet<LearnerProfileId> requested, IEnumerable<(TrainingSession Session, HashSet<LearnerProfileId> Audience)> others,
        bool canViewDriving, IEnumerable<EnrollmentId>? requestedEnrollments)
    {
        var selectedIds = requestedEnrollments?.ToHashSet();
        return others.SelectMany(other => learners
            .Where(e => e.Active && e.CohortId == cohort && (selectedIds is null || selectedIds.Contains(e.EnrollmentId)) && requested.Contains(e.LearnerId) && other.Audience.Contains(e.LearnerId))
            .Select(e =>
            {
                var visible = other.Session.CohortId == cohort &&
                    (other.Session.Type != TrainingSessionType.Driving || canViewDriving);
                return new {
                    enrollmentId = e.EnrollmentId.Value,
                    title = visible ? other.Session.Title : null,
                    trainerName = visible ? other.Session.TrainerDisplayName : null,
                    startsAtUtc = other.Session.StartsAtUtc, endsAtUtc = other.Session.EndsAtUtc,
                    status = other.Session.Status.ToString().ToLowerInvariant(),
                    type = visible ? TrainingDeliveryMapper.ToWire(other.Session.Type) : null
                };
            })).Distinct().Cast<object>().ToArray();
    }

    private static void ThrowLearnerConflict(string code, object[] conflicts)
    {
        throw new ConflictApplicationException(code) {
            Parameters = new Dictionary<string, object?> { ["reservations"] = conflicts }
        };
    }

    public static async Task EnsureParticipantsAvailableAsync(
        ITrainingSessionRepository sessions, IEnrollmentRepository enrollments, Guid organizationId,
        CohortId cohortId, SessionAudienceMode mode, IReadOnlyCollection<EnrollmentId> selected,
        DateTimeOffset start, DateTimeOffset end, TrainingSessionId? excludedSessionId, CancellationToken ct, bool canViewDriving = false)
    {
        if (end <= start) return;
        var startUtc = start.ToUniversalTime();
        var endUtc = end.ToUniversalTime();
        var query = sessions.Query(false).Where(session => session.OrganizationId == organizationId &&
            (session.Status == TrainingSessionStatus.Planned || session.Status == TrainingSessionStatus.InProgress) &&
            session.StartsAtUtc < endUtc && startUtc < session.EndsAtUtc);
        if (excludedSessionId.HasValue) query = query.Where(s => s.Id != excludedSessionId.Value);
        var candidates = await query.Include(s => s.Participants).ToArrayAsync(ct);
        if (candidates.Length == 0) return;
        var learners = await LoadLearners(enrollments, organizationId,
            candidates.Select(s => s.CohortId).Append(cohortId).Distinct().ToArray(), ct);
        var requested = Audience(learners, cohortId, mode, selected);
        if (candidates.Any(other => requested.Overlaps(Audience(learners, other))))
            ThrowLearnerConflict("SESSION_LEARNER_SCHEDULE_CONFLICT", ConflictDetails(learners, cohortId, requested,
                candidates.Select(other => (other, Audience(learners, other))), canViewDriving,
                mode == SessionAudienceMode.SelectedEnrollments ? selected : null));
    }

    private static Task<TrainingSession[]> ActiveOthers(ITrainingSessionRepository sessions, TrainingSession current, CancellationToken ct)
        => sessions.Query(false).Where(s => s.OrganizationId == current.OrganizationId &&
            s.Id != current.Id && s.Status == TrainingSessionStatus.InProgress)
            .Include(s => s.Participants).ToArrayAsync(ct);

    // Re-check at start, including a session that overran its scheduled end.
    public static async Task EnsureActiveSessionAvailableAsync(ITrainingSessionRepository sessions,
        IEnrollmentRepository enrollments, TrainingSession current, CancellationToken ct, bool canViewDriving = false)
    {
        var others = await ActiveOthers(sessions, current, ct);
        if (!string.IsNullOrWhiteSpace(current.TrainerAuthGateUserId) && others.Any(s =>
            string.Equals(s.TrainerAuthGateUserId, current.TrainerAuthGateUserId, StringComparison.OrdinalIgnoreCase)))
            throw new ConflictApplicationException(ErrorKeys.SessionTrainerScheduleConflict);
        if (others.Length == 0) return;
        var learners = await LoadLearners(enrollments, current.OrganizationId,
            others.Select(s => s.CohortId).Append(current.CohortId).Distinct().ToArray(), ct);
        var requested = Audience(learners, current);
        if (others.Any(other => requested.Overlaps(Audience(learners, other))))
            ThrowLearnerConflict("SESSION_LEARNER_SCHEDULE_CONFLICT", ConflictDetails(learners, current.CohortId, requested,
                others.Select(other => (other, Audience(learners, other))), canViewDriving,
                current.AudienceMode == SessionAudienceMode.SelectedEnrollments ? current.Participants.Select(p => p.EnrollmentId) : null));
    }

    private static HashSet<LearnerProfileId> PerformanceAudience(LearnerReservation[] learners,
        TrainingSession session, Guid? enrollmentId)
        => enrollmentId.HasValue
            ? learners.Where(e => e.CohortId == session.CohortId && e.EnrollmentId.Value == enrollmentId.Value)
                .Select(e => e.LearnerId).ToHashSet()
            : Audience(learners, session);

    // A runtime reservation is independent of the schedule and survives different browsers/accounts.
    // The calling command must be SERIALIZABLE, so two concurrent transactions cannot both win.
    public static async Task EnsurePerformanceAvailableAsync(ITrainingSessionRepository sessions,
        IEnrollmentRepository enrollments, TrainingSession current, Guid? enrollmentId, Guid actor,
        DateTimeOffset now, CancellationToken ct, bool canViewDriving = false)
    {
        var others = await ActiveOthers(sessions, current, ct);
        var running = others.SelectMany(s => s.EffectivePerformances(now)
            .Where(p => p.EndedAtUtc is null).Select(p => (Session:s, Performance:p))).ToArray();
        if (running.Any(x => x.Performance.StartedBy == actor ||
            string.Equals(x.Session.TrainerAuthGateUserId, actor.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(current.TrainerAuthGateUserId) &&
                (string.Equals(current.TrainerAuthGateUserId, x.Performance.StartedBy.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(current.TrainerAuthGateUserId, x.Session.TrainerAuthGateUserId, StringComparison.OrdinalIgnoreCase)))))
            throw new ConflictApplicationException("PERFORMANCE_TRAINER_BUSY");
        if (running.Length == 0) return;
        var learners = await LoadLearners(enrollments, current.OrganizationId,
            running.Select(x => x.Session.CohortId).Append(current.CohortId).Distinct().ToArray(), ct);
        var requested = PerformanceAudience(learners, current, enrollmentId);
        if (running.Any(x => requested.Overlaps(PerformanceAudience(learners, x.Session, x.Performance.EnrollmentId))))
            ThrowLearnerConflict("PERFORMANCE_LEARNER_BUSY", ConflictDetails(learners, current.CohortId, requested,
                running.Select(x => (x.Session, PerformanceAudience(learners, x.Session, x.Performance.EnrollmentId))), canViewDriving,
                enrollmentId.HasValue ? new[] { new EnrollmentId(enrollmentId.Value) } :
                current.AudienceMode == SessionAudienceMode.SelectedEnrollments ? current.Participants.Select(p => p.EnrollmentId) : null));
    }
}
