namespace AuthGate.Auth.Application.Common.Clients;

public interface IApplicationOrganizationProvisioningService
{
    Task<ApplicationOrganizationProvisioningResult?> ProvisionAsync(
        ApplicationOrganizationProvisioningRequest request,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default);
}

public sealed record ApplicationOrganizationProvisioningRequest
{
    public string ClientId { get; init; } = string.Empty;
    public Guid OwnerUserId { get; init; }
    public Guid? AdditionalProvisioningOperationId { get; init; }
    public string OwnerEmail { get; init; } = string.Empty;
    public string FirstName { get; init; } = string.Empty;
    public string LastName { get; init; } = string.Empty;
    public string OrganizationName { get; init; } = string.Empty;
    public string? OrganizationPhone { get; init; }
    public string CountryCode { get; init; } = "FR";
}

public sealed record ApplicationOrganizationProvisioningResult
{
    public Guid OrganizationId { get; init; }
    public string? Code { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Status { get; init; }
}
