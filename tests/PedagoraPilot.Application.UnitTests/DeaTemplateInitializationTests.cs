using PedagoraPilot.Application.Catalog.Referentials;
using Xunit;

public class DeaTemplateInitializationTests
{
    [Theory]
    [InlineData("EMERGENCY_MEDICAL", "RNCP36542", true)]
    [InlineData("ROAD_EDUCATION", "RNCP36542", false)]
    [InlineData("EMERGENCY_MEDICAL", "RNCP41862", false)]
    public void MatchesOnlyDea(string family, string code, bool expected) => Assert.Equal(expected, DeaTemplateInitialization.Matches(family, code));

    [Fact]
    public void FullCurriculumHasCorrectTotalsAndLinks()
    {
        var d = DeaTemplateInitialization.BuildStructure();
        Assert.Equal(5, d.GetProperty("blocks").GetArrayLength());
        Assert.Equal(11, d.GetProperty("competencies").GetArrayLength());
        Assert.Equal(10, d.GetProperty("modules").GetArrayLength());
        Assert.Equal(553, d.GetProperty("modules").EnumerateArray().Sum(x => x.GetProperty("hours").GetInt32()));
        Assert.Equal(245, d.GetProperty("stages").EnumerateArray().Sum(x => x.GetProperty("hours").GetInt32()));
        Assert.Equal(5, d.GetProperty("assessmentByBlock").GetArrayLength());
        Assert.Equal(new[] {8,9}, d.GetProperty("modules")[7].GetProperty("competencyNumbers").EnumerateArray().Select(x => x.GetInt32()).ToArray());
    }
}
