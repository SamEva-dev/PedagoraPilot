using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Common;
using Xunit;
namespace PedagoraPilot.Domain.UnitTests;
public sealed class ReferentialModulesTests
{
    [Fact] public void DraftModulesCanBeChangedWithoutChangingIdentity()
    {
        var v = ReferentialVersion.CreateDraft(Guid.NewGuid(), "1", null, new DateOnly(2026,1,1), 100, 0, 0, new[]{"planning"});
        var id = v.Id; var revision = v.Version;
        v.SetDraftCapabilities(new[]{"planning", "skills", "SKILLS"}, null);
        Assert.Equal(id, v.Id); Assert.Equal(revision + 1, v.Version); Assert.True(v.CapabilitiesChanged); Assert.Equal(2, v.Capabilities.Count);
    }
    [Fact] public void PublishedModulesCannotBeChanged()
    {
        var v = ReferentialVersion.CreateDraft(Guid.NewGuid(), "1", null, new DateOnly(2026,1,1), 100, 0, 0, new[]{"planning"});
        v.Publish(DateTime.UtcNow);
        Assert.Throws<DomainException>(() => v.SetDraftCapabilities(new[]{"skills"}, null));
        Assert.Contains("planning", v.Capabilities);
    }
}
