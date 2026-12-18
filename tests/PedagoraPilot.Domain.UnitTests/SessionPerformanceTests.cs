using PedagoraPilot.Domain.Common;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Learning;
using PedagoraPilot.Domain.Training.Delivery;
using Xunit;

namespace PedagoraPilot.Domain.UnitTests;
public sealed class SessionPerformanceTests
{
    private static readonly DateTimeOffset Now = new(2026,12,17,9,0,0,TimeSpan.Zero);
    private static TrainingSession NewSession(TrainingSessionType type = TrainingSessionType.Driving, EnrollmentId? selected = null) =>
        TrainingSession.Create(Guid.NewGuid(),Guid.NewGuid(),CohortId.New(),type,TrainingSessionModality.Practical,
            "Séance de test",Now,Now.AddHours(2),"Europe/Paris",
            audienceMode:selected.HasValue?SessionAudienceMode.SelectedEnrollments:SessionAudienceMode.WholeCohort,
            participantEnrollmentIds:selected.HasValue ? new[] { selected.Value } : null);
    private static PerformanceCompetency[] Competencies() => [new(Guid.NewGuid(),"C1","Compétence")];
    private static void Begin(TrainingSession s, Guid id, Guid learner, Guid actor, PerformanceCompetency[] c, DateTimeOffset now) =>
        s.BeginPerformance(id,learner,"Stagiaire","driving","Thème",null,null,c,actor,"Formateur",now);

    [Fact]
    public void Rotation_preserves_individual_durations_and_prevents_overlapping_timers()
    {
        var s=NewSession();s.Start();
        var a=Guid.NewGuid();var b=Guid.NewGuid();var actor=Guid.NewGuid();var c=Competencies();
        var p1=Guid.NewGuid();var p2=Guid.NewGuid();
        Begin(s,p1,a,actor,c,Now);
        Begin(s,p1,a,actor,c,Now.AddMinutes(1)); // duplicate request, original time preserved
        Assert.Single(s.ReadPerformances());
        Assert.Throws<DomainException>(()=>Begin(s,p2,b,actor,c,Now.AddMinutes(1)));
        Assert.Throws<DomainException>(()=>s.Complete());
        Assert.Throws<DomainException>(()=>s.Cancel());
        s.EndPerformance(p1,actor,Now.AddMinutes(20),"Observation");
        s.EndPerformance(p1,actor,Now.AddMinutes(21),"Duplicate");
        Begin(s,p2,b,actor,c,Now.AddMinutes(20));
        s.EndPerformance(p2,actor,Now.AddMinutes(42),null);
        s.Complete();
        var rows=s.ReadPerformances().ToArray();
        Assert.Equal(2,rows.Length);
        Assert.Equal<Guid?>(a,rows[0].EnrollmentId);
        Assert.Equal(TimeSpan.FromMinutes(20),rows[0].EndedAtUtc!.Value-rows[0].StartedAtUtc);
        Assert.Equal<Guid?>(b,rows[1].EnrollmentId);
        Assert.Equal(TimeSpan.FromMinutes(22),rows[1].EndedAtUtc!.Value-rows[1].StartedAtUtc);
    }

    [Fact]
    public void Assessment_history_is_append_only_and_duplicate_requests_are_idempotent()
    {
        var s=NewSession();s.Start();
        var p=Guid.NewGuid();var actor=Guid.NewGuid();var c=Competencies();
        Begin(s,p,Guid.NewGuid(),actor,c,Now);
        var assessment=new PerformanceAssessment(Guid.NewGuid(),c[0].Id,CompetencyLevel.Rework,"Initial",actor,"Formateur",Now.AddMinutes(5));
        Assert.Throws<DomainException>(()=>s.AppendPerformanceAssessment(p,assessment));
        s.EndPerformance(p,actor,Now.AddMinutes(10),null);
        s.AppendPerformanceAssessment(p,assessment);
        s.AppendPerformanceAssessment(p,assessment);
        s.AppendPerformanceAssessment(p,assessment with {Id=Guid.NewGuid(),Level=CompetencyLevel.Acquired,EvaluatedAtUtc=Now.AddMinutes(12)});
        Assert.Equal(new[]{CompetencyLevel.Rework,CompetencyLevel.Acquired},s.ReadPerformances().Single().Assessments.Select(a=>a.Level).ToArray());
        Assert.Throws<DomainException>(()=>s.AppendPerformanceAssessment(p,assessment with {Id=Guid.NewGuid(),CompetencyId=Guid.NewGuid()}));
    }

    [Fact]
    public void Selected_audience_and_session_type_are_enforced()
    {
        var learner=EnrollmentId.New();var s=NewSession(selected:learner);var actor=Guid.NewGuid();var c=Competencies();
        Assert.Throws<DomainException>(()=>Begin(s,Guid.NewGuid(),learner.Value,actor,c,Now));
        s.Start();
        Assert.Throws<DomainException>(()=>Begin(s,Guid.NewGuid(),Guid.NewGuid(),actor,c,Now));
        Assert.Throws<DomainException>(()=>s.BeginPerformance(Guid.NewGuid(),learner.Value,"Stagiaire","presentation","Sujet",null,null,c,actor,"Formateur",Now));
        Begin(s,Guid.NewGuid(),learner.Value,actor,c,Now);
        Assert.Single(s.ReadPerformances());
    }

    [Fact]
    public void Lecture_records_trainer_without_fabricating_a_learner_or_assessment()
    {
        var s=NewSession(TrainingSessionType.Classroom);s.Start();
        var p=Guid.NewGuid();var actor=Guid.NewGuid();
        s.BeginPerformance(p,null,"Formateur","lecture","Cours",null,null,[],actor,"Formateur",Now);
        s.EndPerformance(p,actor,Now.AddMinutes(60),null);
        Assert.Null(s.ReadPerformances().Single().EnrollmentId);
        Assert.Empty(s.ReadPerformances().Single().Assessments);
    }
    [Fact]
    public void Expired_timer_is_projected_at_three_hours_and_persisted_before_next_rotation()
    {
        var s=NewSession();s.Start();
        var actor=Guid.NewGuid();var p=Guid.NewGuid();var c=Competencies();
        Begin(s,p,Guid.NewGuid(),actor,c,Now);
        Assert.Null(s.EffectivePerformances(Now.AddHours(2)).Single().EndedAtUtc);
        var expired=s.EffectivePerformances(Now.AddHours(4)).Single();
        Assert.Equal(Now.AddHours(3),expired.EndedAtUtc!.Value);
        Assert.True(expired.EndedAutomatically);
        Assert.Null(expired.EndedBy);
        Assert.Null(s.ReadPerformances().Single().EndedAtUtc); // pure read
        Begin(s,Guid.NewGuid(),Guid.NewGuid(),actor,c,Now.AddHours(4));
        Assert.True(s.ReadPerformances().First().EndedAutomatically);
        Assert.Null(s.ReadPerformances().Last().EndedAtUtc);
    }

    [Fact]
    public void Manual_stop_preserves_actual_actor_and_name()
    {
        var s=NewSession();s.Start();
        var actor=Guid.NewGuid();var stopper=Guid.NewGuid();var p=Guid.NewGuid();
        Begin(s,p,Guid.NewGuid(),actor,Competencies(),Now);
        var refused = Assert.Throws<DomainException>(() =>
            s.EndPerformance(p,stopper,Now.AddMinutes(25),"Observation","Second formateur"));
        Assert.Equal("PERFORMANCE_STOP_OWNER_ONLY",refused.ErrorKey);
        Assert.Null(s.ReadPerformances().Single().EndedAtUtc);
        s.EndPerformance(p,actor,Now.AddMinutes(25),"Observation","Formateur");
        var row=s.ReadPerformances().Single();
        Assert.Equal(actor,row.StartedBy);
        Assert.Equal<Guid?>(actor,row.EndedBy);
        Assert.Equal("Formateur",row.EndedByName);
        Assert.False(row.EndedAutomatically);
    }
}
