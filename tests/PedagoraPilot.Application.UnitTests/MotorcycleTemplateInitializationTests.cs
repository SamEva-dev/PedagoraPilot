using PedagoraPilot.Application.Catalog.Referentials;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Certification;
using Xunit;
namespace PedagoraPilot.Application.UnitTests;
public sealed class MotorcycleTemplateInitializationTests
{
    [Theory]
    [InlineData("MOTORCYCLE", "RNCP41862BC03", true)]
    [InlineData("MOTORCYCLE", "RNCP41862", true)]
    [InlineData("MOTORCYCLE", "RNCP41862BC04", false)]
    [InlineData("MOTORCYCLE", "RNCP35329BC03", false)]
    [InlineData("ROAD_EDUCATION", "RNCP41862BC03", false)]
    [InlineData("HEAVY_VEHICLE", "RNCP41862BC03", false)]
    public void Template_is_scoped(string family,string code,bool expected) => Assert.Equal(expected,MotorcycleTemplateInitialization.Matches(family,code));
    [Fact] public void Scheme_matches_supplied_rncp_and_is_draft()
    {
        var id=Guid.NewGuid(); var scheme=MotorcycleTemplateInitialization.BuildScheme(id);
        Assert.Equal(id,scheme.ReferentialVersionId);
        Assert.Equal(CertificationSchemeStatus.Draft,scheme.Status);
        Assert.Equal(new[]{110,60,15},scheme.Steps.OrderBy(x=>x.SortOrder).Select(x=>x.DurationMinutes).ToArray());
        Assert.Equal(185,scheme.Steps.Sum(x=>x.DurationMinutes));
        Assert.Equal(4,RoadReferentialInitialization.Build(id,"MOTORCYCLE","RNCP41862BC03").Count);
    }
    [Fact] public void Identity_preserves_existing_values_and_does_not_invent_hours()
    {
        var v=ReferentialVersion.CreateDraft(Guid.NewGuid(),"V1","RNCP41862BC03",new DateOnly(2026,12,13),200,0,0,["skills"]);
        v.SetRegulatoryIdentity(null,null,"Custom",null,null,null,null,null,null);
        MotorcycleTemplateInitialization.FillIdentity(v);
        Assert.Equal("Custom",v.Certifier); Assert.Equal(200,v.TotalHours);
        Assert.Null(v.TrainingRequirementsJson); Assert.Equal("RNCP35329BC03",v.PreviousCertificationCode);
    }
}
