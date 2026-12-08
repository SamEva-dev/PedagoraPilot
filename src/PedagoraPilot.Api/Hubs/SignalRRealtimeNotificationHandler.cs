using DomainRelay.Abstractions;
using Microsoft.AspNetCore.SignalR;
using PedagoraPilot.Application.Common.Realtime;

namespace PedagoraPilot.Api.Hubs;
public sealed class SignalRRealtimeNotificationHandler : INotificationHandler<RealtimeDomainEventNotification>
{
    private readonly IHubContext<NotificationsHub> _hubContext;
    public SignalRRealtimeNotificationHandler(IHubContext<NotificationsHub> hubContext) => _hubContext = hubContext;
    public async Task Handle(RealtimeDomainEventNotification notification, CancellationToken ct)
    {
        if (notification.OrganizationId == Guid.Empty) return;
        await _hubContext.Clients.Group(NotificationsHub.GroupName(notification.OrganizationId))
            .SendAsync("domainEvent", WorkspaceRealtimeInvalidation.From(notification), ct);
    }
}
