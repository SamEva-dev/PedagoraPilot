using FluentAssertions;
using PedagoraPilot.Domain.Certification;
using PedagoraPilot.Domain.Common;
using Xunit;

namespace PedagoraPilot.Domain.UnitTests;
public sealed class CertificationSchemeTests
{
    [Fact]
    public void Published_scheme_requires_units_and_steps()
    {
        var scheme = CertificationScheme.Create(Guid.NewGuid(), "RNCP41862", "TP ECSR");
        var act = () => scheme.Publish(new DateOnly(2026, 4, 29), null);
        act.Should().Throw<DomainException>().Which.ErrorKey.Should().Be("CERTIFICATION_SCHEME_INCOMPLETE");
    }

    [Fact]
    public void Published_scheme_is_immutable_for_structure()
    {
        var scheme = CertificationScheme.Create(Guid.NewGuid(), "RNCP41862", "TP ECSR");
        var unit = scheme.AddUnit("BC01", "Former des apprenants", 1);
        scheme.AddStep(unit.Id, "MSP", "Mise en situation professionnelle", CertificationStepKind.Practical, 120, 1);
        scheme.Publish(new DateOnly(2026, 4, 29), null);
        var act = () => scheme.AddUnit("BC02", "Sensibiliser", 2);
        act.Should().Throw<DomainException>().Which.ErrorKey.Should().Be("CERTIFICATION_SCHEME_LOCKED");
    }
    [Fact]
    public void Draft_structure_can_be_edited_and_removed_without_changing_ids()
    {
        var scheme = CertificationScheme.Create(Guid.NewGuid(), "TEST", "Custom");
        var unit = scheme.AddUnit("U1", "Unit", 1);
        var step = scheme.AddStep(unit.Id, "S1", "Step", CertificationStepKind.Other, 20, 1);
        var version = scheme.Version;
        scheme.UpdateUnit(unit.Id, "U2", "New unit", 2);
        scheme.UpdateStep(step.Id, unit.Id, "S2", "New step", CertificationStepKind.Presentation, 45, 2);
        scheme.Version.Should().Be(version + 2);
        scheme.Steps.Single().Id.Should().Be(step.Id);
        scheme.Steps.Single().DurationMinutes.Should().Be(45);
        var remove = () => scheme.RemoveUnit(unit.Id);
        remove.Should().Throw<DomainException>().Which.ErrorKey.Should().Be("CERTIFICATION_UNIT_IN_USE");
        scheme.RemoveStep(step.Id);
        scheme.RemoveUnit(unit.Id);
        scheme.Steps.Should().BeEmpty();
        scheme.Units.Should().BeEmpty();
    }

    [Fact]
    public void Published_steps_cannot_be_updated_or_removed()
    {
        var scheme = CertificationScheme.Create(Guid.NewGuid(), "TEST", "Custom");
        var unit = scheme.AddUnit("U", "Unit", 1);
        var step = scheme.AddStep(unit.Id, "S", "Step", CertificationStepKind.Other, 20, 1);
        scheme.Publish(new DateOnly(2026, 12, 13), null);
        var edit = () => scheme.UpdateStep(step.Id, unit.Id, "S", "Changed", CertificationStepKind.Other, 30, 1);
        edit.Should().Throw<DomainException>().Which.ErrorKey.Should().Be("CERTIFICATION_SCHEME_LOCKED");
        var remove = () => scheme.RemoveStep(step.Id);
        remove.Should().Throw<DomainException>().Which.ErrorKey.Should().Be("CERTIFICATION_SCHEME_LOCKED");
    }
}
