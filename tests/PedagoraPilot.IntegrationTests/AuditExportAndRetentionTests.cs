using System.Text;
using Microsoft.Extensions.Configuration;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Contracts.Reporting;
using PedagoraPilot.Infrastructure.Reporting;
using Xunit;

namespace PedagoraPilot.IntegrationTests;
public sealed class AuditExportAndRetentionTests
{
    private static IConfiguration Config(params (string Key,string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(x=>x.Key,x=>(string?)x.Value)).Build();

    [Theory]
    [InlineData("=2+2")]
    [InlineData("  @cmd")]
    [InlineData("\ttext")]
    [InlineData("\uFEFF+cmd")]
    [InlineData("＝cmd")]
    public void Formula_cells_are_neutralized(string value) => Assert.StartsWith("\"'", AuditExportRenderer.CsvCell(value));
    [Fact] public void Quotes_are_escaped() => Assert.Equal("\"a\"\"b\"", AuditExportRenderer.CsvCell("a\"b"));

    [Fact] public void CSV_localizes_nested_fields_and_excludes_technical_identifiers()
    {
        var entry = new AuditEntryDto(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),"Alice Martin","SaveAttendanceCommand","Test","private-id","/private-route","private-correlation","private-trace","127.0.0.1",DateTimeOffset.UtcNow)
        {
            ActionKey="audit.actions.SaveAttendanceCommand", Category="attendance", EntityLabel="Promotion",
            Changes=[new(Guid.NewGuid(),"attendance.status","Absent","Present")]
        };
        var data=new PagedAuditDto([entry],1,100,1);
        var report=AuditExportRenderer.Render(data,"csv","fr",true,Config(),default);
        var csv=Encoding.UTF8.GetString(report.Content);
        Assert.Contains("Statut de présence",csv); Assert.Contains("Présent",csv); Assert.Contains("Alice Martin",csv);
        Assert.DoesNotContain("private-",csv); Assert.DoesNotContain("127.0.0.1",csv);
    }
    [Fact] public void PDF_is_generated_by_the_existing_renderer_library()
    {
        var report=AuditExportRenderer.Render(new([],1,100,0),"pdf","en",false,Config(("Signatures:Pdf:QuestPdfLicense","Community")),default);
        Assert.Equal("application/pdf",report.ContentType); Assert.StartsWith("%PDF",Encoding.ASCII.GetString(report.Content,0,4));
    }
    [Fact] public void Retention_is_disabled_by_default() => Assert.False(AuditRetentionPolicy.Read(Config()).Enabled);
    [Fact] public void Retention_requires_explicit_approval_and_respects_legal_holds()
    {
        var a=Guid.NewGuid();var b=Guid.NewGuid();
        var policy=AuditRetentionPolicy.Read(Config(("Reporting:AuditRetention:Enabled","true"),
            ("Reporting:AuditRetention:ApprovedOrganizations:0",a.ToString()),("Reporting:AuditRetention:ApprovedOrganizations:1",b.ToString()),
            ("Reporting:AuditRetention:LegalHoldOrganizations:0",a.ToString())));
        Assert.True(policy.DryRun); Assert.Equal(new[]{b},policy.Organizations);
    }
    [Fact] public void Invalid_retention_duration_fails_closed() => Assert.Throws<InvalidOperationException>(()=>AuditRetentionPolicy.Read(Config(("Reporting:AuditRetention:Enabled","true"),("Reporting:AuditRetentionDays","0"))));
}
