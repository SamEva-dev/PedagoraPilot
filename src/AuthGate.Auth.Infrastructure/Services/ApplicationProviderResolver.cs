using AuthGate.Auth.Application.Common.Clients;
using AuthGate.Auth.Application.Common.Clients.Exceptions;
using AuthGate.Auth.Infrastructure.Options;
using AuthGate.Auth.Infrastructure.Services.Provisioning;
using Microsoft.Extensions.Options;

namespace AuthGate.Auth.Infrastructure.Services;

public sealed class ApplicationProviderResolver : IApplicationProviderResolver
{
    private readonly IOptionsMonitor<ClientApplicationsOptions> _options;
    private readonly IReadOnlyDictionary<string, IOrganizationProvisioningProvider> _providers;

    public ApplicationProviderResolver(
        IOptionsMonitor<ClientApplicationsOptions> options,
        IEnumerable<IOrganizationProvisioningProvider> providers)
    {
        _options = options;

        var providerArray = providers.ToArray();
        var duplicate = providerArray
            .GroupBy(x => x.ProviderKey, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1);

        if (duplicate is not null)
        {
            throw new InvalidOperationException(
                $"More than one organization provisioning provider is registered with key '{duplicate.Key}'.");
        }

        _providers = providerArray.ToDictionary(
            x => x.ProviderKey,
            StringComparer.OrdinalIgnoreCase);
    }

    public ClientApplicationDescriptor ResolveApplication(string clientId)
    {
        var normalizedClientId = NormalizeClientId(clientId);

        if (string.IsNullOrWhiteSpace(normalizedClientId) ||
            !_options.CurrentValue.Clients.TryGetValue(normalizedClientId, out var options) ||
            !options.Enabled)
        {
            throw new UnsupportedClientApplicationException(clientId);
        }

        return new ClientApplicationDescriptor
        {
            ClientId = normalizedClientId,
            ApplicationCode = options.ApplicationCode.Trim().ToLowerInvariant(),
            RequiresOrganization = options.RequiresOrganization,
            AllowSelfRegistration = options.AllowSelfRegistration,
            AllowAdditionalOrganizationEnrollment = options.AllowAdditionalOrganizationEnrollment,
            Audience = options.Audience,
            FrontendResetPasswordUrl = options.FrontendResetPasswordUrl,
            ProvisioningProvider = options.ProvisioningProvider?.Trim() ?? string.Empty,
            OrganizationApiBaseUrl = options.OrganizationApiBaseUrl,
            ProvisioningScope = options.ProvisioningScope,
            MachineClientId = options.MachineClientId,
            TokenLifetimeMinutes = options.TokenLifetimeMinutes,
            InitialRole = options.InitialRole
        };
    }

    private static string? NormalizeClientId(string? clientId)
    {
        var normalized = clientId?.Trim();

        if (string.IsNullOrWhiteSpace(normalized))
            return normalized;

        return normalized.ToLowerInvariant() switch
        {
            "manager" => "accessmanager-admin",
            "accessmanager" => "accessmanager-admin",
            "manager-admin" => "accessmanager-admin",
            "accessmanager-admin" => "accessmanager-admin",
            _ => normalized
        };
    }

    public IOrganizationProvisioningProvider ResolveOrganizationProvider(string clientId)
    {
        var application = ResolveApplication(clientId);

        if (string.IsNullOrWhiteSpace(application.ProvisioningProvider))
            throw new ProvisioningNotSupportedException(application.ClientId);

        if (!_providers.TryGetValue(application.ProvisioningProvider, out var provider) &&
            !_providers.TryGetValue(ProvisioningProviderKeyCompatibility.Canonicalize(application.ProvisioningProvider), out provider))
        {
            throw new ProvisioningProviderNotRegisteredException(
                application.ClientId,
                application.ProvisioningProvider);
        }

        return provider;
    }
}
