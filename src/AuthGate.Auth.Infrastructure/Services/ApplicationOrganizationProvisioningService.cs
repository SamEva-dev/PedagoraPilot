using AuthGate.Auth.Application.Common.Clients;

namespace AuthGate.Auth.Infrastructure.Services;

/// <summary>
/// Application-level orchestration. It deliberately contains no product-specific condition.
/// </summary>
public sealed class ApplicationOrganizationProvisioningService
    : IApplicationOrganizationProvisioningService
{
    private readonly IApplicationProviderResolver _resolver;

    public ApplicationOrganizationProvisioningService(
        IApplicationProviderResolver resolver)
    {
        _resolver = resolver;
    }

    public Task<ApplicationOrganizationProvisioningResult?> ProvisionAsync(
        ApplicationOrganizationProvisioningRequest request,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        var application = _resolver.ResolveApplication(request.ClientId);
        var provider = _resolver.ResolveOrganizationProvider(request.ClientId);
        if (request.AdditionalProvisioningOperationId is Guid operationId)
        {
            if (operationId == Guid.Empty || !application.AllowAdditionalOrganizationEnrollment ||
                !application.RequiresOrganization || !provider.SupportsAdditionalOrganizations)
                throw new InvalidOperationException("ADDITIONAL_ORGANIZATION_PROVISIONING_NOT_SUPPORTED");
            if (!string.IsNullOrWhiteSpace(idempotencyKey) &&
                (!Guid.TryParse(idempotencyKey, out var supplied) || supplied != operationId))
                throw new InvalidOperationException("ADDITIONAL_ORGANIZATION_OPERATION_KEY_MISMATCH");
            idempotencyKey = operationId.ToString("D");
        }

        return provider.ProvisionAsync(
            application,
            request,
            idempotencyKey,
            cancellationToken);
    }
}
