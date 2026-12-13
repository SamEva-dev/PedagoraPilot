using PedagoraPilot.Application.Catalog.Referentials;
using PedagoraPilot.Application.Learning.Progress;
using PedagoraPilot.Domain.Catalog;
using PedagoraPilot.Domain.Certification;
using Xunit;
namespace PedagoraPilot.Application.UnitTests;
public sealed class EcsrTemplateInitializationTests
{
    [Theory]
    [InlineData("ROAD_EDUCATION", "RNCP41862", true)]
    [InlineData("MOTORCYCLE", "RNCP41862", false)]
    [InlineData("ROAD_EDUCATION", "RNCP35329", false)]
    [InlineData("EMERGENCY_MEDICAL", "RNCP41862", false)]
    public void Template_is_scoped(string family,string code,bool expected) => Assert.Equal(expected,EcsrTemplateInitialization.Matches(family,code));
    [Fact] public void Schemes_are_distinct_and_unpublished()
    {
        var id=Guid.NewGuid(); var rows=EcsrTemplateInitialization.BuildSchemes(id);
        Assert.Equal(3,rows.Count);
        Assert.Equal(315,rows.Single(x=>x.Code=="ECSR-TITLE").Steps.Sum(x=>x.DurationMinutes));
        Assert.Equal(225,rows.Single(x=>x.Code=="ECSR-CCP1").Steps.Sum(x=>x.DurationMinutes));
        Assert.Equal(90,rows.Single(x=>x.Code=="ECSR-CCP2").Steps.Sum(x=>x.DurationMinutes));
        Assert.All(rows,x=>{Assert.Equal(id,x.ReferentialVersionId);Assert.Equal(CertificationSchemeStatus.Draft,x.Status);});
        Assert.Equal(58,ImportTpEcsr58TopicsCommandHandler.BuildCatalog(id).Select(x=>x.Number).Distinct().Count());
    }
    [Fact] public void Identity_preserves_existing_values_and_internal_dates()
    {
        var v=ReferentialVersion.CreateDraft(Guid.NewGuid(),"V1","RNCP41862",new DateOnly(2026,12,13),1190,0,0,["skills"]);
        v.SetRegulatoryIdentity(null,null,"Custom",null,null,null,null,null,null);
        EcsrTemplateInitialization.FillIdentity(v);
        Assert.Equal("Custom",v.Certifier); Assert.Equal(new DateOnly(2026,12,13),v.EffectiveFrom);
        Assert.Equal(new DateOnly(2027,4,28),v.RegulatoryTo!.Value);
        Assert.Equal(280,EcsrTemplateInitialization.BuildPlacementDefaults().Placements.Sum(x=>x.Hours));
    }
}
