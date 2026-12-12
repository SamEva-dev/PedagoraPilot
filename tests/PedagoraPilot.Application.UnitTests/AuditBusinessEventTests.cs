using PedagoraPilot.Application.Abstractions.Audit;
using PedagoraPilot.Application.Access.Invitations;
using PedagoraPilot.Contracts.DistanceLearning;
using Xunit;

namespace PedagoraPilot.Application.UnitTests;
public sealed class AuditBusinessEventTests
{
    [Theory]
    [InlineData("CreateCohortCommand", "cohorts")]
    [InlineData("UploadDocumentCommand", "documents")]
    [InlineData("SaveAttendanceCommand", "attendance")]
    [InlineData("UnknownCommand", "other")]
    public void Categories_are_stable(string action, string category) => Assert.Equal(category, AuditBusinessEvent.Category(action));

    [Fact]
    public void Invitation_never_copies_token_or_email()
    {
        var id = Guid.NewGuid();
        var target = AuditBusinessEvent.Target(null, new CreateAccessInvitationResult(id, "private@example.test", "Jean", "Test", "student", "Pending", "secret-token"));
        var json = AuditBusinessEvent.Encode(target.Label, new[] { "organization_admin", "organization_admin" });
        Assert.Equal(id.ToString(), target.Id);
        Assert.DoesNotContain("secret-token", json);
        Assert.DoesNotContain("private@example.test", json);
        var metadata = Assert.IsType<AuditBusinessMetadata>(AuditBusinessEvent.Decode(json));
        Assert.Equal("Jean Test", metadata.EntityLabel);
        Assert.Single(metadata.ActorRoles);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-json")]
    [InlineData("{}")]
    [InlineData("{\"Version\":2,\"ActorRoles\":[]}")]
    public void Legacy_or_invalid_metadata_is_not_interpreted(string? json) => Assert.Null(AuditBusinessEvent.Decode(json));

    [Fact]
    public void Unknown_response_is_not_serialized()
    {
        var target = AuditBusinessEvent.Target(null, new { Password = "secret", Id = Guid.NewGuid() });
        Assert.Null(target.Id);
        Assert.Null(target.Label);
    }

    [Fact]
    public void Guid_is_not_a_display_name() => Assert.True(AuditBusinessEvent.MissingName(Guid.NewGuid().ToString()));
}
