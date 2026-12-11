using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.SignalR;
using PedagoraPilot.Api.Authorization;
using PedagoraPilot.Api.Controllers;
using PedagoraPilot.Api.Extensions;
using PedagoraPilot.Application.Abstractions.Persistence;
using PedagoraPilot.Security.Contracts;
using Itech.Security.AuthGate;

namespace PedagoraPilot.Api.Hubs;

/// <summary>Product-side lease for both Legacy and OIDC. The shared OIDC session filter remains
/// enabled independently; a successful handshake alone does not grant an indefinite workspace lease.</summary>
public sealed class WorkspaceRealtimeHubFilter(IServiceScopeFactory scopes, IConfiguration configuration,
    ILogger<WorkspaceRealtimeHubFilter> logger, WorkspaceRealtimeConnections connections) : IHubFilter
{
    private static readonly object WatchKey = new();
    private sealed record Watch(WorkspaceLease Lease, CancellationTokenSource Stop, Task Task);

    public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        var caller = context.Context;
        var lease = await CaptureAsync(caller);
        if (lease is null || !WorkspaceRealtimePolicy.TryReadSubject(caller.User, out var subject) ||
            !WorkspaceRealtimePolicy.TryReadOrganization(caller.User, out var organization))
        {
            caller.Abort();
            throw new HubException("realtime.workspace_invalid");
        }

        // Register before reading the baseline: a committed access event during the
        // handshake must also invalidate the connection, not just established hubs.
        connections.Register(caller.ConnectionId, organization, subject, caller.Abort);
        try
        {
            if (!await lease.InitializeAsync(caller.ConnectionAborted) || caller.ConnectionAborted.IsCancellationRequested)
                throw new HubException("realtime.workspace_invalid");
        }
        catch
        {
            connections.Remove(caller.ConnectionId);
            caller.Abort();
            throw;
        }
        var stop = CancellationTokenSource.CreateLinkedTokenSource(caller.ConnectionAborted);
        var lifetime = stop.Token;
        Task watch;
        using (ExecutionContext.SuppressFlow())
            watch = Task.Run(() => WorkspaceRealtimeMonitor.WatchAsync(lease.ValidateAsync, () =>
            {
                // No token, query, user email, or authentication ticket in diagnostics.
                logger.LogInformation("Closing SignalR connection after workspace lease invalidation.");
                caller.Abort();
            }, lease.ExpiresAt, lifetime));
        caller.Items[WatchKey] = new Watch(lease, stop, watch);
        try { await next(context); }
        catch
        {
            caller.Abort();
            connections.Remove(caller.ConnectionId);
            await StopAsync(caller);
            throw;
        }
    }

    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocation,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        var caller = invocation.Context;
        if (!caller.Items.TryGetValue(WatchKey, out var value) || value is not Watch watch ||
            !await watch.Lease.ValidateAsync(caller.ConnectionAborted))
        {
            caller.Abort();
            throw new HubException("realtime.workspace_invalid");
        }
        return await next(invocation);
    }

    public async Task OnDisconnectedAsync(HubLifetimeContext context, Exception? exception,
        Func<HubLifetimeContext, Exception?, Task> next)
    {
        connections.Remove(context.Context.ConnectionId);
        try { await StopAsync(context.Context); }
        finally { await next(context, exception); }
    }

    private static async Task StopAsync(HubCallerContext caller)
    {
        if (!caller.Items.TryGetValue(WatchKey, out var value) || value is not Watch watch) return;
        caller.Items.Remove(WatchKey);
        try { watch.Stop.Cancel(); await watch.Task; }
        finally { watch.Stop.Dispose(); }
    }

    private async Task<WorkspaceLease?> CaptureAsync(HubCallerContext caller)
    {
        try
        {
            var principal = caller.User;
            var http = caller.GetHttpContext();
            if (http is null || principal is null || !WorkspaceRealtimePolicy.TryReadSubject(principal, out var subject) ||
                !WorkspaceRealtimePolicy.TryReadOrganization(principal, out var organization)) return null;
            var oidc = principal.Identity?.AuthenticationType == "AuthGateOidcBusiness";
            var hybrid = configuration.GetValue<bool>("OidcApi:Enabled") &&
                configuration.GetValue<bool>("OidcApi:BusinessEnforcementEnabled");
            if (oidc && !hybrid || hybrid && !oidc &&
                principal.Identity?.AuthenticationType != "AuthGateLegacyBusiness") return null;
            // Reuse the original named, validated ticket rather than token-supplied business claims.
            var ticket = await http.AuthenticateAsync(oidc ? "AuthGateOidc" : "Bearer");
            if (!ticket.Succeeded || !WorkspaceRealtimePolicy.TryReadSubject(ticket.Principal, out var ticketSubject) ||
                ticketSubject != subject || ticket.Properties?.ExpiresUtc is not { } expiry || expiry <= DateTimeOffset.UtcNow)
                return null;
            if (!oidc && (!WorkspaceRealtimePolicy.TryReadOrganization(ticket.Principal, out var originalOrganization) ||
                          originalOrganization != organization)) return null;
            if (oidc && PedagoraSharedOidc.Enabled(configuration) &&
                AuthGateConnectionLease.FromValidatedRequest(http, principal) is null) return null;
            var credential = WorkspaceRealtimePolicy.ReadValidatedCredential(http.Request,
                ticket.Properties?.GetTokenValue("access_token"));
            if (credential is null) return null;
            var expectedPermissions = principal.FindAll("permissions").Select(c => c.Value).ToArray();
            return new WorkspaceLease(scopes, configuration, subject, organization, oidc, hybrid,
                PedagoraSharedOidc.Enabled(configuration), expiry, credential, ticket, expectedPermissions);
        }
        catch (Exception) { return null; } // fail closed, never log the handshake or credential
    }

    // Holds only the immutable connection binding and original successful ticket; no HttpContext,
    // DbContext, scoped services, or execution context is retained by the background task.
    private sealed class WorkspaceLease(IServiceScopeFactory scopes, IConfiguration configuration,
        Guid subject, Guid organization, bool oidc, bool hybrid, bool sharedOidc, DateTimeOffset expiry,
        string credential, AuthenticateResult ticket, string[] expectedPermissions)
    {
        public DateTimeOffset ExpiresAt => expiry;
        private WorkspaceRealtimeSnapshot? _baseline;

        public async Task<bool> InitializeAsync(CancellationToken ct)
        {
            _baseline = await ReadAsync(ct);
            return _baseline is not null;
        }

        public async Task<bool> ValidateAsync(CancellationToken ct)
        {
            var current = await ReadAsync(ct);
            return current is not null && _baseline is not null && _baseline.Matches(current);
        }

        private async Task<WorkspaceRealtimeSnapshot?> ReadAsync(CancellationToken ct)
        {
            if (ct.IsCancellationRequested || expiry <= DateTimeOffset.UtcNow ||
                hybrid != (configuration.GetValue<bool>("OidcApi:Enabled") &&
                    configuration.GetValue<bool>("OidcApi:BusinessEnforcementEnabled")) ||
                sharedOidc != PedagoraSharedOidc.Enabled(configuration)) return null;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var remaining = expiry - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) return null;
            budget.CancelAfter(remaining < TimeSpan.FromSeconds(8) ? remaining : TimeSpan.FromSeconds(8));
            var token = budget.Token;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var services = scope.ServiceProvider;
                var members = services.GetRequiredService<IOrganizationMemberRepository>();
                var organizations = services.GetRequiredService<IOrganizationRepository>();
                var org = await organizations.GetByIdAsync(organization, false, token);
                var member = await members.GetByAuthGateUserAsync(organization, subject, false, token);
                var owner = org?.OwnerUserId == subject;
                if (org is null || org.Id != organization || (member is not null &&
                    (member.OrganizationId != organization || member.AuthGateUserId != subject)) ||
                    !WorkspaceRealtimePolicy.CanConnect(org.IsLoginAllowed, owner, member is not null,
                        member?.IsActive == true, member?.AccessLifecycleState, member?.PendingRoleChangeFrom,
                        member?.PendingRoleChangeTo, allowUnprojectedLegacyOwner: !oidc && !hybrid)) return null;

                var roles = member is null ? Array.Empty<string>() :
                    (await members.GetRoleCodesAsync(organization, subject, token)).ToArray();
                if (hybrid && (roles.Length == 0 || !roles.All(r =>
                    PedagoraPilotRoleCodes.All.Contains(r, StringComparer.OrdinalIgnoreCase)))) return null;

                // AuthGate's Legacy endpoint checks the persisted refresh-token/JTI state even when
                // the access JWT has not expired. OIDC uses its original audience-bound ticket.
                var authority = await OidcEffectivePermissionGateway.ResolveRealtimeAsync(services, configuration,
                    ticket, credential, oidc, subject, organization, token);
                if (!authority.Resolved) return null;
                var effective = authority.Permissions;
                if (hybrid)
                {
                    var grants = EffectiveProductGrantPolicy.Resolve(roles, authority.Permissions, authority.ExplicitAllowOverrides);
                    var currentScopes = await services.GetRequiredService<BusinessCohortScopeResolver>()
                        .ResolveAsync(organization, subject, roles, authority.ContextualScopes, grants.Length > 0, token);
                    effective = grants.Concat(currentScopes).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    // Also closes the handshake-to-group race when the initial product grants changed.
                    if (!WorkspaceRealtimePolicy.SameCodes(expectedPermissions, effective)) return null;
                }
                if (token.IsCancellationRequested || expiry <= DateTimeOffset.UtcNow) return null;
                return new(member?.Id.Value, member?.Version, owner, roles, authority.Permissions,
                    authority.ExplicitAllowOverrides, authority.ContextualScopes, effective);
            }
            catch (Exception) { return null; } // outages, cancellation and malformed responses fail closed
        }
    }
}
