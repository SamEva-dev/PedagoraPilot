using System.Net.Http.Json;
using Itech.Security.AuthGate;
using Microsoft.Extensions.Configuration;
using PedagoraPilot.Application.Abstractions.Identity;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Security.Contracts;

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

    public async Task ValidateReinvitationAsync(Guid organizationId, Guid actorId, Guid targetId, string email, string role, CancellationToken cancellationToken = default)
    {
        if (organizationId == Guid.Empty || actorId == Guid.Empty || targetId == Guid.Empty || actorId == targetId)
            throw new ConflictApplicationException("ACCESS_REINVITATION_REVIEW");
        var query = $"?appId=pedagora-pilot-web&organizationId={organizationId:D}&includeAuthorization=true&actorId={actorId:D}" +
                    $"&page=1&pageSize=100&search={targetId:D}&includeRevoked=true";
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await SendAsync("users", HttpMethod.Get, null, budget.Token, query);
        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            throw new ForbiddenApplicationException("AUTH_FORBIDDEN");
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > 1024 * 1024)
            throw new ConflictApplicationException("ACCESS_REINVITATION_REVIEW");
        var directory = await response.Content.ReadFromJsonAsync<ReinvitationDirectory>(cancellationToken: budget.Token);
        if (directory is null || directory.AppId != "pedagora-pilot-web" || directory.ApplicationCode != "pedagora-pilot" ||
            directory.OrganizationId != organizationId || directory.Actor is null || directory.Actor.UserId != actorId ||
            directory.Actor.OrganizationId != organizationId || directory.Actor.Status != "Active" ||
            directory.Actor.MembershipStatus != "Active" || directory.Actor.Permissions is null ||
            !directory.Actor.Permissions.Contains(PedagoraPilotPermissionCodes.Access.PrivilegedManage, StringComparer.OrdinalIgnoreCase) ||
            directory.Items is not { Length: 1 } || directory.Items[0] is not { } target ||
            target.OrganizationId != organizationId || target.UserId != targetId || target.MembershipStatus != "Revoked" ||
            !string.Equals(target.Email?.Trim(), email, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(target.PrimaryRole, role, StringComparison.OrdinalIgnoreCase))
            throw new ConflictApplicationException("ACCESS_REINVITATION_REVIEW");
    }

    private sealed record ReinvitationDirectory(string AppId, string ApplicationCode, Guid OrganizationId,
        ReinvitationDirectoryMember? Actor, ReinvitationDirectoryMember[]? Items);
    private sealed record ReinvitationDirectoryMember(Guid UserId, Guid OrganizationId, string? Email,
        string? Status, string? PrimaryRole, string[]? Permissions, string? MembershipStatus);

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
            rejectExistingIdentity = request.RejectExistingIdentity,
            reactivationOperationId = request.ReactivationOperationId
        }, cancellationToken);
        if (request.ReactivationOperationId.HasValue && response.StatusCode == System.Net.HttpStatusCode.Conflict)
            throw new PedagoraPilot.Application.Common.Errors.ConflictApplicationException("ACCESS_REINVITATION_REVIEW");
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

    private async Task<HttpResponseMessage> SendAsync(string operation, HttpMethod method, object? payload, CancellationToken ct, string? query = null)
    {
        var apiKey = configuration["AuthGate:InternalApplicationAccessApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey)) throw new InvalidOperationException("AuthGate:InternalApplicationAccessApiKey is required.");
        if (configuration.GetValue<bool>("AuthGate:UseSharedInternalAccess"))
        {
            var authority = configuration["AuthGate:InternalAccessAuthority"];
            if (!Uri.TryCreate(authority, UriKind.Absolute, out var uri))
                throw new InvalidOperationException("AuthGate:InternalAccessAuthority is required.");
            // Fixed operation and application payload; no retry or fallback on failure.
            return await sharedClient.SendInternalKeyAsync(uri, operation, apiKey, method, payload, query: query, cancellationToken: ct);
        }
        var baseUrl = configuration["AuthGate:BaseUrl"]?.TrimEnd('/') ?? throw new InvalidOperationException("AuthGate:BaseUrl is required.");
        using var message = new HttpRequestMessage(method, baseUrl + "/internal/application-access/" + operation + query);
        message.Headers.TryAddWithoutValidation("X-Internal-Api-Key", apiKey);
        if (payload is not null) message.Content = JsonContent.Create(payload);
        using var client = httpClientFactory.CreateClient("AuthGateInternalAccess");
        return await client.SendAsync(message, ct);
    }
}
