using System.Text.Json;
using PedagoraPilot.Api.Hubs;
using PedagoraPilot.Application.Common.Realtime;
using Xunit;

namespace PedagoraPilot.Api.UnitTests;

public sealed class WorkspaceRealtimeConnectionsTests
{
    [Theory]
    [InlineData("pedagora.access.member.role-changed.v1")]
    [InlineData("pedagora.access.member.status-changed.v1")]
    [InlineData("pedagora.access.member.revoked.v1")]
    [InlineData("pedagora.training.cohort-trainer-assignment.changed.v1")]
    [InlineData("pedagora.training.cohort-viewer-assignment.changed.v1")]
    public void Invalidates_only_matching_subject_and_organization(string type)
    {
        var registry = new WorkspaceRealtimeConnections();
        var org = Guid.NewGuid(); var user = Guid.NewGuid(); int aborted = 0;
        registry.Register("legacy", org, user, () => aborted++);
        registry.Register("oidc", org, user, () => aborted++);
        registry.Register("other-tenant", Guid.NewGuid(), user, () => throw new Exception("cross tenant"));
        registry.Register("other-user", org, Guid.NewGuid(), () => throw new Exception("cross user"));
        var evt = new RealtimeDomainEventNotification(org, Guid.NewGuid(), type, DateTime.UtcNow,
            JsonSerializer.Serialize(new { authGateUserId = user }));
        registry.Invalidate(evt); registry.Invalidate(evt);
        Assert.Equal(2, aborted);
    }

    [Fact]
    public void Ownership_transfer_invalidates_both_parties_but_not_removed_connections()
    {
        var registry = new WorkspaceRealtimeConnections();
        var org = Guid.NewGuid(); var old = Guid.NewGuid(); var next = Guid.NewGuid(); int count = 0;
        registry.Register("old", org, old, () => count++);
        registry.Register("new", org, next, () => count++);
        registry.Register("removed", org, old, () => throw new Exception("removed"));
        registry.Remove("removed");
        registry.Invalidate(new(org, Guid.NewGuid(), "pedagora.organization.ownership-transferred.v1", DateTime.UtcNow,
            JsonSerializer.Serialize(new { PreviousOwnerUserId = old, NewOwnerUserId = next })));
        Assert.Equal(2, count);
    }

    [Theory]
    [InlineData("{bad")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"AuthGateUserId\":42}")]
    public void Malformed_event_does_not_abort_unrelated_connections(string json)
    {
        var registry = new WorkspaceRealtimeConnections(); var org = Guid.NewGuid();
        registry.Register("a", org, Guid.NewGuid(), () => throw new Exception("unexpected"));
        registry.Invalidate(new(org, Guid.NewGuid(), "pedagora.access.member.revoked.v1", DateTime.UtcNow, json));
    }
}
