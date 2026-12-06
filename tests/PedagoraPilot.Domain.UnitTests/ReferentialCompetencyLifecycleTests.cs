using FluentAssertions;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Common;
using PedagoraPilot.Domain.Learning;
using Xunit;

namespace PedagoraPilot.Domain.UnitTests;

public sealed class ReferentialCompetencyLifecycleTests
{
    private static ReferentialVersion Draft() => ReferentialVersion.CreateDraft(
        Guid.NewGuid(), "V2", null, new DateOnly(2027, 1, 1), 120, 0, 0, []);

    [Fact]
    public void Draft_competency_edit_advances_revision()
    {
        var version = Draft();
        var before = version.Version;
        version.RegisterCompetencyChange();
        version.Version.Should().Be(before + 1);
        version.Status.Should().Be(ReferentialVersionStatus.Draft);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Published_or_archived_version_rejects_competency_edit(bool archived)
    {
        var version = Draft();
        version.Publish(DateTime.UtcNow);
        if (archived) version.Archive(new DateOnly(2027, 12, 31));
        var before = version.Version;
        var act = () => version.RegisterCompetencyChange();
        act.Should().Throw<DomainException>().WithMessage("REFERENTIAL_COMPETENCIES_READ_ONLY");
        version.Version.Should().Be(before);
    }

    [Fact]
    public void Publish_and_archive_advance_revision()
    {
        var version = Draft();
        var before = version.Version;
        version.Publish(DateTime.UtcNow);
        version.Version.Should().Be(before + 1);
        version.Archive(new DateOnly(2027, 12, 31));
        version.Version.Should().Be(before + 2);
    }

    [Fact]
    public void Dea_structure_edit_advances_revision_and_raises_tenant_invalidation()
    {
        var version = Draft();
        var tenant = Guid.NewGuid();
        var before = version.Version;
        version.ClearDomainEvents();
        version.RegisterDeaStructureChange(tenant, DateTime.UtcNow);
        version.Version.Should().Be(before + 1);
        version.DomainEvents.OfType<PedagoraPilot.Domain.Catalog.Events.DeaStructureChangedDomainEvent>()
            .Should().ContainSingle(x => x.OrganizationId == tenant);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dea_structure_edit_rejects_non_draft(bool archived)
    {
        var version = Draft();
        version.Publish(DateTime.UtcNow);
        if (archived) version.Archive(new DateOnly(2027, 12, 31));
        var before = version.Version;
        var act = () => version.RegisterDeaStructureChange(Guid.NewGuid(), DateTime.UtcNow);
        act.Should().Throw<DomainException>().WithMessage("REFERENTIAL_VERSION_NOT_DRAFT");
        version.Version.Should().Be(before);
    }

    [Fact]
    public void Unknown_competency_kind_is_rejected()
    {
        var act = () => CompetencyDefinition.Create(Guid.NewGuid(), null, "CP1", "Test", (CompetencyKind)99, 1);
        act.Should().Throw<DomainException>().WithMessage("COMPETENCY_KIND_INVALID");
    }
}
