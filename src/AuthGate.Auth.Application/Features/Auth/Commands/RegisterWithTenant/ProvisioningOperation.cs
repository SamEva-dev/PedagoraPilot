using System.Text.Json;
using AuthGate.Auth.Domain.Entities;
using AuthGate.Auth.Domain.Enums;

namespace AuthGate.Auth.Application.Features.Auth.Commands.RegisterWithTenant;

public enum ProvisioningOperationState { Pending, Processing, RetryScheduled, Failed, Completed }

/// <summary>Versioned operation envelope backed by the persisted outbox, not the global identity status.</summary>
public sealed record ProvisioningOperation(Guid OperationId, Guid UserId, string ClientId,
    ProvisioningOperationState State, ProvisionOrganizationPayload Payload)
{
    public const int CurrentSchemaVersion = 1;

    public static ProvisioningOperation FromMessage(OutboxMessage message)
    {
        if (message.Type != OutboxMessageType.ProvisionOrganization || message.Id == Guid.Empty)
            throw new InvalidOperationException("Invalid provisioning operation.");
        var payload = JsonSerializer.Deserialize<ProvisionOrganizationPayload>(message.Payload)
            ?? throw new InvalidOperationException("Missing provisioning payload.");
        if (payload.SchemaVersion != 0 && payload.SchemaVersion != CurrentSchemaVersion)
            throw new InvalidOperationException("Unsupported provisioning schema version.");
        if (payload.AdditionalRequestId.HasValue && (payload.AdditionalRequestId == Guid.Empty || payload.SchemaVersion != CurrentSchemaVersion))
            throw new InvalidOperationException("Invalid additional provisioning scope.");
        if (payload.UserId == Guid.Empty || message.RelatedEntityId != payload.UserId ||
            string.IsNullOrWhiteSpace(payload.OrganizationName) || string.IsNullOrWhiteSpace(payload.Email))
            throw new InvalidOperationException("Invalid provisioning payload scope.");
        // Only historical unversioned messages retain the old default.
        var client = payload.SchemaVersion == 0 && string.IsNullOrWhiteSpace(payload.ClientId)
            ? "locaguest-web" : payload.ClientId;
        if (string.IsNullOrWhiteSpace(client) || client.Contains(':') || client != client.Trim())
            throw new InvalidOperationException("Invalid provisioning client.");
        var state = message.Status switch
        {
            OutboxMessageStatus.Processed => ProvisioningOperationState.Completed,
            _ when message.IsFailed => ProvisioningOperationState.Failed,
            OutboxMessageStatus.Processing => ProvisioningOperationState.Processing,
            OutboxMessageStatus.Failed => ProvisioningOperationState.RetryScheduled,
            OutboxMessageStatus.Pending => ProvisioningOperationState.Pending,
            _ => throw new InvalidOperationException("Unknown provisioning operation state.")
        };
        return new(message.Id, payload.UserId, client, state, payload);
    }

    // Active identities do not depend on the legacy pending registration fields.
    public bool CanProcessFor(User user) =>
        user.Id == UserId && user.EmailConfirmed && !user.IsLockedOut &&
        string.Equals(user.Email?.Trim(), Payload.Email.Trim(), StringComparison.OrdinalIgnoreCase) &&
        (Payload.AdditionalRequestId.HasValue
            ? IsActiveIdentity(user) && !user.DeactivatedAtUtc.HasValue && !user.MustChangePassword &&
                (!user.MustChangePasswordBeforeUtc.HasValue || DateTime.UtcNow <= user.MustChangePasswordBeforeUtc.Value)
            : IsActiveIdentity(user) || IsLegacyPendingIdentity(user));

    public static bool IsActiveIdentity(User user) => user.Status == UserStatus.Active && user.IsActive;

    public bool IsLegacyPendingIdentity(User user) =>
        !user.IsActive && user.Status is (UserStatus.PendingProvisioning or UserStatus.ProvisioningFailed) &&
        MatchesPendingClient(user.PendingClientId) &&
        string.Equals(Payload.OrganizationName, user.PendingOrganizationName, StringComparison.Ordinal);

    public bool MatchesPendingClient(string? pendingClientId) =>
        string.Equals(ClientId, pendingClientId, StringComparison.OrdinalIgnoreCase) ||
        (Payload.SchemaVersion == 0 && string.IsNullOrWhiteSpace(pendingClientId) &&
         string.Equals(ClientId, "locaguest-web", StringComparison.OrdinalIgnoreCase));
}
