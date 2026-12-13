using FluentAssertions;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Common;
using Xunit;

namespace PedagoraPilot.Domain.UnitTests;

public sealed class ReferentialVersionProtectionTests
{
    private static ReferentialVersion Draft() => ReferentialVersion.CreateDraft(
        Guid.NewGuid(), "V1", null, new DateOnly(2027, 1, 1), 100, 0, 0, []);

    [Fact]
    public void Certification_mutation_advances_parent_revision()
    {
        var v = Draft();
        var before = v.Version;
        v.RegisterCertificationChange();
        v.Version.Should().Be(before + 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Certification_mutation_is_rejected_after_publication(bool archive)
    {
        var v = Draft();
        v.Publish(DateTime.UtcNow);
        if (archive) v.Archive(v.EffectiveFrom.AddDays(1));
        var before = v.Version;
        var act = () => v.RegisterCertificationChange();
        act.Should().Throw<DomainException>().WithMessage("REFERENTIAL_VERSION_NOT_DRAFT");
        v.Version.Should().Be(before);
    }

    [Fact]
    public void Invalid_archive_date_does_not_change_version()
    {
        var v = Draft();
        v.Publish(DateTime.UtcNow);
        var before = v.Version;
        var act = () => v.Archive(v.EffectiveFrom.AddDays(-1));
        act.Should().Throw<DomainException>().WithMessage("REFERENTIAL_ARCHIVE_DATE_INVALID");
        v.Status.Should().Be(ReferentialVersionStatus.Active);
        v.Version.Should().Be(before);
        v.EffectiveTo.Should().BeNull();
    }
}
