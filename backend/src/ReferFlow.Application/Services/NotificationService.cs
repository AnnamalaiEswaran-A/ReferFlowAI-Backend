using Microsoft.EntityFrameworkCore;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Domain.Entities;
using ReferFlow.Domain.Enums;

namespace ReferFlow.Application.Services;

public interface INotificationService
{
    Task<List<NotificationDto>> GetNotificationsAsync(Guid userId, bool unreadOnly = false, CancellationToken ct = default);
    Task MarkReadAsync(Guid userId, Guid notificationId, CancellationToken ct = default);
    Task MarkAllReadAsync(Guid userId, CancellationToken ct = default);
    Task CreateAndBroadcastAsync(Guid userId, NotificationType type, string title, string message, string? entityType = null, Guid? entityId = null, CancellationToken ct = default);
}

public class NotificationService : INotificationService
{
    private readonly IApplicationDbContext _db;
    private readonly INotificationBroadcaster _broadcaster;

    public NotificationService(IApplicationDbContext db, INotificationBroadcaster broadcaster)
    {
        _db = db;
        _broadcaster = broadcaster;
    }

    public async Task<List<NotificationDto>> GetNotificationsAsync(Guid userId, bool unreadOnly = false, CancellationToken ct = default)
    {
        var q = _db.Notifications.AsNoTracking().Where(n => n.UserId == userId);
        if (unreadOnly) q = q.Where(n => !n.IsRead);

        return await q.OrderByDescending(n => n.CreatedAt)
            .Take(50)
            .Select(n => new NotificationDto(n.Id, n.Type, n.Title, n.Message, n.EntityType, n.EntityId, n.IsRead, n.CreatedAt))
            .ToListAsync(ct);
    }

    public async Task MarkReadAsync(Guid userId, Guid notificationId, CancellationToken ct = default)
    {
        var n = await _db.Notifications.FirstOrDefaultAsync(x => x.Id == notificationId && x.UserId == userId, ct);
        if (n is not null && !n.IsRead)
        {
            n.IsRead = true;
            await _db.SaveChangesAsync(ct);
        }
    }

    public async Task MarkAllReadAsync(Guid userId, CancellationToken ct = default)
    {
        var unread = await _db.Notifications.Where(x => x.UserId == userId && !x.IsRead).ToListAsync(ct);
        foreach (var n in unread) n.IsRead = true;
        await _db.SaveChangesAsync(ct);
    }

    public async Task CreateAndBroadcastAsync(Guid userId, NotificationType type, string title, string message, string? entityType = null, Guid? entityId = null, CancellationToken ct = default)
    {
        var entity = new Notification
        {
            UserId = userId,
            Type = type,
            Title = title,
            Message = message,
            EntityType = entityType,
            EntityId = entityId,
            IsRead = false
        };
        _db.Notifications.Add(entity);
        await _db.SaveChangesAsync(ct);

        var dto = new NotificationDto(entity.Id, entity.Type, entity.Title, entity.Message, entity.EntityType, entity.EntityId, entity.IsRead, entity.CreatedAt);
        await _broadcaster.SendToUserAsync(userId, dto, ct);
    }
}
