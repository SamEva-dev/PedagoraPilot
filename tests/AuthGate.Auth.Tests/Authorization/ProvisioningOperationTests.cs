using System.Text.Json;
using AuthGate.Auth.Application.Features.Auth.Commands.RegisterWithTenant;
using AuthGate.Auth.Domain.Entities;
using AuthGate.Auth.Domain.Enums;

namespace AuthGate.Auth.Tests.Authorization;

public class ProvisioningOperationTests
{
    private static OutboxMessage Message(int version = 1, string client = "generic-web")
    {
        var id = Guid.NewGuid();
        return OutboxMessage.Create(OutboxMessageType.ProvisionOrganization,
            JsonSerializer.Serialize(new ProvisionOrganizationPayload { SchemaVersion = version,
                ClientId = client, UserId = id, Email = "test@example.invalid", OrganizationName = "Example" }), id);
    }
    [Fact] public void ScopeIsExplicitAndIndependentOfIdentity()
    {
        var message = Message();
        var op = ProvisioningOperation.FromMessage(message);
        Assert.Equal(message.Id, op.OperationId);
        Assert.Equal("generic-web", op.ClientId);
        Assert.True(op.MatchesPendingClient("generic-web"));
        Assert.False(op.MatchesPendingClient("other-web"));
        Assert.Equal(ProvisioningOperationState.Pending, op.State);
        message.MarkAsProcessed();
        Assert.Equal(ProvisioningOperationState.Completed, ProvisioningOperation.FromMessage(message).State);
    }
    [Fact] public void VersionedMessageCannotUseImplicitClient() =>
        Assert.Throws<InvalidOperationException>(() => ProvisioningOperation.FromMessage(Message(1, "")));
    [Fact] public void LegacyMessageStillResolves() =>
        Assert.Equal("locaguest-web", ProvisioningOperation.FromMessage(Message(0, "")).ClientId);
    [Fact] public void WrongSubjectIsRejected()
    {
        var message = Message(); message.RelatedEntityId = Guid.NewGuid();
        Assert.Throws<InvalidOperationException>(() => ProvisioningOperation.FromMessage(message));
    }
    [Fact] public void UnknownVersionIsRejected() =>
        Assert.Throws<InvalidOperationException>(() => ProvisioningOperation.FromMessage(Message(99)));
    [Fact] public void ActiveIdentityDoesNotRequirePendingContext()
    {
        var op = ProvisioningOperation.FromMessage(Message());
        var user = new User { Id = op.UserId, Email = op.Payload.Email, EmailConfirmed = true,
            Status = UserStatus.Active, IsActive = true, PendingClientId = "other-web" };
        Assert.True(op.CanProcessFor(user));
        Assert.False(op.IsLegacyPendingIdentity(user));
        user.IsActive = false;
        Assert.False(op.CanProcessFor(user));
    }
    [Fact] public void LegacyPendingRequiresExactOrganizationAndClient()
    {
        var op = ProvisioningOperation.FromMessage(Message());
        var user = new User { Id = op.UserId, Email = op.Payload.Email, EmailConfirmed = true,
            Status = UserStatus.PendingProvisioning, IsActive = false,
            PendingClientId = op.ClientId, PendingOrganizationName = op.Payload.OrganizationName };
        Assert.True(op.CanProcessFor(user));
        user.PendingOrganizationName = "Different";
        Assert.False(op.CanProcessFor(user));
    }
    [Fact] public void SuspendedLockedOrChangedEmailCannotProcess()
    {
        var op = ProvisioningOperation.FromMessage(Message());
        var user = new User { Id = op.UserId, Email = op.Payload.Email, EmailConfirmed = true,
            Status = UserStatus.Active, IsActive = true };
        user.Status = UserStatus.Suspended;
        Assert.False(op.CanProcessFor(user));
        user.Status = UserStatus.Active; user.IsLockedOut = true;
        Assert.False(op.CanProcessFor(user));
        user.IsLockedOut = false; user.Email = "different@example.invalid";
        Assert.False(op.CanProcessFor(user));
    }
    [Fact] public void AdditionalOrganizationEnvelopeIsProductNeutralButCannotUsePendingIdentity()
    {
        var subject = Guid.NewGuid();
        var payload = new ProvisionOrganizationPayload { SchemaVersion = 1, ClientId = "generic-web",
            UserId = subject, Email = "test@example.invalid", OrganizationName = "Second", AdditionalRequestId = Guid.NewGuid() };
        OutboxMessage Make(ProvisionOrganizationPayload p) => OutboxMessage.Create(
            OutboxMessageType.ProvisionOrganization, JsonSerializer.Serialize(p), subject);
        Assert.Equal("other-web", ProvisioningOperation.FromMessage(Make(payload with { ClientId = "other-web" })).ClientId);
        Assert.Throws<InvalidOperationException>(() => ProvisioningOperation.FromMessage(Make(payload with { AdditionalRequestId = Guid.Empty })));
        var operation = ProvisioningOperation.FromMessage(Make(payload));
        var user = new User { Id = subject, Email = payload.Email, EmailConfirmed = true,
            IsActive = false, Status = UserStatus.PendingProvisioning,
            PendingClientId = payload.ClientId, PendingOrganizationName = payload.OrganizationName };
        Assert.False(operation.CanProcessFor(user));
        user.Status = UserStatus.Active; user.IsActive = true;
        Assert.True(operation.CanProcessFor(user));
        user.MustChangePassword = true;
        Assert.False(operation.CanProcessFor(user));
    }

    [Fact] public void FailureStateIsIndependent()
    {
        var message = Message(); message.MaxRetries = 1; message.RecordFailure("test");
        Assert.Equal(ProvisioningOperationState.Failed, ProvisioningOperation.FromMessage(message).State);
    }
}
