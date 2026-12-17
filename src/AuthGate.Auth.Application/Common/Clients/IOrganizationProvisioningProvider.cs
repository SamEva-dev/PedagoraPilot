namespace AuthGate.Auth.Application.Common.Clients;

/// <summary>
/// Strategy implemented by each business application that owns organizations.
/// Adding a provider must not require changes to the orchestration services.
/// </summary>
public interface IOrganizationProvisioningProvider
{
    /// <summary>
    /// Stable technical key referenced by ClientApplications:Clients:*:ProvisioningProvider.
    /// </summary>
    string ProviderKey { get; }
    /// <summary>Provider implements operation-keyed creation and returns that key as the new organization ID.</summary>
    bool SupportsAdditionalOrganizations => false;

    Task<ApplicationOrganizationProvisioningResult?> ProvisionAsync(
        ClientApplicationDescriptor application,
        ApplicationOrganizationProvisioningRequest request,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default);

    Task<OrganizationVerificationResult> VerifyAsync(
        ClientApplicationDescriptor application,
        Guid organizationId,
        CancellationToken cancellationToken = default);
}

public sealed record ClientApplicationDescriptor
{
    public string ClientId { get; init; } = string.Empty;
    public string ApplicationCode { get; init; } = string.Empty;
    public bool RequiresOrganization { get; init; } = true;
    public bool AllowSelfRegistration { get; init; }
    public bool AllowAdditionalOrganizationEnrollment { get; init; }
    public string Audience { get; init; } = string.Empty;
    public string FrontendResetPasswordUrl { get; init; } = string.Empty;
    public string ProvisioningProvider { get; init; } = string.Empty;
    public string OrganizationApiBaseUrl { get; init; } = string.Empty;
    public string ProvisioningScope { get; init; } = string.Empty;
    public string MachineClientId { get; init; } = "authgate";
    public int TokenLifetimeMinutes { get; init; } = 2;
    public string? InitialRole { get; init; }
}
