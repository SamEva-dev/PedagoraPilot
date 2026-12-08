using Itech.Security.AuthGate;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Domain.Access;
using PedagoraPilot.Domain.Identifiers;

namespace PedagoraPilot.Api.Authorization;

internal sealed class ScopedOwnershipTransferRecoverySteps(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IConfiguration configuration) : IOwnershipTransferRecoverySteps
{
    public async Task<OwnershipTransferIntent?> LoadAsync(Guid organizationId, OwnershipTransferId id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IOwnershipTransferIntentRepository>().GetAsync(organizationId, id, false, ct);
    }

    public async Task<bool> ReservationIntactAsync(OwnershipTransferIntent intent, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<OwnershipTransferLocalTransaction>().ReservationIntactAsync(intent, ct);
    }

    public Task<OwnershipTransferRemoteResult> SendAsync(OwnershipTransferIntent intent, CancellationToken ct) =>
        GuardedOwnershipTransferClient.SendAsync(clients, configuration, intent, ct);

    public async Task<bool> RecordReceiptAsync(OwnershipTransferIntent intent, OwnershipTransferReceipt receipt, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<OwnershipTransferLocalTransaction>()
            .RecordReceiptAsync(intent.OrganizationId, intent.Id, receipt, ct);
    }

    public async Task<OidcAccessDirectory.Directory?> ReadLiveAsync(OwnershipTransferIntent intent, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await OidcAccessDirectory.ReadAsync(clients, configuration,
            scope.ServiceProvider.GetRequiredService<AuthGateServiceClient>(), intent.OrganizationId,
            intent.TargetId, 1, 100, intent.ActorId.ToString("D"), ct);
    }

    public async Task<OidcAccessDirectory.Directory?> ReadOriginalAsync(OwnershipTransferIntent intent, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await OidcAccessDirectory.ReadAsync(clients, configuration,
            scope.ServiceProvider.GetRequiredService<AuthGateServiceClient>(), intent.OrganizationId,
            intent.ActorId, 1, 100, intent.TargetId.ToString("D"), ct);
    }

    public async Task<bool> RestoreAsync(OwnershipTransferIntent intent, OwnershipTransferCancellation decision, OidcAccessDirectory.Directory evidence, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<OwnershipTransferLocalTransaction>()
            .RestoreAsync(intent.OrganizationId, intent.Id, decision, evidence, ct);
    }

    public async Task<bool> CompleteAsync(OwnershipTransferIntent intent, OidcAccessDirectory.Directory evidence, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<OwnershipTransferLocalTransaction>()
            .CompleteAsync(intent.OrganizationId, intent.Id, evidence, ct);
    }
}
