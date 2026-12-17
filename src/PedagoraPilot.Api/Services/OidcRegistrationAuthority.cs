using Itech.Security.AuthGate;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using PedagoraPilot.Security.Contracts;

namespace PedagoraPilot.Api.Services;

public sealed record OidcRegistrationPolicy(string NextStep, bool RegistrationAllowed, bool RequiresOrganization, bool PersonalRegistrationAllowed = false, bool OrganizationEnrollmentEnabled = false, string? ProvisioningState = null, Guid? OperationId = null)
{
    public bool CanCreate => NextStep == "PartielRegisterApplication" && RegistrationAllowed && RequiresOrganization;
    public bool CanCreatePersonal => CanCreate || NextStep == "Bootstrap" && RequiresOrganization && PersonalRegistrationAllowed;
    public bool CanResume => RequiresOrganization && (CanCreate || NextStep == "Bootstrap");
}
public sealed record OidcVerifiedIdentity(Guid Subject, string Email, string DisplayName, string? Phone = null);
public sealed class OidcRegistrationAuthorityException(int status, string? code = null) : Exception("AuthGate registration authority rejected the operation.")
{
    public int Status { get; } = status;
    public string? Code { get; } = code;
}

/// <summary>AuthGate owns identity and generic application access. No business data is written to its database.</summary>
public sealed class OidcRegistrationAuthority(IConfiguration configuration, IHttpClientFactory clients)
{
    public bool Configured => !string.IsNullOrWhiteSpace(configuration["OidcApi:RegistrationInternalApiKey"]) &&
        configuration["OidcApi:RegistrationInternalApiKey"]!.Length >= 32;

    public async Task<OidcRegistrationPolicy> GetPolicyAsync(string token, CancellationToken ct)
    {
        using var json = await SendAsync("api/oidc/registration/context", token, null, ct);
        var root = json.RootElement;
        try { return new(root.GetProperty("nextStep").GetString()!, root.GetProperty("registrationAllowed").GetBoolean(),
            root.GetProperty("requiresOrganization").GetBoolean(),
            root.TryGetProperty("personalRegistrationAllowed", out var personal) && personal.ValueKind == JsonValueKind.True,
            root.TryGetProperty("organizationEnrollmentEnabled", out var enabled) && enabled.ValueKind == JsonValueKind.True,
            root.TryGetProperty("provisioningState", out var state) && state.ValueKind == JsonValueKind.String ? state.GetString() : null,
            root.TryGetProperty("operationId", out var operation) && operation.ValueKind == JsonValueKind.String && operation.TryGetGuid(out var id) ? id : null); }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException) { throw Unavailable(); }
    }

    public Task<JsonDocument> AdditionalStateAsync(string token, CancellationToken ct) =>
        SendAsync("api/oidc/registration/context", token, null, ct);

    public async Task<Guid> EnrollAsync(string token, string name, CancellationToken ct, Guid? additionalRequestId = null)
    {
        using var json = await SendAsync("api/oidc/registration/organization-enroll", token,
            additionalRequestId.HasValue ? new { organizationName = name, phone = (string?)null, additionalRequestId } : (object)new { organizationName = name, phone = (string?)null }, ct);
        var root = json.RootElement;
        if (!root.TryGetProperty("operationId", out var id) || !id.TryGetGuid(out var operationId) || operationId == Guid.Empty ||
            !root.TryGetProperty("status", out var status) || status.GetString() != "pending_provisioning") throw Unavailable();
        return operationId;
    }

    public async Task<OidcVerifiedIdentity> GetIdentityAsync(Guid subject, string token, CancellationToken ct)
    {
        using var json = await SendAsync("api/oidc/registration/verified-identity", token, null, ct);
        var root = json.RootElement;
        try
        {
            if (!root.GetProperty("subject").TryGetGuid(out var returned) || returned != subject ||
                root.GetProperty("audience").GetString() != "api://pedagora-pilot") throw new OidcRegistrationAuthorityException(403);
            var email = root.GetProperty("email").GetString()?.Trim();
            var name = root.GetProperty("displayName").GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(email) || email.Length > 200 || string.IsNullOrWhiteSpace(name) || name.Length > 512)
                throw new OidcRegistrationAuthorityException(409);
            var phone = root.TryGetProperty("phoneNumber", out var phoneProperty) && phoneProperty.ValueKind == JsonValueKind.String
                ? phoneProperty.GetString()?.Trim() : null;
            if (phone is { Length: > 40 } || string.IsNullOrWhiteSpace(phone)) phone = null;
            return new(subject, email, name, phone);
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException) { throw Unavailable(); }
    }

    public Task EnsureOwnerAsync(OidcVerifiedIdentity identity, Guid organizationId, CancellationToken ct) =>
        EnsureMembershipAsync(identity, organizationId, PedagoraPilotRoleCodes.OrganizationAdministrator, ct);

    private async Task EnsureMembershipAsync(OidcVerifiedIdentity identity, Guid organizationId, string role, CancellationToken ct)
    {
        if (!Configured || organizationId == Guid.Empty) throw Unavailable();
        // Fixed application, server-derived role and exact verified subject.
        // Never accept a password, application, organization identifier or role from the browser.
        var payload = new
        {
            appId = "pedagora-pilot-web", organizationId, email = identity.Email,
            firstName = identity.DisplayName[..Math.Min(identity.DisplayName.Length, 100)], lastName = identity.DisplayName[..Math.Min(identity.DisplayName.Length, 100)],
            role, initialPassword = (string?)null,
            emailConfirmed = true, requirePasswordChange = false, rejectExistingIdentity = false,
            expectedOidcSubject = identity.Subject, reactivateRevokedMembership = false, authorizationVersion = 1
        };
        using var json = await SendAsync("internal/application-access/ensure", null, payload, ct);
        var root = json.RootElement;
        try
        {
            if (!root.GetProperty("userId").TryGetGuid(out var subject) || subject != identity.Subject ||
                !root.GetProperty("organizationId").TryGetGuid(out var org) || org != organizationId ||
                root.GetProperty("applicationCode").GetString() != "pedagora-pilot" ||
                root.GetProperty("clientId").GetString() != "pedagora-pilot-web" ||
                !root.GetProperty("accessActive").GetBoolean()) throw Unavailable();
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException) { throw Unavailable(); }
    }

    private async Task<JsonDocument> SendAsync(string path, string? token, object? payload, CancellationToken ct)
    {
        var issuer = configuration["OidcApi:Issuer"];
        if (!Uri.TryCreate(issuer, UriKind.Absolute, out var authority) || authority.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(authority.UserInfo) || !string.IsNullOrEmpty(authority.Query) ||
            !string.IsNullOrEmpty(authority.Fragment) || authority.AbsolutePath != "/") throw Unavailable();
        using var message = new HttpRequestMessage(payload is null ? HttpMethod.Get : HttpMethod.Post, new Uri(authority, path));
        if (token is not null) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        else
        {
            if (!Configured) throw Unavailable();
            message.Headers.Add("X-Internal-Api-Key", configuration["OidcApi:RegistrationInternalApiKey"]!);
        }
        if (payload is not null) message.Content = JsonContent.Create(payload);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var cancellation = deadline.Token;
        try
        {
            var shared = configuration.GetValue<bool>("OidcApi:UseSharedRegistrationTransport");
            using var client = shared ? null : clients.CreateClient("AuthGateOidcPermissions");
            using var response = shared
                ? await AuthGateRegistrationTransport.SendAsync(clients, authority, path, token,
                    token is null ? configuration["OidcApi:RegistrationInternalApiKey"] : null, payload, cancellation)
                : await client!.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellation);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new OidcRegistrationAuthorityException(token is not null ? 403 : 503);
            var conflict = response.StatusCode == HttpStatusCode.Conflict;
            if (conflict && (token is null || payload is null)) throw new OidcRegistrationAuthorityException(409);
            if ((!conflict && response.StatusCode != HttpStatusCode.OK &&
                 !(token is not null && payload is not null && response.StatusCode == HttpStatusCode.Accepted)) ||
                response.Content.Headers.ContentLength is > 16384 ||
                !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                throw Unavailable();
            await using var input = await response.Content.ReadAsStreamAsync(cancellation);
            using var buffer = new MemoryStream();
            var bytes = new byte[4096];
            int read;
            while ((read = await input.ReadAsync(bytes.AsMemory(), cancellation)) != 0)
            {
                if (buffer.Length + read > 16384) throw Unavailable();
                buffer.Write(bytes, 0, read);
            }
            var document = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 12 });
            if (!conflict) return document;
            using (document)
            {
                var code = document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() : null;
                throw new OidcRegistrationAuthorityException(409,
                    code is "APPLICATION_ENROLLMENT_RECENT_AUTH_REQUIRED" or "APPLICATION_ENROLLMENT_MFA_PROOF_REQUIRED" ? code : null);
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException ||
            e is OperationCanceledException && !ct.IsCancellationRequested) { throw Unavailable(); }
    }
    private static OidcRegistrationAuthorityException Unavailable() => new(503);
}
