using AuthGate.Auth.Application.Common.Clients;
using AuthGate.Auth.Application.Common.Interfaces;
using Microsoft.Extensions.Logging;

namespace AuthGate.Auth.Infrastructure.Services.Provisioning;

/// <summary>
/// Generic HTTP organization provisioning for clients using the standard
/// organization provisioning request contract.
/// </summary>
public class StandardOrganizationProvisioningProvider
    : HttpOrganizationProvisioningProviderBase
{
    public const string Key = "standard-http";

    public StandardOrganizationProvisioningProvider(
        IHttpClientFactory httpClientFactory,
        IJwtService jwtService,
        ILogger<StandardOrganizationProvisioningProvider> logger)
        : base(httpClientFactory, jwtService, logger)
    {
    }

    protected StandardOrganizationProvisioningProvider(
        IHttpClientFactory httpClientFactory,
        IJwtService jwtService,
        ILogger logger)
        : base(httpClientFactory, jwtService, logger)
    {
    }

    public override string ProviderKey => Key;
    public override bool SupportsAdditionalOrganizations => true;

    protected override object CreateProvisioningPayload(
        ApplicationOrganizationProvisioningRequest request) =>
        request.AdditionalProvisioningOperationId.HasValue ?
        new
        {
            externalUserId = request.OwnerUserId,
            additionalProvisioningOperationId = request.AdditionalProvisioningOperationId,
            legalName = request.OrganizationName,
            countryCode = request.CountryCode,
            owner = new
            {
                firstName = request.FirstName,
                lastName = request.LastName,
                email = request.OwnerEmail,
                phone = request.OrganizationPhone
            }
        } : (object)new
        {
            externalUserId = request.OwnerUserId,
            legalName = request.OrganizationName,
            countryCode = request.CountryCode,
            owner = new
            {
                firstName = request.FirstName,
                lastName = request.LastName,
                email = request.OwnerEmail,
                phone = request.OrganizationPhone
            }
        };


    protected override string CreateIdempotencyKey(
        ClientApplicationDescriptor application,
        ApplicationOrganizationProvisioningRequest request)
    {
        // Per-attempt HTTP idempotency. The target service owns durable
        // business deduplication across separate registration attempts.
        return Guid.NewGuid().ToString("D");
    }

    protected override bool IsLoginAllowedStatus(string? status) =>
        status is not null &&
        (status.Equals("Draft", StringComparison.OrdinalIgnoreCase) ||
         status.Equals("Active", StringComparison.OrdinalIgnoreCase) ||
         status.Equals("Restricted", StringComparison.OrdinalIgnoreCase));
}
