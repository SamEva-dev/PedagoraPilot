using Microsoft.Extensions.Configuration;

namespace AuthGate.Auth.Application.Common.Clients;

/// <summary>Resolves authorization configuration from registered clients. Client keys are the canonical IDs.
/// Shared application policies must agree across explicitly configured clients. Legacy keys remain fallback only.</summary>
public static class ClientAuthorizationConfiguration
{
    public static IConfigurationSection[] EnabledClients(IConfiguration configuration, string applicationCode) =>
        configuration.GetSection("ClientApplications:Clients").GetChildren()
            .Where(c => c.GetValue<bool>("Enabled") &&
                string.Equals(c["ApplicationCode"]?.Trim(), applicationCode, StringComparison.OrdinalIgnoreCase))
            .ToArray();

    public static string? SharedValue(IConfiguration configuration, string applicationCode, string name,
        string? legacyValue, StringComparer? comparer = null)
    {
        var values = EnabledClients(configuration, applicationCode)
            .Select(c => c.GetSection("Authorization")[name]).Where(v => v is not null)
            .Select(v => v!.Trim()).ToArray();
        if (values.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException("AUTH_CLIENT_AUTHORIZATION_VALUE_REQUIRED");
        var distinct = values.Distinct(comparer ?? StringComparer.Ordinal).ToArray();
        if (distinct.Length > 1)
            throw new InvalidOperationException("AUTH_CLIENT_AUTHORIZATION_POLICY_CONFLICT");
        return distinct.Length == 1 ? distinct[0] : legacyValue;
    }

    public static bool SharedBoolean(IConfiguration configuration, string applicationCode, string name, bool fallback)
    {
        var value = SharedValue(configuration, applicationCode, name, null, StringComparer.OrdinalIgnoreCase);
        if (value is null) return fallback;
        return bool.TryParse(value, out var enabled) ? enabled :
            throw new InvalidOperationException("AUTH_CLIENT_AUTHORIZATION_FLAG_INVALID");
    }

    public static string? RequiredInitialRole(IConfiguration configuration, string applicationCode) =>
        SharedValue(configuration, applicationCode, "RequiredInitialRole",
            configuration[$"ApplicationInitialRoles:RequiredByApplicationCode:{applicationCode}"]?.Trim(),
            StringComparer.OrdinalIgnoreCase);

    public static void Validate(IConfiguration configuration)
    {
        var codes = configuration.GetSection("ClientApplications:Clients").GetChildren()
            .Where(c => c.GetValue<bool>("Enabled") && c.GetSection("Authorization").Exists())
            .Select(c => c["ApplicationCode"]?.Trim())
            .Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var code in codes)
        {
            _ = ApplicationScopeClaimPolicy.Resolve(configuration, code);
            _ = ApplicationAccessPolicy.Resolve(configuration, code);
            var expected = RequiredInitialRole(configuration, code);
            if (!string.IsNullOrWhiteSpace(expected))
                foreach (var client in EnabledClients(configuration, code)
                    .Where(c => c.GetValue<bool>("RequiresOrganization") &&
                        (c.GetValue<bool>("AllowSelfRegistration") || c.GetValue<bool>("AllowAdditionalOrganizationEnrollment"))))
                    if (!string.Equals(expected, client["InitialRole"]?.Trim(), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("AUTH_INITIAL_ROLE_POLICY_MISMATCH");
        }
    }
}
