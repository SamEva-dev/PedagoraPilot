using DomainRelay.Abstractions;
using Microsoft.AspNetCore.SignalR;
using PedagoraPilot.Application.Common.Realtime;

namespace PedagoraPilot.Api.Hubs;
public sealed class SignalRRealtimeNotificationHandler : INotificationHandler<RealtimeDomainEventNotification>
{
    private readonly IHubContext<NotificationsHub> _hubContext;
    private readonly WorkspaceRealtimeConnections _connections;
    public SignalRRealtimeNotificationHandler(IHubContext<NotificationsHub> hubContext, WorkspaceRealtimeConnections connections)
    {
        _hubContext = hubContext;
        _connections = connections;
    }
    public async Task Handle(RealtimeDomainEventNotification notification, CancellationToken ct)
    {
        if (notification.OrganizationId == Guid.Empty) return;
        _connections.Invalidate(notification);
        await _hubContext.Clients.Group(NotificationsHub.GroupName(notification.OrganizationId))
            .SendAsync("domainEvent", WorkspaceRealtimeInvalidation.From(notification), ct);
    }
}
