using FluentAssertions;
using PedagoraPilot.Domain.Common;
using PedagoraPilot.Domain.Learning;
using Xunit;

namespace PedagoraPilot.Domain.UnitTests;
public sealed class CompetencyEvaluationCriteriaTests
{
    [Fact]
    public void Normalizes_preserves_copies_and_clears_criteria()
    {
        var source = Guid.NewGuid();
        var row = CompetencyDefinition.Create(source, null, "B1", "Block", CompetencyKind.Professional, 1, evaluationCriteria: " A \r\n\r\n B ");
        row.EvaluationCriteria.Should().Be("A\nB");
        row.Update(null, "B1", "Block", CompetencyKind.Professional, 1, false);
        row.EvaluationCriteria.Should().Be("A\nB");
        CompetencyDefinitionCopy.ToVersion(source, Guid.NewGuid(), new[] { row }).Single().EvaluationCriteria.Should().Be("A\nB");
        row.Update(null, "B1", "Block", CompetencyKind.Professional, 1, true, "");
        row.EvaluationCriteria.Should().BeNull();
    }
    [Fact]
    public void Rejects_oversized_criteria()
    {
        var act = () => CompetencyDefinition.Create(Guid.NewGuid(), null, "B1", "Block", CompetencyKind.Professional, 1, evaluationCriteria: new string('x', 8001));
        act.Should().Throw<DomainException>().WithMessage("COMPETENCY_CRITERIA_TOO_LONG");
    }
}
