using PedagoraPilot.Application.Abstractions.Audit;
using Xunit;
namespace PedagoraPilot.Application.UnitTests;
public sealed class AuditChangeCaptureTests
{
    [Fact] public void Only_changed_fields_are_retained_and_roundtrip()
    {
        var capture = new AuditChangeCapture(); var cmd = new object(); var id = Guid.NewGuid();
        capture.Record(cmd, [AuditChangeCapture.Field(id,"attendance.status","Absent"), AuditChangeCapture.Field(id,"attendance.presentMinutes",0)],
            [AuditChangeCapture.Field(id,"attendance.status","Present"), AuditChangeCapture.Field(id,"attendance.presentMinutes",0)]);
        var delta = Assert.IsType<AuditDelta>(capture.Take(cmd));
        var change = Assert.Single(AuditChangeCapture.Decode(AuditChangeCapture.Encode(delta,true), AuditChangeCapture.Encode(delta,false)));
        Assert.Equal("Absent",change.Before); Assert.Equal("Present",change.After); Assert.Null(capture.Take(cmd));
    }
    [Fact] public void Separate_commands_do_not_share_changes()
    {
        var capture = new AuditChangeCapture(); var a = new object(); var b = new object();
        capture.Record(a, [], [AuditChangeCapture.Field(Guid.NewGuid(),"competency.score",12m)]);
        Assert.Null(capture.Take(b)); Assert.NotNull(capture.Take(a));
    }
    [Fact] public void No_change_has_no_snapshot()
    {
        var capture = new AuditChangeCapture(); var cmd = new object();
        var values = new[] { AuditChangeCapture.Field(Guid.NewGuid(),"workplace.completedMinutes",60) };
        capture.Record(cmd,values,values); var delta = capture.Take(cmd);
        Assert.Null(AuditChangeCapture.Encode(delta,true));
    }
    [Fact] public void Legacy_or_invalid_payload_is_not_read_as_changes()
    { Assert.Empty(AuditChangeCapture.Decode("{}","[]")); Assert.Empty(AuditChangeCapture.Decode(null,null)); }
}
