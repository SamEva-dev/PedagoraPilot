using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Learning;
using PedagoraPilot.Domain.Training.Delivery;
using Xunit;

namespace PedagoraPilot.Domain.UnitTests;

public sealed class DrivingRotationFeedbackTests
{
    [Fact]
    public void Rotation_assessment_and_signature_source_share_identity_without_rewriting_duration()
    {
        var org = Guid.NewGuid();
        var learner = EnrollmentId.New();
        var competence = CompetencyDefinitionId.New();
        var actor = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 18, 8, 0, 0, TimeSpan.Zero);
        var session = TrainingSession.Create(org, Guid.NewGuid(), CohortId.New(), TrainingSessionType.Driving,
            TrainingSessionModality.Practical, "Conduite", now, now.AddHours(2), "Europe/Paris");
        session.Start();
        var rotation = Guid.NewGuid();
        session.BeginPerformance(rotation, learner.Value, "Stagiaire A", "driving", "Intersections", null, null,
            [new PerformanceCompetency(competence.Value, "C1", "Observation")], actor, "Formateur", now);
        session.EndPerformance(rotation, actor, now.AddMinutes(22), "Observation de rotation");
        var assessment = new PerformanceAssessment(Guid.NewGuid(), competence.Value, CompetencyLevel.Acquired,
            "Conseils", actor, "Formateur", now.AddMinutes(23))
        {
            Positive = "Regard", Difficulty = "Anticipation", NextGoal = "Autonomie"
        };
        session.AppendPerformanceAssessment(rotation, assessment);
        session.AppendPerformanceAssessment(rotation, assessment);
        var saved = Assert.Single(session.ReadPerformances());
        var feedback = Assert.Single(saved.Assessments);
        Assert.Equal("Regard", feedback.Positive);
        Assert.Equal("Anticipation", feedback.Difficulty);
        Assert.Equal("Autonomie", feedback.NextGoal);
        Assert.Equal(TimeSpan.FromMinutes(22), saved.EndedAtUtc!.Value - saved.StartedAtUtc);
        var observation = DrivingEvaluation.Create(org, learner, competence, session.Id, assessment.EvaluatedAtUtc,
            actor.ToString("D"), "Formateur", saved.Theme, feedback.Positive, feedback.Difficulty,
            feedback.NextGoal, feedback.Comment, [("C1", "Observation", feedback.Level)],
            new DrivingEvaluationId(feedback.Id));
        Assert.Equal(feedback.Id, observation.Id.Value);
        Assert.Equal<TrainingSessionId?>(session.Id, observation.TrainingSessionId);
        Assert.Equal(learner, observation.EnrollmentId);
        Assert.Equal("Autonomie", observation.NextGoal);
        Assert.Single(observation.Criteria);
    }
}
