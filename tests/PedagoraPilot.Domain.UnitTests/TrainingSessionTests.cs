using FluentAssertions;
using PedagoraPilot.Domain.Common;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Training.Delivery;
using Xunit;

namespace PedagoraPilot.Domain.UnitTests;
public sealed class TrainingSessionTests
{
    private static TrainingSession CreateValid(SessionAudienceMode audience = SessionAudienceMode.WholeCohort, IEnumerable<EnrollmentId>? participants = null) => TrainingSession.Create(Guid.NewGuid(), Guid.NewGuid(), CohortId.New(), TrainingSessionType.Classroom, TrainingSessionModality.Onsite, "Code de la route", new DateTimeOffset(2026, 9, 23, 8, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 9, 23, 10, 0, 0, TimeSpan.Zero), "Europe/Paris", audienceMode: audience, participantEnrollmentIds: participants);
    [Fact]
    public void Planned_minutes_are_computed_from_utc_range() => CreateValid().PlannedMinutes.Should().Be(120);
    [Fact]
    public void Selected_audience_requires_at_least_one_enrollment()
    {
        var act = () => CreateValid(SessionAudienceMode.SelectedEnrollments, []);
        act.Should().Throw<DomainException>().Which.ErrorKey.Should().Be("SESSION_PARTICIPANTS_REQUIRED");
    }

    [Fact]
    public void Start_then_complete_changes_status()
    {
        var session = CreateValid();
        session.Start();
        session.Status.Should().Be(TrainingSessionStatus.InProgress);
        session.Complete();
        session.Status.Should().Be(TrainingSessionStatus.Completed);
    }

    [Fact]
    public void Completed_session_cannot_be_cancelled()
    {
        var session = CreateValid();
        session.Complete();
        var act = session.Cancel;
        act.Should().Throw<DomainException>().Which.ErrorKey.Should().Be("SESSION_COMPLETED_LOCKED");
    }
    [Fact]
    public void Worked_competencies_are_distinct_and_do_not_change_participants_or_status()
    {
        var enrollment = EnrollmentId.New();
        var session = CreateValid(SessionAudienceMode.SelectedEnrollments, [enrollment]);
        var competency = Guid.NewGuid();
        session.SetWorkedCompetencies([competency, competency]);
        session.WorkedCompetencyIds.Should().Equal(competency);
        session.Participants.Select(x => x.EnrollmentId).Should().Equal(enrollment);
        session.Status.Should().Be(TrainingSessionStatus.Planned);
    }

    [Fact]
    public void Completed_session_cannot_change_worked_competencies()
    {
        var session = CreateValid();
        session.Complete();
        var act = () => session.SetWorkedCompetencies([Guid.NewGuid()]);
        act.Should().Throw<DomainException>().Which.ErrorKey.Should().Be("SESSION_LOCKED");
    }
    [Fact]
    public void Lifecycle_records_actor_reason_and_overtime_without_changing_planned_slot()
    {
        var session = CreateValid();
        var actor = Guid.NewGuid();
        var plannedEnd = session.EndsAtUtc;
        session.RecordStart(actor, "Trainer A", session.StartsAtUtc);
        var invalid = () => session.RecordEnd(false, "  ", actor, "Trainer A", plannedEnd);
        invalid.Should().Throw<DomainException>().Which.ErrorKey.Should().Be("SESSION_REASON_REQUIRED");
        session.RecordEnd(false, "Cours terminé", actor, "Trainer A", plannedEnd.AddMinutes(12));
        var trace = session.ReadLifecycle();
        trace.StartedBy.Should().Be(actor);
        trace.EndedBy.Should().Be(actor);
        trace.Reason.Should().Be("Cours terminé");
        trace.OvertimeSeconds.Should().Be(720);
        session.EndsAtUtc.Should().Be(plannedEnd);
    }

    [Fact]
    public void Cancel_missed_session_requires_reason_and_does_not_count_overtime()
    {
        var session = CreateValid();
        var actor = Guid.NewGuid();
        session.RecordEnd(true, "Annulée", actor, "Direction", session.EndsAtUtc.AddHours(1));
        session.Status.Should().Be(TrainingSessionStatus.Cancelled);
        session.ReadLifecycle().Reason.Should().Be("Annulée");
        session.ReadLifecycle().OvertimeSeconds.Should().BeNull();
    }

    [Fact]
    public void Releasing_whole_cohort_participant_preserves_other_reservations()
    {
        var session = CreateValid();
        var one = EnrollmentId.New();
        var two = EnrollmentId.New();
        var three = EnrollmentId.New();
        var actor = Guid.NewGuid();
        session.ReleaseParticipant(two, [one,two,three], actor, "Trainer", session.StartsAtUtc);
        session.AudienceMode.Should().Be(SessionAudienceMode.SelectedEnrollments);
        session.Participants.Select(x=>x.EnrollmentId).Should().BeEquivalentTo(new[]{one,three});
        session.ReadLifecycle().Releases!.Single().EnrollmentId.Should().Be(two.Value);
        session.ReadLifecycle().Releases!.Single().ActorId.Should().Be(actor);
    }
}
