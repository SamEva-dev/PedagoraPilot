using Itech.Security.AuthGate;
using Microsoft.AspNetCore.Authentication;
using PedagoraPilot.Api.Extensions;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace PedagoraPilot.Api.Controllers;

/// <summary>Fail-closed, audience-bound server-to-server lookup of effective permissions.</summary>
internal static class OidcEffectivePermissionGateway
{
    internal sealed record Result(
        bool Resolved,
        bool Denied,
        string[] Permissions,
        string[] ExplicitAllowOverrides,
        string[] ContextualScopes,
        bool SessionInvalid = false)
    {
        internal static Result Unavailable => new(false, false, [], [], []);
        internal static Result Forbidden => new(false, true, [], [], []);
    }

    internal static async Task<Result> ResolveAsync(HttpContext context, IConfiguration config,
        IHttpClientFactory factory, Guid subject, string applicationCode,
        Guid? organizationId, CancellationToken ct)
    {
        if (PedagoraSharedOidc.Enabled(config))
        {
            // The named scheme returns the original successful ticket, not the derived
            // AuthGateOidcBusiness principal. No fallback on denial or outage.
            var authentication = await context.AuthenticateAsync("AuthGateOidc");
            var settings = PedagoraSharedOidc.GetSettings(config);
            if (!authentication.Succeeded || authentication.Principal is null ||
                AuthGateTokenContext.Resolve(authentication.Principal, settings)?.UserId != subject)
                return Result.Forbidden;
            var client = context.RequestServices.GetRequiredService<AuthGateAuthorizationClient>();
            var result = await client.ResolvePermissionsAsync(authentication, settings,
                applicationCode, organizationId, version: 1, cancellationToken: ct);
            if (result.State == AuthGateAuthorizationState.Denied) return Result.Forbidden;
            if (result.State != AuthGateAuthorizationState.Resolved || result.Value is null)
                return Result.Unavailable;
            return new Result(true, false, result.Value.Permissions.ToArray(),
                result.Value.ExplicitAllowOverrides.ToArray(), result.Value.ContextualScopes.ToArray());
        }
        return await ResolveHttpAsync(context, config, factory, subject, applicationCode,
            organizationId, config["OidcApi:Issuer"], "api/oidc/permissions/effective" +
            (organizationId.HasValue ? "?organizationId=" + organizationId.Value.ToString("D") : ""), ct);
    }

    internal static Task<Result> ResolveLegacyAsync(HttpContext context, IConfiguration config,
        IHttpClientFactory factory, Guid subject, Guid organizationId, CancellationToken ct)
        => ResolveHttpAsync(context, config, factory, subject, "pedagora-pilot", organizationId,
            config["AuthGate:BaseUrl"], "api/auth/pedagora-pilot/permissions/effective", ct);

    private static async Task<Result> ResolveHttpAsync(HttpContext context, IConfiguration config,
        IHttpClientFactory factory, Guid subject, string applicationCode, Guid? organizationId,
        string? issuer, string path, CancellationToken ct)
    {
        var logger = context.RequestServices?.GetService<ILoggerFactory>()?.CreateLogger("LegacyPermissionAuthority");
        var rawAuthorization = context.Request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        string accessToken;
        if (rawAuthorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            accessToken = rawAuthorization[prefix.Length..].Trim();
        }
        else
        {
            // Query tokens only for authenticated SignalR hub endpoints.
            var isHub = context.Request.Path.StartsWithSegments(
                config["Realtime:HubPath"] ?? "/hubs/notifications", StringComparison.OrdinalIgnoreCase);
            if (!isHub) return Result.Forbidden;
            accessToken = context.Request.Query["access_token"].ToString();
        }
        return await ResolveHttpCredentialAsync(factory, subject, applicationCode, organizationId,
            issuer, path, accessToken, logger, context.TraceIdentifier, ct);
    }

    // Only the hub lease calls this overload, with an original successful, audience-bound ticket
    // and its matching credential. Never call it with a browser-supplied identity or tenant.
    internal static async Task<Result> ResolveRealtimeAsync(IServiceProvider services, IConfiguration config,
        AuthenticateResult ticket, string credential, bool oidc, Guid subject, Guid organizationId, CancellationToken ct)
    {
        if (!ticket.Succeeded || ticket.Principal is null || subject == Guid.Empty || organizationId == Guid.Empty)
            return Result.Forbidden;
        if (oidc && PedagoraSharedOidc.Enabled(config))
        {
            var settings = PedagoraSharedOidc.GetSettings(config);
            if (AuthGateTokenContext.Resolve(ticket.Principal, settings)?.UserId != subject ||
                !string.Equals(ticket.Properties?.GetTokenValue("access_token"), credential, StringComparison.Ordinal))
                return Result.Forbidden;
            var client = services.GetRequiredService<AuthGateAuthorizationClient>();
            var result = await client.ResolvePermissionsAsync(ticket, settings, "pedagora-pilot", organizationId,
                version: 1, cancellationToken: ct);
            if (result.State == AuthGateAuthorizationState.Denied) return Result.Forbidden;
            if (result.State != AuthGateAuthorizationState.Resolved || result.Value is null) return Result.Unavailable;
            return new Result(true, false, result.Value.Permissions.ToArray(),
                result.Value.ExplicitAllowOverrides.ToArray(), result.Value.ContextualScopes.ToArray());
        }
        return await ResolveHttpCredentialAsync(services.GetRequiredService<IHttpClientFactory>(), subject,
            "pedagora-pilot", organizationId, config[oidc ? "OidcApi:Issuer" : "AuthGate:BaseUrl"],
            oidc ? "api/oidc/permissions/effective?organizationId=" + organizationId.ToString("D") :
                "api/auth/pedagora-pilot/permissions/effective", credential,
            services.GetRequiredService<ILoggerFactory>().CreateLogger("LegacyPermissionAuthority"), "realtime", ct);
    }

    private static async Task<Result> ResolveHttpCredentialAsync(IHttpClientFactory factory, Guid subject,
        string applicationCode, Guid? organizationId, string? issuer, string path, string accessToken,
        ILogger? logger, string traceId, CancellationToken ct)
    {
        bool isLegacy = path.StartsWith("api/auth/", StringComparison.Ordinal);
        Result Unavailable(string reason, int? upstreamStatus = null, string? errorKind = null)
        {
            if (isLegacy)
                logger?.LogWarning("LEGACY_PERMISSION_AUTHORITY_UNAVAILABLE Reason={Reason} UpstreamStatus={UpstreamStatus} ErrorKind={ErrorKind} TraceId={TraceId}",
                        reason, upstreamStatus, errorKind, traceId);
            return Result.Unavailable;
        }
        if (!Uri.TryCreate(issuer, UriKind.Absolute, out var authority) ||
            authority.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(authority.UserInfo) ||
            !string.IsNullOrEmpty(authority.Query) ||
            !string.IsNullOrEmpty(authority.Fragment) || subject == Guid.Empty)
            return Unavailable("INVALID_AUTHORITY");

        if (string.IsNullOrWhiteSpace(accessToken) || accessToken.Length > 16 * 1024 ||
            accessToken.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == ','))
            return Result.Forbidden;
        // Do not forward a bearer token to redirects or caller-supplied URLs.
        var url = new Uri(isLegacy ? new Uri(authority.GetLeftPart(UriPartial.Authority) + "/") : authority, path);
        if (!string.Equals(url.GetLeftPart(UriPartial.Authority),
            authority.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
            return Unavailable("AUTHORITY_MISMATCH");
        using var message = new HttpRequestMessage(HttpMethod.Get, url);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        message.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        try
        {
            // The named HttpClient is configured with AllowAutoRedirect=false.
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            using var client = factory.CreateClient("AuthGateOidcPermissions");
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if (response.StatusCode == HttpStatusCode.Unauthorized && path.StartsWith("api/auth/", StringComparison.Ordinal))
                return Result.Forbidden with { SessionInvalid = true };
            if (isLegacy && response.StatusCode == HttpStatusCode.NotFound)
                return Unavailable("LEGACY_ENDPOINT_NOT_FOUND", (int)response.StatusCode);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.NotFound)
                return Result.Forbidden;
            const int maximumResponseBytes = 64 * 1024;
            if (response.StatusCode != HttpStatusCode.OK ||
                response.Content.Headers.ContentLength is > maximumResponseBytes ||
                !string.Equals(response.Content.Headers.ContentType?.MediaType,
                    "application/json", StringComparison.OrdinalIgnoreCase))
                return Unavailable("UPSTREAM_RESPONSE_INVALID", (int)response.StatusCode);

            // A chunked response need not declare Content-Length. Parse only after a
            // strict limit has been enforced on the bytes actually received.
            await using var stream = await response.Content.ReadAsStreamAsync(budget.Token);
            using var bounded = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(), budget.Token)) != 0)
            {
                if (bounded.Length + read > maximumResponseBytes) return Unavailable("RESPONSE_TOO_LARGE");
                bounded.Write(buffer, 0, read);
            }
            using var json = JsonDocument.Parse(bounded.ToArray(),
                new JsonDocumentOptions { MaxDepth = 12 });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1) ||
                !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var contractVersion) || contractVersion != 1)
                return Unavailable("RESPONSE_CONTRACT_INVALID");
            if (!root.TryGetProperty("subject", out var incomingSubject) ||
                !Guid.TryParse(incomingSubject.GetString(), out var returnedSubject) || returnedSubject != subject ||
                !root.TryGetProperty("applicationCode", out var incomingApp) ||
                !string.Equals(incomingApp.GetString(), applicationCode, StringComparison.OrdinalIgnoreCase) ||
                !root.TryGetProperty("organizationId", out var incomingOrg) ||
                (organizationId.HasValue != (incomingOrg.ValueKind != JsonValueKind.Null)) ||
                (organizationId.HasValue && (!Guid.TryParse(incomingOrg.GetString(), out var returnedOrg) ||
                    returnedOrg != organizationId.Value)) ||
                !root.TryGetProperty("permissionsResolved", out var resolved) || resolved.ValueKind != JsonValueKind.True)
                return Unavailable("RESPONSE_CONTRACT_INVALID");
            var permissions = ReadCodes(root, "permissions");
            var explicitAllows = ReadCodes(root, "explicitAllowOverrides");
            // AuthGate emits these only from verified, active ProductScopeAssignments.
            // They remain separate from the ordinary permission catalog.
            var contextualScopes = ReadCodes(root, "contextualScopes");
            // An override must be present in the effective permission list.
            if (explicitAllows.Except(permissions, StringComparer.OrdinalIgnoreCase).Any())
                return Unavailable("RESPONSE_CONTRACT_INVALID");
            return new Result(true, false, permissions, explicitAllows, contextualScopes);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or IOException)
        {
            return Unavailable("TRANSPORT_OR_JSON_FAILURE", errorKind: ex is HttpRequestException httpError
                ? httpError.HttpRequestError.ToString() : ex.GetType().Name);
        }
    }

    private static string[] ReadCodes(JsonElement root, string field)
    {
        if (!root.TryGetProperty(field, out var list) || list.ValueKind != JsonValueKind.Array ||
            list.GetArrayLength() > 2048) throw new JsonException("Invalid permission list.");
        var values = new List<string>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 256 } code)
                throw new JsonException("Invalid permission code.");
            values.Add(code);
        }
        return values.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
