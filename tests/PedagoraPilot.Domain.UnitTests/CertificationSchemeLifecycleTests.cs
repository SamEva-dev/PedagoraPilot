using FluentAssertions;
using PedagoraPilot.Domain.Certification;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Certification.Events;
using PedagoraPilot.Domain.Common;
using Xunit;

namespace PedagoraPilot.Domain.UnitTests;
public sealed class CertificationSchemeLifecycleTests
{
    private static CertificationScheme Build()
    {
        var s = CertificationScheme.Create(Guid.NewGuid(), "S", "Scheme");
        var unit = s.AddUnit("U", "Unit", 3);
        s.AddStep(unit.Id, "E", "Step", CertificationStepKind.Practical, 75, 4);
        s.AddStep(null, "F", "Final", CertificationStepKind.Other, 15, 5);
        return s;
    }
    [Fact]
    public void Draft_identity_update_preserves_structure_and_advances_version()
    {
        var s = Build(); var id = s.Units.Single().Id; var v = s.Version;
        s.UpdateIdentity(" next ", "Updated");
        s.Code.Should().Be("NEXT"); s.Name.Should().Be("Updated");
        s.Units.Single().Id.Should().Be(id); s.Version.Should().Be(v + 1);
    }
    [Fact]
    public void Copy_has_new_ids_and_remapped_links_and_no_publication_dates()
    {
        var s = Build(); s.Publish(new DateOnly(2027, 1, 1), null);
        var copy = s.Duplicate("COPY", "Copy");
        copy.Id.Should().NotBe(s.Id); copy.Status.Should().Be(CertificationSchemeStatus.Draft);
        copy.EffectiveFrom.Should().BeNull(); copy.EffectiveTo.Should().BeNull();
        copy.Units.Single().Id.Should().NotBe(s.Units.Single().Id);
        copy.Steps.Single(x => x.Code == "E").UnitId.Should().Be(copy.Units.Single().Id);
        copy.Steps.Single(x => x.Code == "F").UnitId.Should().BeNull();
        copy.Steps.Select(x => x.Id).Should().NotIntersectWith(s.Steps.Select(x => x.Id));
        copy.Steps.Sum(x => x.DurationMinutes).Should().Be(90);
    }
    [Fact]
    public void Only_unused_draft_can_be_deleted()
    {
        var s = Build();
        var used = () => s.MarkDeleted(true);
        used.Should().Throw<DomainException>().Which.ErrorKey.Should().Be("CERTIFICATION_SCHEME_IN_USE");
        s.MarkDeleted(false);
        s.Publish(new DateOnly(2027, 1, 1), null);
        var published = () => s.MarkDeleted(false);
        published.Should().Throw<DomainException>().Which.ErrorKey.Should().Be("CERTIFICATION_SCHEME_LOCKED");
    }
    [Fact]
    public void Archive_preserves_existing_definitions_and_dates()
    {
        var s = Build(); var draft = () => s.Archive();
        draft.Should().Throw<DomainException>().Which.ErrorKey.Should().Be("CERTIFICATION_SCHEME_NOT_PUBLISHED");
        var date = new DateOnly(2027, 1, 1); s.Publish(date, null); s.Archive();
        s.Status.Should().Be(CertificationSchemeStatus.Archived);
        s.EffectiveFrom.Should().Be(date); s.Steps.Should().HaveCount(2); s.Units.Should().HaveCount(1);
        var edit = () => s.UpdateIdentity("NEW", "New");
        edit.Should().Throw<DomainException>().Which.ErrorKey.Should().Be("CERTIFICATION_SCHEME_LOCKED");
    }
    [Fact]
    public void Active_framework_cannot_lose_its_last_complete_scheme()
    {
        var v = ReferentialVersion.CreateDraft(Guid.NewGuid(), "V1", "TEST", new DateOnly(2027, 1, 1), 100, 0, 0, new[] { "certification" });
        v.Publish(DateTime.UtcNow);
        var originalVersion = v.Version;
        var blocked = () => v.RegisterCertificationArchive(false);
        blocked.Should().Throw<DomainException>().Which.ErrorKey.Should().Be("CERTIFICATION_LAST_PUBLISHED_SCHEME");
        v.Version.Should().Be(originalVersion);
        v.RegisterCertificationArchive(true);
        v.Version.Should().Be(originalVersion + 1);
        v.Status.Should().Be(ReferentialVersionStatus.Active);
    }

    [Fact]
    public void Lifecycle_event_contains_actual_organization_scope()
    {
        var org = Guid.NewGuid();
        var s = Build();
        s.UpdateIdentity("NEW", "New", org);
        s.DomainEvents.OfType<CertificationSchemeUpdatedDomainEvent>().Single().OrganizationId.Should().Be(org);
        s.MarkDeleted(false, org);
        s.DomainEvents.OfType<CertificationSchemeDeletedDomainEvent>().Single().OrganizationId.Should().Be(org);
    }
}
