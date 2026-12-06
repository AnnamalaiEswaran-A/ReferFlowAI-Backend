using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;

namespace ReferFlow.Api.Hubs;

[Authorize]
public class NotificationHub : Hub
{
    public override async Task OnConnectedAsync()
    {
        var userId = Context.UserIdentifier;
        if (!string.IsNullOrWhiteSpace(userId))
            await Groups.AddToGroupAsync(Context.ConnectionId, $"user:{userId}");
        await base.OnConnectedAsync();
    }
}

public class SignalRNotificationBroadcaster : INotificationBroadcaster
{
    private readonly IHubContext<NotificationHub> _hub;

    public SignalRNotificationBroadcaster(IHubContext<NotificationHub> hub)
    {
        _hub = hub;
    }

    public Task SendToUserAsync(Guid userId, NotificationDto notification, CancellationToken ct = default) =>
        _hub.Clients.Group($"user:{userId}").SendAsync("NotificationReceived", notification, ct);

    public Task SendCapturedContactsToUserAsync(Guid userId, DiscoverContactsResponse response, CancellationToken ct = default) =>
        _hub.Clients.Group($"user:{userId}").SendAsync("CapturedContactsReceived", response, ct);

    public Task SendCapturedJobsToUserAsync(Guid userId, List<DiscoveredJobDto> jobs, CancellationToken ct = default) =>
        _hub.Clients.Group($"user:{userId}").SendAsync("CapturedJobsReceived", jobs, ct);

    public Task SendCapturedDomainToUserAsync(Guid userId, ResolveDomainResponse response, CancellationToken ct = default) =>
        _hub.Clients.Group($"user:{userId}").SendAsync("CapturedDomainReceived", response, ct);
}
