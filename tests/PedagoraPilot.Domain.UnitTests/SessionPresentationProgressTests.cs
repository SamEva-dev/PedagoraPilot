using FluentAssertions;
using PedagoraPilot.Domain.Identifiers;
using PedagoraPilot.Domain.Learning;
using Xunit;

namespace PedagoraPilot.Domain.UnitTests;

public sealed class SessionPresentationProgressTests
{
    [Fact]
    public void Presentation_updates_actual_duration_and_preserves_preparation_and_feedback()
    {
        var row = LearnerTopicProgress.Create(Guid.NewGuid(), EnrollmentId.New(), PedagogicalTopicId.New());
        row.SavePreparation("Préparation du thème", false);
        row.Update(TopicProgressStatus.InProgress, new DateOnly(2026, 12, 15), null, null,
            null, "Structure claire", "RIP", "Commentaire", "Objectif", [("structure", TopicEvaluationLevel.InProgress)]);
        row.RecordPresentation(new DateOnly(2026, 12, 18), 37, "Formateur A");
        row.Status.Should().Be(TopicProgressStatus.Presented);
        row.PresentationDurationMinutes.Should().Be(37);
        row.PresentationDate.Should().Be(new DateOnly(2026, 12, 18));
        row.PreparationDate.Should().Be(new DateOnly(2026, 12, 15));
        row.Comment.Should().Be("Commentaire");
        row.EvaluationCriteria.Should().ContainSingle();
        row.ApplyPresentationAssessment(TopicProgressStatus.Validated, "Formateur B");
        row.Status.Should().Be(TopicProgressStatus.Validated);
        row.EvaluatorDisplayName.Should().Be("Formateur B");
        row.PresentationDurationMinutes.Should().Be(37);
    }
}
