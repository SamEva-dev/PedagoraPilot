namespace AuthGate.Auth.Infrastructure.Options;

public sealed class ClientApplicationsOptions
{
    public const string SectionName = "ClientApplications";

    public Dictionary<string, ClientApplicationOptions> Clients { get; set; }
        = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ClientApplicationOptions
{
    public bool Enabled { get; set; } = true;
    public string ApplicationCode { get; set; } = string.Empty;

    /// <summary>
    /// When true, AuthGate refuses to issue a normal application token without an
    /// organization context. Consumer applications can set this to false.
    /// </summary>
    public bool RequiresOrganization { get; set; } = true;

    /// <summary>
    /// Allows a public client to create an application membership through the
    /// generic self-service registration endpoint. Disabled by default so that
    /// administrative clients cannot accidentally become open-registration apps.
    /// </summary>
    public bool AllowSelfRegistration { get; set; } = false;

    /// <summary>Explicit opt-in to operation-keyed, additional organization enrollment for active identities.</summary>
    public bool AllowAdditionalOrganizationEnrollment { get; set; }

    /// <summary>
    /// Strategy key. Null/empty means that this client authenticates through AuthGate
    /// but cannot create or verify a business organization.
    /// </summary>
    public string? ProvisioningProvider { get; set; }

    public string OrganizationApiBaseUrl { get; set; } = string.Empty;
    public string Audience { get; set; } = string.Empty;
    public string FrontendResetPasswordUrl { get; set; } = string.Empty;
    public string ProvisioningScope { get; set; } = string.Empty;
    public string MachineClientId { get; set; } = "authgate";
    public int TokenLifetimeMinutes { get; set; } = 2;
    public string? InitialRole { get; set; }
}
