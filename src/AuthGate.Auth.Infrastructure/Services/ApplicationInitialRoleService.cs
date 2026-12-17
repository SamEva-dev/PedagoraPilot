using AuthGate.Auth.Application.Common.Clients;
using AuthGate.Auth.Domain.Entities;
using Microsoft.AspNetCore.Identity;
using AuthGate.Auth.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;

namespace AuthGate.Auth.Infrastructure.Services;

/// <summary>
/// Assigns the application-specific bootstrap role declared in ClientApplications configuration.
/// </summary>
public sealed class ApplicationInitialRoleService : IApplicationInitialRoleService
{
    private readonly IApplicationProviderResolver _applicationResolver;
    private readonly AuthDbContext _db;
    private readonly ILookupNormalizer _normalizer;
    private readonly ILogger<ApplicationInitialRoleService> _logger;
    private readonly IConfiguration _configuration;

    public ApplicationInitialRoleService(
        IApplicationProviderResolver applicationResolver,
        AuthDbContext db,
        ILookupNormalizer normalizer,
        ILogger<ApplicationInitialRoleService> logger,
        IConfiguration configuration)
    {
        _applicationResolver = applicationResolver;
        _db = db;
        _normalizer = normalizer;
        _logger = logger;
        _configuration = configuration;
    }

    public string GetInitialRole(string clientId) =>
        GetInitialRole(_applicationResolver.ResolveApplication(clientId));

    private string GetInitialRole(ClientApplicationDescriptor application)
    {
        var role = application.InitialRole?.Trim();

        if (string.IsNullOrWhiteSpace(role))
        {
            throw new InvalidOperationException(
                $"AUTH_INITIAL_ROLE_NOT_CONFIGURED: Client '{application.ClientId}' has no initial role configured.");
        }

        // Per-application bootstrap policy is configuration data, never a client-specific rule.
        // When defined, a mismatch fails closed before creating an under-privileged owner.
        var requiredRole = ClientAuthorizationConfiguration.RequiredInitialRole(_configuration, application.ApplicationCode);
        if (!string.IsNullOrWhiteSpace(requiredRole)
            && !string.Equals(role, requiredRole, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"AUTH_INITIAL_ROLE_POLICY_MISMATCH: Client '{application.ClientId}' has an InitialRole that violates its configured bootstrap policy.");
        }

        var explicitPolicy = AuthorizationPolicyMigration.RequiresExplicitPolicies(_configuration, application.ApplicationCode);
        if (explicitPolicy && string.IsNullOrWhiteSpace(requiredRole))
            throw new InvalidOperationException("AUTH_INITIAL_ROLE_POLICY_REQUIRED");

        if (!explicitPolicy && string.Equals(application.ApplicationCode, AuthGate.Auth.Application.Compatibility.LegacyAuthorization.Snapshots.LocaGuest.LocaGuestApplication.Code,
                StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(role, AuthGate.Auth.Application.Compatibility.LegacyAuthorization.Snapshots.LocaGuest.LocaGuestRoleCodesV2.TenantOwner,
                StringComparison.Ordinal))
            throw new InvalidOperationException("LOCAGUEST_INITIAL_ROLE_MUST_BE_OWNER");

        return role;
    }

    public async Task ValidateAvailableAsync(string clientId, CancellationToken cancellationToken = default)
    {
        _ = await ResolveTemplateAsync(clientId, cancellationToken);
    }

    private async Task<(string Name, Role Role)> ResolveTemplateAsync(string clientId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var application = _applicationResolver.ResolveApplication(clientId);
        var initialRole = GetInitialRole(application);
        var normalizedName = _normalizer.NormalizeName(initialRole);
        if (string.IsNullOrWhiteSpace(application.ApplicationCode) || string.IsNullOrWhiteSpace(normalizedName))
            throw new InvalidOperationException("AUTH_INITIAL_ROLE_INVALID_SCOPE");

        var role = await ScopedApplicationRoles.FindTemplateAsync(_db,
            application.ApplicationCode, normalizedName, ct);
        if (role is null)
            throw new InvalidOperationException("AUTH_INITIAL_ROLE_NOT_FOUND");

        return (initialRole, role);
    }

    public async Task<string> EnsureAssignedAsync(
        User user,
        string clientId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (user.Id == Guid.Empty)
            throw new InvalidOperationException("AUTH_INITIAL_ROLE_INVALID_USER");

        var (initialRole, role) = await ResolveTemplateAsync(clientId, cancellationToken);
        await ScopedApplicationRoles.EnsureLinkAsync(_db, user.Id, role.Id, cancellationToken);
        // Retain the persistence boundary of UserManager.AddToRoleAsync. The caller's
        // existing outbox transaction, when present, still owns the commit.
        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogDebug("Initial role {RoleId} ensured for user {UserId} and client {ClientId}",
            role.Id, user.Id, clientId);
        return initialRole;
    }
}
