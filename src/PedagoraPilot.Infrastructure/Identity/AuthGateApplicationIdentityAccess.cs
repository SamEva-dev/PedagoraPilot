using System.Net.Http.Json;
using Itech.Security.AuthGate;
using Microsoft.Extensions.Configuration;
using PedagoraPilot.Application.Abstractions.Identity;

namespace PedagoraPilot.Infrastructure.Identity;

public sealed class AuthGateApplicationIdentityAccess(IHttpClientFactory httpClientFactory,
    IConfiguration configuration, AuthGateServiceClient sharedClient) : IApplicationIdentityAccess
{
    public async Task<bool> ExistingActiveIdentityAsync(string email, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync("identity-status", HttpMethod.Post, new { email }, cancellationToken);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<IdentityStatusResponse>(cancellationToken: cancellationToken);
        return result?.ExistingActiveIdentity ?? throw new InvalidOperationException("Invalid identity status response.");
    }
    private sealed record IdentityStatusResponse(bool ExistingActiveIdentity);

    public async Task<EnsureApplicationIdentityResult> EnsureAsync(EnsureApplicationIdentityRequest request, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync("ensure", HttpMethod.Post, new
        {
            appId = "pedagora-pilot-web",
            request.OrganizationId,
            request.Email,
            request.FirstName,
            request.LastName,
            role = request.Role,
            initialPassword = request.InitialPassword,
            requirePasswordChange = false,
            request.EmailConfirmed,
            expectedOidcSubject = request.ExpectedOidcSubject,
            reactivateRevokedMembership = request.ReactivateRevokedMembership,
            rejectExistingIdentity = request.RejectExistingIdentity
        }, cancellationToken);
        response.EnsureSuccessStatusCode();
        var dto = await response.Content.ReadFromJsonAsync<Response>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("Invalid AuthGate provisioning response.");
        return new EnsureApplicationIdentityResult(dto.UserId, dto.ExistingIdentity, dto.AccessActive);
    }
    private sealed record Response(Guid UserId, bool ExistingIdentity, bool AccessActive);

    public async Task SetRoleAsync(SetApplicationRoleRequest request, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync("role", HttpMethod.Put, new
        {
            appId = "pedagora-pilot-web",
            request.OrganizationId,
            request.UserId,
            role = request.Role
        }, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private async Task<HttpResponseMessage> SendAsync(string operation, HttpMethod method, object payload, CancellationToken ct)
    {
        var apiKey = configuration["AuthGate:InternalApplicationAccessApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey)) throw new InvalidOperationException("AuthGate:InternalApplicationAccessApiKey is required.");
        if (configuration.GetValue<bool>("AuthGate:UseSharedInternalAccess"))
        {
            var authority = configuration["AuthGate:InternalAccessAuthority"];
            if (!Uri.TryCreate(authority, UriKind.Absolute, out var uri))
                throw new InvalidOperationException("AuthGate:InternalAccessAuthority is required.");
            // Fixed operation and application payload; no retry or fallback on failure.
            return await sharedClient.SendInternalKeyAsync(uri, operation, apiKey, method, payload, cancellationToken: ct);
        }
        var baseUrl = configuration["AuthGate:BaseUrl"]?.TrimEnd('/') ?? throw new InvalidOperationException("AuthGate:BaseUrl is required.");
        using var message = new HttpRequestMessage(method, baseUrl + "/internal/application-access/" + operation);
        message.Headers.TryAddWithoutValidation("X-Internal-Api-Key", apiKey);
        message.Content = JsonContent.Create(payload);
        using var client = httpClientFactory.CreateClient("AuthGateInternalAccess");
        return await client.SendAsync(message, ct);
    }
}
