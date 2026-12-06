using Itech.Security.AuthGate;
using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace PedagoraPilot.Api.Extensions;

/// <summary>Product composition only; token and session validation remain in Itech.Security.AuthGate.</summary>
public static class PedagoraSharedOidc
{
    public static bool Enabled(IConfiguration configuration) =>
        configuration.GetValue<bool>("OidcApi:Enabled") &&
        configuration.GetValue<bool>("OidcApi:UseSharedAuthGate");

    public static AuthGateOidcSettings GetSettings(IConfiguration configuration)
    {
        var settings = new AuthGateOidcSettings(
            configuration["OidcApi:Issuer"] ?? string.Empty,
            configuration["OidcApi:Audience"] ?? string.Empty,
            configuration["OidcApi:ClientId"] ?? string.Empty,
            AllowMissingClientBinding: false,
            SessionTimeoutSeconds: configuration.GetValue("OidcApi:SessionTimeoutSeconds", 5))
        {
            CoalesceConcurrentSessionChecks = configuration.GetValue<bool>("OidcApi:CoalesceConcurrentSessionChecks"),
            DistinguishSessionUnavailable = configuration.GetValue<bool>("OidcApi:DistinguishSessionUnavailable")
        };
        settings.Validate();
        if (!string.Equals(settings.Audience, "api://pedagora-pilot", StringComparison.Ordinal) ||
            !string.Equals(settings.ClientId, "pedagora-pilot-web", StringComparison.Ordinal))
            throw new InvalidOperationException("OIDC resource and client must match this application.");
        return settings;
    }

    public static Task ReadHubCredential(MessageReceivedContext context, IConfiguration configuration)
    {
        var path = context.Request.Path.Value;
        var hub = configuration["Realtime:HubPath"] ?? "/hubs/notifications";
        var isHub = string.Equals(path, hub, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(path, hub.TrimEnd('/') + "/negotiate", StringComparison.OrdinalIgnoreCase);
        if (!isHub) return Task.CompletedTask; // Query credentials never authenticate normal API routes.
        var query = context.Request.Query["access_token"];
        if (query.Count == 0) return Task.CompletedTask;
        var token = query.ToString();
        var headers = context.Request.Headers.Authorization;
        if (query.Count != 1 || string.IsNullOrWhiteSpace(token) || token.Length > 16 * 1024 ||
            token.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
            (headers.Count > 0 && (headers.Count != 1 ||
                !headers.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(headers.ToString()["Bearer ".Length..].Trim(), token, StringComparison.Ordinal))))
        {
            context.Fail("Invalid or conflicting hub credentials.");
            return Task.CompletedTask;
        }
        context.Token = token;
        return Task.CompletedTask;
    }
}
