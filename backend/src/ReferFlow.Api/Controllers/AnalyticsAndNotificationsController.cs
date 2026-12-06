using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Application.Services;

namespace ReferFlow.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/analytics")]
public class AnalyticsController : ControllerBase
{
    private readonly IAnalyticsService _analytics;
    private readonly ICurrentUserService _currentUser;

    public AnalyticsController(IAnalyticsService analytics, ICurrentUserService currentUser)
    {
        _analytics = analytics;
        _currentUser = currentUser;
    }

    [HttpGet("dashboard")]
    public async Task<ActionResult<DashboardSummaryDto>> GetDashboard([FromQuery] DateRangeQuery range, CancellationToken ct)
        => Ok(await _analytics.GetDashboardAsync(_currentUser.UserId, range, ct));

    [HttpGet("outreach")]
    public async Task<ActionResult<OutreachAnalyticsDto>> GetOutreach([FromQuery] AnalyticsFilterQuery filter, CancellationToken ct)
        => Ok(await _analytics.GetOutreachAnalyticsAsync(_currentUser.UserId, filter, ct));
}

[ApiController]
[Authorize]
[Route("api/notifications")]
public class NotificationsController : ControllerBase
{
    private readonly INotificationService _notifications;
    private readonly ICurrentUserService _currentUser;

    public NotificationsController(INotificationService notifications, ICurrentUserService currentUser)
    {
        _notifications = notifications;
        _currentUser = currentUser;
    }

    [HttpGet]
    public async Task<ActionResult<List<NotificationDto>>> GetNotifications([FromQuery] bool unreadOnly = false, CancellationToken ct = default)
        => Ok(await _notifications.GetNotificationsAsync(_currentUser.UserId, unreadOnly, ct));

    [HttpPost("{id:guid}/read")]
    public async Task<IActionResult> MarkRead(Guid id, CancellationToken ct)
    {
        await _notifications.MarkReadAsync(_currentUser.UserId, id, ct);
        return NoContent();
    }

    [HttpPost("read-all")]
    public async Task<IActionResult> MarkAllRead(CancellationToken ct)
    {
        await _notifications.MarkAllReadAsync(_currentUser.UserId, ct);
        return NoContent();
    }
}
