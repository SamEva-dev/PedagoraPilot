namespace PedagoraPilot.Api.Authorization;

public static class OwnershipTransferWorkflowGate
{
    // C5A/C5B/C5C implementations require live distributed refusal, revocation and SignalR validation.
    // Keep initiation fail-closed until both builds, migrations and staging security tests pass.
    // This release must not create new reservations even if the configuration is accidentally enabled.
    public static bool InitiationReleased => false;

    public static bool RecoveryEnabled(IConfiguration configuration, string environmentName) =>
        string.Equals(environmentName, Environments.Staging, StringComparison.OrdinalIgnoreCase) &&
        configuration.GetValue<bool>("OwnershipTransfer:EnableRecovery") &&
        GuardedOwnershipTransferClient.Ready(configuration) &&
        GuardedOwnershipTransferClient.TransportConfigured(configuration);

    public static bool InitiationEnabled(IConfiguration configuration, string environmentName) =>
        InitiationReleased && RecoveryEnabled(configuration, environmentName) &&
        configuration.GetValue<bool>("OwnershipTransfer:EnableInitiation");
}
