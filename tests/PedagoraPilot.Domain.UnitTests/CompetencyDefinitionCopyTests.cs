using FluentAssertions;
using PedagoraPilot.Domain.Common;
using PedagoraPilot.Domain.Learning;
using Xunit;

namespace PedagoraPilot.Domain.UnitTests;
public sealed class CompetencyDefinitionCopyTests
{
    [Fact]
    public void Copies_all_rows_and_rebuilds_parent_ids_without_copying_external_identity()
    {
        var source = Guid.NewGuid(); var target = Guid.NewGuid();
        var parent = CompetencyDefinition.Create(source, null, "CCP1", "Block", CompetencyKind.Professional, 1, true, "legacy");
        var child = CompetencyDefinition.Create(source, parent.Id, "CP1", "Child", CompetencyKind.Learning, 2, false, "legacy-child");
        var rows = CompetencyDefinitionCopy.ToVersion(source, target, new[] { child, parent });
        rows.Should().HaveCount(2);
        var p = rows.Single(x => x.Code == parent.Code); var c = rows.Single(x => x.Code == child.Code);
        p.Id.Should().NotBe(parent.Id); c.Id.Should().NotBe(child.Id);
        c.ParentId.Should().Be(p.Id); c.Active.Should().BeFalse(); c.SortOrder.Should().Be(2);
        c.Kind.Should().Be(CompetencyKind.Learning); c.Title.Should().Be("Child");
        rows.Should().OnlyContain(x => x.ReferentialVersionId == target && x.ExternalKey == null);
        child.ParentId.Should().Be(parent.Id); parent.ExternalKey.Should().Be("legacy");
    }
    [Fact]
    public void Rejects_orphan_parent()
    {
        var source = Guid.NewGuid();
        var foreign = CompetencyDefinition.Create(Guid.NewGuid(), null, "P", "Parent", CompetencyKind.Learning, 1);
        var child = CompetencyDefinition.Create(source, foreign.Id, "C", "Child", CompetencyKind.Learning, 1);
        var act = () => CompetencyDefinitionCopy.ToVersion(source, Guid.NewGuid(), new[] { child });
        act.Should().Throw<DomainException>().WithMessage("REFERENTIAL_CLONE_HIERARCHY_INVALID");
    }
    [Fact]
    public void Rejects_three_level_source()
    {
        var source = Guid.NewGuid();
        var p = CompetencyDefinition.Create(source, null, "P", "Parent", CompetencyKind.Learning, 1);
        var c = CompetencyDefinition.Create(source, p.Id, "C", "Child", CompetencyKind.Learning, 1);
        var g = CompetencyDefinition.Create(source, c.Id, "G", "Grandchild", CompetencyKind.Learning, 1);
        var act = () => CompetencyDefinitionCopy.ToVersion(source, Guid.NewGuid(), new[] { p, c, g });
        act.Should().Throw<DomainException>().WithMessage("REFERENTIAL_CLONE_HIERARCHY_INVALID");
    }
}
