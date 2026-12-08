using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace PedagoraPilot.Api.Hubs;
[Authorize]
public sealed class NotificationsHub : Hub
{
    public override async Task OnConnectedAsync()
    {
        if (!WorkspaceRealtimePolicy.TryReadSubject(Context.User, out _) ||
            !WorkspaceRealtimePolicy.TryReadOrganization(Context.User, out var organizationId))
        {
            Context.Abort();
            throw new HubException("realtime.organization_required");
        }
        await Groups.AddToGroupAsync(Context.ConnectionId, GroupName(organizationId));

        await base.OnConnectedAsync();
    }

    public static string GroupName(Guid organizationId) => $"organization:{organizationId:D}";
}
