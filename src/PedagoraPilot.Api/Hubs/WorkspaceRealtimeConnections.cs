using System.Collections.Concurrent;
using System.Text.Json;
using PedagoraPilot.Application.Common.Realtime;

namespace PedagoraPilot.Api.Hubs;

/// <summary>Process-local registry. The existing authority monitor remains the fallback
/// for remote AuthGate changes, missed events and other API instances.</summary>
public sealed class WorkspaceRealtimeConnections
{
    private sealed record Entry(Guid Organization, Guid Subject, Action Abort);
    private readonly ConcurrentDictionary<string, Entry> _connections = new();

    public void Register(string connectionId, Guid organization, Guid subject, Action abort) =>
        _connections[connectionId] = new(organization, subject, abort);

    public void Remove(string connectionId) => _connections.TryRemove(connectionId, out _);

    public void Invalidate(RealtimeDomainEventNotification notification)
    {
        if (notification.OrganizationId == Guid.Empty) return;
        var fields = notification.TypeKey switch
        {
            "pedagora.access.member.role-changed.v1" or
            "pedagora.access.member.status-changed.v1" or
            "pedagora.access.member.revoked.v1" or
            "pedagora.training.cohort-trainer-assignment.changed.v1" or
            "pedagora.training.cohort-viewer-assignment.changed.v1" => new[] { "AuthGateUserId" },
            "pedagora.organization.ownership-transferred.v1" => new[] { "PreviousOwnerUserId", "NewOwnerUserId" },
            _ => Array.Empty<string>()
        };
        if (fields.Length == 0) return;
        var subjects = new HashSet<Guid>();
        try
        {
            using var document = JsonDocument.Parse(notification.PayloadJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return;
            foreach (var field in fields)
            {
                var matches = document.RootElement.EnumerateObject()
                    .Where(p => string.Equals(p.Name, field, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length != 1 || matches[0].Value.ValueKind != JsonValueKind.String ||
                    !Guid.TryParse(matches[0].Value.GetString(), out var id) || id == Guid.Empty) return;
                subjects.Add(id);
            }
        }
        catch (JsonException) { return; } // periodic authority validation is still enforced

        foreach (var pair in _connections)
        {
            var entry = pair.Value;
            if (entry.Organization != notification.OrganizationId || !subjects.Contains(entry.Subject)) continue;
            if (!_connections.TryRemove(pair.Key, out var removed)) continue;
            removed.Abort();
        }
    }
}
