using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using PedagoraPilot.Application.Common.Realtime;

namespace PedagoraPilot.Api.Hubs;

/// <summary>Pure checks for a server-authorized SignalR workspace, not a second authentication scheme.</summary>
public static class WorkspaceRealtimePolicy
{
    public static bool TryReadSubject(ClaimsPrincipal? principal, out Guid subject) =>
        TryReadGuid(principal, out subject, "sub", ClaimTypes.NameIdentifier);

    public static bool TryReadOrganization(ClaimsPrincipal? principal, out Guid organization) =>
        TryReadGuid(principal, out organization, "org_id", "organization_id");

    private static bool TryReadGuid(ClaimsPrincipal? principal, out Guid value, params string[] types)
    {
        value = Guid.Empty;
        if (principal is null || principal.Identity?.IsAuthenticated != true) return false;
        foreach (var claim in principal.Claims.Where(c => types.Contains(c.Type, StringComparer.OrdinalIgnoreCase)))
        {
            if (!Guid.TryParse(claim.Value, out var parsed) || parsed == Guid.Empty ||
                (value != Guid.Empty && parsed != value)) return false;
            value = parsed;
        }
        return value != Guid.Empty;
    }

    // Called ONLY after successful named JwtBearer authentication. Never use as authentication.
    public static string? ReadValidatedCredential(HttpRequest request, string? savedCredential)
    {
        var headers = request.Headers.Authorization;
        var query = request.Query["access_token"];
        if (headers.Count > 1 || query.Count > 1) return null;
        string? headerToken = null;
        if (headers.Count == 1)
        {
            var header = headers.ToString();
            if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
            headerToken = header["Bearer ".Length..].Trim();
            if (!ValidCredential(headerToken)) return null;
        }
        var queryToken = query.Count == 1 ? query.ToString() : null;
        if (queryToken is not null && !ValidCredential(queryToken)) return null;
        if (headerToken is not null && queryToken is not null &&
            !string.Equals(headerToken, queryToken, StringComparison.Ordinal)) return null;
        var credential = headerToken ?? queryToken;
        if (!ValidCredential(credential) || (savedCredential is not null &&
            !string.Equals(savedCredential, credential, StringComparison.Ordinal))) return null;
        return credential;
    }

    private static bool ValidCredential(string? value) => value is { Length: > 0 and <= 16 * 1024 } &&
        !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == ',');

    public static bool CanConnect(bool organizationEnabled, bool isOwner, bool memberExists,
        bool memberActive, string? lifecycleState, string? pendingFrom, string? pendingTo,
        bool allowUnprojectedLegacyOwner) => organizationEnabled &&
        (memberExists
            ? memberActive && (lifecycleState is null or "Active") && pendingFrom is null && pendingTo is null
            : isOwner && allowUnprojectedLegacyOwner);

    public static bool SameCodes(IEnumerable<string> left, IEnumerable<string> right) =>
        left.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(right);
}

/// <summary>Non-secret fingerprint: a fast suspend/reactivate or ownership transfer still changes Version.</summary>
public sealed record WorkspaceRealtimeSnapshot(Guid? MemberId, long? MemberVersion, bool IsOwner,
    string[] Roles, string[] Grants, string[] ExplicitAllows, string[] AuthorityScopes, string[] EffectivePermissions)
{
    public bool Matches(WorkspaceRealtimeSnapshot other) => MemberId == other.MemberId &&
        MemberVersion == other.MemberVersion && IsOwner == other.IsOwner &&
        WorkspaceRealtimePolicy.SameCodes(Roles, other.Roles) &&
        WorkspaceRealtimePolicy.SameCodes(Grants, other.Grants) &&
        WorkspaceRealtimePolicy.SameCodes(ExplicitAllows, other.ExplicitAllows) &&
        WorkspaceRealtimePolicy.SameCodes(AuthorityScopes, other.AuthorityScopes) &&
        WorkspaceRealtimePolicy.SameCodes(EffectivePermissions, other.EffectivePermissions);
}

/// <summary>Browser notifications are invalidation hints only. Never expose an outbox payload,
/// invitation token, person identifier or email to every member of an organization group.</summary>
public sealed record WorkspaceRealtimeInvalidation(Guid EventId, string TypeKey, DateTime OccurredOnUtc)
{
    public object? Payload => null; // retain wire shape for existing Angular consumers
    public static WorkspaceRealtimeInvalidation From(RealtimeDomainEventNotification notification) =>
        new(notification.EventId, notification.TypeKey, notification.OccurredOnUtc);
}
