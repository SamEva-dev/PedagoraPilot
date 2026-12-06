using PedagoraPilot.Application.Catalog.Referentials;
using Xunit;

namespace PedagoraPilot.Application.UnitTests;

public sealed class RoadReferentialInitializationTests
{
    [Theory]
    [InlineData("ROAD_EDUCATION", "RNCP41862", 2, 11)]
    [InlineData("MOTORCYCLE", "RNCP41862", 1, 3)]
    [InlineData("HEAVY_VEHICLE", "RNCP41862", 1, 4)]
    [InlineData("MOTORCYCLE", "RNCP41862BC03", 1, 3)]
    [InlineData("HEAVY_VEHICLE", "RNCP41862BC04", 1, 4)]
    [InlineData("ROAD_EDUCATION", "RNCP35329", 0, 0)]
    [InlineData("ROAD_EDUCATION", "RNCP41862BC03", 0, 0)]
    [InlineData("MOTORCYCLE", "RNCP41862BC04", 0, 0)]
    [InlineData("EMERGENCY_MEDICAL", "RNCP41862", 0, 0)]
    [InlineData("ROAD_EDUCATION", "RNCP41862-unknown", 0, 0)]
    public void Template_is_scoped_and_parent_ids_are_local(string family, string certification, int blocks, int skills)
    {
        var id = Guid.NewGuid();
        var rows = RoadReferentialInitialization.Build(id, family, certification).ToArray();
        var other = RoadReferentialInitialization.Build(Guid.NewGuid(), family, certification).ToArray();
        Assert.Equal(blocks, rows.Count(x => !x.ParentId.HasValue));
        Assert.Equal(skills, rows.Count(x => x.ParentId.HasValue));
        Assert.Equal(rows.Length, rows.Select(x => x.Code).Distinct().Count());
        Assert.All(rows, x => { Assert.Equal(id, x.ReferentialVersionId); Assert.True(x.Active); });
        Assert.All(rows.Where(x => x.ParentId.HasValue), x => Assert.Contains(rows, p => x.ParentId.HasValue && p.Id == x.ParentId.Value && !p.ParentId.HasValue));
        Assert.Empty(rows.Select(x => x.Id).Intersect(other.Select(x => x.Id)));
    }
}
