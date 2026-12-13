using PedagoraPilot.Application.Catalog.Referentials;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Certification;
using Xunit;
namespace PedagoraPilot.Application.UnitTests;
public sealed class HeavyVehicleTemplateInitializationTests
{
    [Theory]
    [InlineData("HEAVY_VEHICLE", "RNCP41862BC04", true)]
    [InlineData("HEAVY_VEHICLE", "RNCP41862", true)]
    [InlineData("HEAVY_VEHICLE", "RNCP41862BC03", false)]
    [InlineData("HEAVY_VEHICLE", "RNCP35329BC04", false)]
    [InlineData("ROAD_EDUCATION", "RNCP41862BC04", false)]
    [InlineData("MOTORCYCLE", "RNCP41862BC04", false)]
    public void Template_is_scoped(string family,string code,bool expected) => Assert.Equal(expected,HeavyVehicleTemplateInitialization.Matches(family,code));
    [Fact] public void Scheme_matches_supplied_rncp_and_is_draft()
    {
        var id=Guid.NewGuid(); var scheme=HeavyVehicleTemplateInitialization.BuildScheme(id);
        Assert.Equal(id,scheme.ReferentialVersionId);
        Assert.Equal(CertificationSchemeStatus.Draft,scheme.Status);
        Assert.Equal(new[]{120,60,15},scheme.Steps.OrderBy(x=>x.SortOrder).Select(x=>x.DurationMinutes).ToArray());
        Assert.Equal(195,scheme.Steps.Sum(x=>x.DurationMinutes));
        Assert.Equal(5,RoadReferentialInitialization.Build(id,"HEAVY_VEHICLE","RNCP41862BC04").Count);
    }
    [Fact] public void Identity_preserves_existing_values_and_does_not_invent_hours()
    {
        var v=ReferentialVersion.CreateDraft(Guid.NewGuid(),"V1","RNCP41862BC04",new DateOnly(2026,12,13),200,0,0,["skills"]);
        v.SetRegulatoryIdentity(null,null,"Custom",null,null,null,null,null,null);
        HeavyVehicleTemplateInitialization.FillIdentity(v);
        Assert.Equal("Custom",v.Certifier); Assert.Equal(200,v.TotalHours);
        Assert.Null(v.TrainingRequirementsJson); Assert.Equal("RNCP35329BC04",v.PreviousCertificationCode);
    }
}
