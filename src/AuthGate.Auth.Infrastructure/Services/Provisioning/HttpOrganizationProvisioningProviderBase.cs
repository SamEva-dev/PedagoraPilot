using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AuthGate.Auth.Application.Common.Clients;
using AuthGate.Auth.Application.Common.Interfaces;
using Microsoft.Extensions.Logging;
using Polly.Timeout;

namespace AuthGate.Auth.Infrastructure.Services.Provisioning;

public abstract class HttpOrganizationProvisioningProviderBase
    : IOrganizationProvisioningProvider
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IJwtService _jwtService;
    private readonly ILogger _logger;

    protected HttpOrganizationProvisioningProviderBase(
        IHttpClientFactory httpClientFactory,
        IJwtService jwtService,
        ILogger logger)
    {
        _httpClientFactory = httpClientFactory;
        _jwtService = jwtService;
        _logger = logger;
    }

    public abstract string ProviderKey { get; }
    public virtual bool SupportsAdditionalOrganizations => false;

    protected abstract object CreateProvisioningPayload(
        ApplicationOrganizationProvisioningRequest request);

    public async Task<ApplicationOrganizationProvisioningResult?> ProvisionAsync(
        ClientApplicationDescriptor application,
        ApplicationOrganizationProvisioningRequest request,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        var client = CreateClient(application, "OrganizationProvisioningProvider");
        var token = CreateMachineToken(application);
        LogMachineTokenMetadata(application, token);

        using var message = new HttpRequestMessage(
            HttpMethod.Post,
            "api/provisioning/organizations")
        {
            Content = JsonContent.Create(CreateProvisioningPayload(request))
        };

        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var effectiveIdempotencyKey = string.IsNullOrWhiteSpace(idempotencyKey)
            ? CreateIdempotencyKey(application, request)
            : idempotencyKey.Trim();

        message.Headers.TryAddWithoutValidation(
            "Idempotency-Key",
            effectiveIdempotencyKey);

        using var response = await client.SendAsync(
            message,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError(
                "Organization provisioning failed. ClientId={ClientId} Provider={Provider} Status={Status}",
                application.ClientId, ProviderKey, (int)response.StatusCode);

            throw new HttpRequestException(
                $"Organization provisioning failed for client '{application.ClientId}' " +
                $"through provider '{ProviderKey}'. Status={(int)response.StatusCode}.",
                null, response.StatusCode);
        }

        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(cancellationToken));
        var root = document.RootElement;

        var organizationId = ReadGuid(root, "organizationId", "id");
        if (organizationId == Guid.Empty)
            throw new HttpRequestException("Provisioning response does not contain an organization id.");

        return new ApplicationOrganizationProvisioningResult
        {
            OrganizationId = organizationId,
            Code = ReadString(root, "code"),
            Name = ReadString(root, "name", "legalName") ?? request.OrganizationName,
            Status = ReadString(root, "status")
        };
    }

    public async Task<OrganizationVerificationResult> VerifyAsync(
        ClientApplicationDescriptor application,
        Guid organizationId,
        CancellationToken cancellationToken = default)
    {
        if (organizationId == Guid.Empty)
        {
            return new OrganizationVerificationResult(
                Exists: false,
                IsActive: false,
                OrganizationName: null,
                ErrorCode: "organization.invalid_id");
        }

        var client = CreateClient(application, "OrganizationVerificationProvider");
        var token = CreateMachineToken(application);

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"api/provisioning/organizations/{organizationId:D}");

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
        }
        catch (Exception exception) when (
            !cancellationToken.IsCancellationRequested
            && exception is (TimeoutRejectedException
                or HttpRequestException
                or TaskCanceledException))
        {
            _logger.LogWarning(
                exception,
                "Organization verification provider unavailable. ClientId={ClientId} Provider={Provider} OrganizationId={OrganizationId}",
                application.ClientId,
                ProviderKey,
                organizationId);

            return new OrganizationVerificationResult(
                Exists: false,
                IsActive: false,
                OrganizationName: null,
                ErrorCode: "provider.unavailable");
        }

        using (response)
        {

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new OrganizationVerificationResult(
                Exists: false,
                IsActive: false,
                OrganizationName: null,
                ErrorCode: "organization.not_found");
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _logger.LogError(
                "Organization verification refused. ClientId={ClientId} Provider={Provider} Status={Status}",
                application.ClientId, ProviderKey, (int)response.StatusCode);

            return new OrganizationVerificationResult(
                Exists: false,
                IsActive: false,
                OrganizationName: null,
                ErrorCode: "organization.verification_forbidden");
        }

        if (!response.IsSuccessStatusCode)
        {
            var isTransientFailure =
                response.StatusCode == HttpStatusCode.RequestTimeout
                || response.StatusCode == HttpStatusCode.TooManyRequests
                || (int)response.StatusCode >= 500;

            _logger.LogWarning(
                "Organization verification failed. ClientId={ClientId} Provider={Provider} OrganizationId={OrganizationId} Status={Status} Transient={Transient}",
                application.ClientId,
                ProviderKey,
                organizationId,
                (int)response.StatusCode,
                isTransientFailure);

            return new OrganizationVerificationResult(
                Exists: false,
                IsActive: false,
                OrganizationName: null,
                ErrorCode: isTransientFailure
                    ? "provider.unavailable"
                    : "organization.verification_failed");
        }

        var payload = await response.Content.ReadFromJsonAsync<OrganizationVerificationPayload>(
            cancellationToken: cancellationToken);

        if (payload is null)
            throw new HttpRequestException("Organization verification endpoint returned an empty response.");

        var isActive = payload.IsActive ?? IsLoginAllowedStatus(payload.Status);

        return new OrganizationVerificationResult(
            Exists: true,
            IsActive: isActive,
            OrganizationName: payload.Name,
            ErrorCode: isActive ? null : "organization.inactive");
        }
    }

    protected virtual bool IsLoginAllowedStatus(string? status) =>
        string.Equals(status, "Active", StringComparison.OrdinalIgnoreCase);

    private HttpClient CreateClient(ClientApplicationDescriptor application, string clientName)
    {
        var client = _httpClientFactory.CreateClient(clientName);
        client.BaseAddress = new Uri(application.OrganizationApiBaseUrl.TrimEnd('/') + "/");
        return client;
    }

    private void LogMachineTokenMetadata(
        ClientApplicationDescriptor application,
        string token)
    {
        try
        {
            var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);

            _logger.LogInformation(
                "Provisioning machine token created. ClientId={ClientId} Provider={Provider} Issuer={Issuer} Audience={Audience} Kid={Kid} Scope={Scope} MachineClientId={MachineClientId} ValidToUtc={ValidToUtc}",
                application.ClientId,
                ProviderKey,
                jwt.Issuer,
                string.Join(",", jwt.Audiences),
                jwt.Header.Kid,
                jwt.Claims.FirstOrDefault(x => x.Type == "scope")?.Value,
                application.MachineClientId,
                jwt.ValidTo);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Unable to inspect provisioning machine token metadata. ClientId={ClientId} Provider={Provider}",
                application.ClientId,
                ProviderKey);
        }
    }

    private string CreateMachineToken(ClientApplicationDescriptor application) =>
        _jwtService.GenerateMachineToken(
            scope: application.ProvisioningScope,
            clientId: application.MachineClientId,
            lifetime: TimeSpan.FromMinutes(Math.Max(1, application.TokenLifetimeMinutes)),
            audience: application.Audience);

    protected virtual string CreateIdempotencyKey(
        ClientApplicationDescriptor application,
        ApplicationOrganizationProvisioningRequest request)
    {
        // Default strategy kept for existing providers that explicitly want a stable
        // key across retries. Product adapters may override this when the product
        // owns business idempotence by external owner id.
        var raw = string.Join(
            "|",
            "organization-provisioning",
            application.ClientId.Trim().ToLowerInvariant(),
            request.OwnerUserId.ToString("D"));

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));

        return $"authgate-org-{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    private static Guid ReadGuid(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (!root.TryGetProperty(name, out var value))
                continue;

            if (value.ValueKind == JsonValueKind.String &&
                Guid.TryParse(value.GetString(), out var parsed))
                return parsed;
        }

        return Guid.Empty;
    }

    private static string? ReadString(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (root.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.String)
                return value.GetString();
        }

        return null;
    }

    private sealed class OrganizationVerificationPayload
    {
        public Guid Id { get; set; }
        public string? Name { get; set; }
        public string? Status { get; set; }
        public bool? IsActive { get; set; }
    }
}
