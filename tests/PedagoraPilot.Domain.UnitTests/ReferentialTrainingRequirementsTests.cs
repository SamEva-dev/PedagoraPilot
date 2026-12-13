using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Common;
using Xunit;
namespace PedagoraPilot.Domain.UnitTests;
public sealed class ReferentialTrainingRequirementsTests
{
    private static ReferentialVersion Draft() => ReferentialVersion.CreateDraft(Guid.NewGuid(), "V1", null, new DateOnly(2026,1,1), 100, 0, 0, new[]{"planning"});
    [Fact] public void RequirementsRoundTripAndAdvanceRevision()
    {
        var v = Draft(); var revision = v.Version;
        v.SetTrainingRequirements(new([new(" theory ", "Theory", "classroom", 70, true)], [new("P1", "Placement", 30, true, "Observe")]));
        var result = v.GetTrainingRequirements();
        Assert.Equal("THEORY", Assert.Single(result.Volumes).Code);
        Assert.Equal(30, Assert.Single(result.Placements).Hours);
        Assert.Equal(revision+1, v.Version);
    }
    [Fact] public void InvalidAllocationDoesNotMutate()
    {
        var v = Draft(); var revision = v.Version;
        Assert.Throws<DomainException>(() => v.SetTrainingRequirements(new([new("A", "Theory", "classroom", 101, true)], [])));
        Assert.Null(v.TrainingRequirementsJson); Assert.Equal(revision, v.Version);
    }
    [Fact] public void DuplicateCodesRejected()
    {
        var v = Draft(); Assert.Throws<DomainException>(() => v.SetTrainingRequirements(new([], [new("p1", "First", 10, true, null), new("P1", "Second", 10, true, null)])));
    }
    [Fact] public void PublishedVersionIsReadOnly()
    {
        var v = Draft(); v.Publish(DateTime.UtcNow);
        Assert.Throws<DomainException>(() => v.SetTrainingRequirements(ReferentialTrainingRequirements.Empty));
    }
    [Fact] public void UnconfiguredIsEmptyAndCloneIsIndependent()
    {
        var v = Draft(); Assert.Empty(v.GetTrainingRequirements().Volumes);
        v.SetTrainingRequirements(new([new("A", "Theory", "classroom", 40, true)], []));
        var clone = Draft(); clone.SetTrainingRequirements(v.GetTrainingRequirements());
        clone.SetTrainingRequirements(ReferentialTrainingRequirements.Empty);
        Assert.Single(v.GetTrainingRequirements().Volumes); Assert.Empty(clone.GetTrainingRequirements().Volumes);
    }
}
