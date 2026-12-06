using Microsoft.EntityFrameworkCore;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Domain.Entities;
using ReferFlow.Domain.Enums;
using ReferFlow.Domain.Exceptions;

namespace ReferFlow.Application.Services;

public interface IFollowUpService
{
    Task<List<FollowUpDto>> GetFollowUpsAsync(Guid userId, FollowUpStatus? status = null, bool overdueOnly = false, CancellationToken ct = default);
    Task<FollowUpDto> CreateFollowUpAsync(Guid userId, CreateFollowUpRequest request, CancellationToken ct = default);
    Task<FollowUpDto> UpdateFollowUpAsync(Guid userId, Guid followUpId, UpdateFollowUpRequest request, CancellationToken ct = default);
    Task<FollowUpDto> SnoozeFollowUpAsync(Guid userId, Guid followUpId, SnoozeFollowUpRequest request, CancellationToken ct = default);
    Task<FollowUpDto> CompleteFollowUpAsync(Guid userId, Guid followUpId, CancellationToken ct = default);
    Task CheckAndNotifyDueFollowUpsAsync(CancellationToken ct = default);
}

public class FollowUpService : IFollowUpService
{
    private readonly IApplicationDbContext _db;
    private readonly INotificationService _notifications;

    public FollowUpService(IApplicationDbContext db, INotificationService notifications)
    {
        _db = db;
        _notifications = notifications;
    }

    public async Task<List<FollowUpDto>> GetFollowUpsAsync(Guid userId, FollowUpStatus? status = null, bool overdueOnly = false, CancellationToken ct = default)
    {
        var q = _db.FollowUps
            .AsNoTracking()
            .Include(f => f.Application).ThenInclude(a => a.Job)
            .Include(f => f.Contact)
            .Where(f => f.UserId == userId);

        if (status.HasValue)
            q = q.Where(f => f.Status == status.Value);

        if (overdueOnly)
        {
            var now = DateTime.UtcNow;
            q = q.Where(f => (f.Status == FollowUpStatus.Pending || f.Status == FollowUpStatus.Snoozed) &&
                             (f.SnoozedUntil ?? f.DueAt) < now);
        }

        var list = await q.OrderBy(f => f.DueAt).ToListAsync(ct);
        return list.Select(f => Map(f, f.Application.Job)).ToList();
    }

    public async Task<FollowUpDto> CreateFollowUpAsync(Guid userId, CreateFollowUpRequest request, CancellationToken ct = default)
    {
        var app = await _db.Applications.Include(a => a.Job)
            .FirstOrDefaultAsync(a => a.Id == request.ApplicationId && a.UserId == userId && !a.IsDeleted, ct)
            ?? throw new NotFoundException("Application", request.ApplicationId);

        Contact? contact = null;
        if (request.ContactId.HasValue)
        {
            contact = await _db.Contacts.FirstOrDefaultAsync(c => c.Id == request.ContactId.Value && c.UserId == userId && !c.IsDeleted, ct)
                ?? throw new NotFoundException("Contact", request.ContactId.Value);
        }

        // Prevent duplicate active follow-up for the same application & contact
        var duplicate = await _db.FollowUps.AnyAsync(f =>
            f.UserId == userId &&
            f.ApplicationId == request.ApplicationId &&
            f.ContactId == request.ContactId &&
            (f.Status == FollowUpStatus.Pending || f.Status == FollowUpStatus.Snoozed), ct);

        if (duplicate)
            throw new ConflictException("An active follow-up reminder already exists for this application and contact.", "DUPLICATE_FOLLOWUP");

        var followUp = new FollowUp
        {
            UserId = userId,
            ApplicationId = app.Id,
            Application = app,
            ContactId = contact?.Id,
            Contact = contact,
            EmailThreadId = request.EmailThreadId,
            Title = request.Title.Trim(),
            Notes = request.Notes?.Trim(),
            DueAt = request.DueAt.ToUniversalTime(),
            Status = FollowUpStatus.Pending
        };

        _db.FollowUps.Add(followUp);
        app.NextFollowUpAt = followUp.DueAt;
        await _db.SaveChangesAsync(ct);

        return Map(followUp, app.Job);
    }

    public async Task<FollowUpDto> UpdateFollowUpAsync(Guid userId, Guid followUpId, UpdateFollowUpRequest request, CancellationToken ct = default)
    {
        var fu = await _db.FollowUps
            .Include(f => f.Application).ThenInclude(a => a.Job)
            .Include(f => f.Contact)
            .FirstOrDefaultAsync(f => f.Id == followUpId && f.UserId == userId, ct)
            ?? throw new NotFoundException("FollowUp", followUpId);

        fu.Title = request.Title.Trim();
        fu.Notes = request.Notes?.Trim();
        fu.DueAt = request.DueAt.ToUniversalTime();
        fu.SnoozedUntil = request.SnoozedUntil?.ToUniversalTime();
        if (request.Status.HasValue)
            fu.Status = request.Status.Value;
        fu.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(ct);
        return Map(fu, fu.Application.Job);
    }

    public async Task<FollowUpDto> SnoozeFollowUpAsync(Guid userId, Guid followUpId, SnoozeFollowUpRequest request, CancellationToken ct = default)
    {
        var fu = await _db.FollowUps
            .Include(f => f.Application).ThenInclude(a => a.Job)
            .Include(f => f.Contact)
            .FirstOrDefaultAsync(f => f.Id == followUpId && f.UserId == userId, ct)
            ?? throw new NotFoundException("FollowUp", followUpId);

        fu.Status = FollowUpStatus.Snoozed;
        fu.SnoozedUntil = request.SnoozeUntil.ToUniversalTime();
        fu.DueAt = request.SnoozeUntil.ToUniversalTime();
        fu.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(ct);
        return Map(fu, fu.Application.Job);
    }

    public async Task<FollowUpDto> CompleteFollowUpAsync(Guid userId, Guid followUpId, CancellationToken ct = default)
    {
        var fu = await _db.FollowUps
            .Include(f => f.Application).ThenInclude(a => a.Job)
            .Include(f => f.Contact)
            .FirstOrDefaultAsync(f => f.Id == followUpId && f.UserId == userId, ct)
            ?? throw new NotFoundException("FollowUp", followUpId);

        fu.Status = FollowUpStatus.Completed;
        fu.CompletedAt = DateTime.UtcNow;
        fu.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(ct);
        return Map(fu, fu.Application.Job);
    }

    public async Task CheckAndNotifyDueFollowUpsAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var dueItems = await _db.FollowUps
            .AsNoTracking()
            .Include(f => f.Application).ThenInclude(a => a.Job)
            .Where(f => (f.Status == FollowUpStatus.Pending || f.Status == FollowUpStatus.Snoozed) &&
                        (f.SnoozedUntil ?? f.DueAt) <= now.AddHours(2))
            .ToListAsync(ct);

        foreach (var item in dueItems)
        {
            var isOverdue = (item.SnoozedUntil ?? item.DueAt) < now.AddHours(-1);
            var type = isOverdue ? NotificationType.FollowUpOverdue : NotificationType.FollowUpDue;

            // Avoid spamming duplicate notification for same follow-up within 24h
            var alreadyNotified = await _db.Notifications.AnyAsync(n =>
                n.UserId == item.UserId &&
                n.EntityId == item.Id &&
                n.Type == type &&
                n.CreatedAt >= now.AddHours(-24), ct);

            if (!alreadyNotified)
            {
                await _notifications.CreateAndBroadcastAsync(
                    item.UserId,
                    type,
                    isOverdue ? $"Overdue follow-up: {item.Application.Job.CompanyName}" : $"Follow-up due: {item.Application.Job.CompanyName}",
                    item.Title,
                    nameof(FollowUp),
                    item.Id,
                    ct);
            }
        }
    }

    public static FollowUpDto Map(FollowUp f, Job job)
    {
        var effectiveDue = f.SnoozedUntil ?? f.DueAt;
        var isOverdue = (f.Status == FollowUpStatus.Pending || f.Status == FollowUpStatus.Snoozed) && effectiveDue < DateTime.UtcNow;
        return new FollowUpDto(
            f.Id,
            f.ApplicationId,
            job.Title,
            job.CompanyName,
            f.ContactId,
            f.Contact?.Name,
            f.Contact?.Email,
            f.EmailThreadId,
            f.Title,
            f.Notes,
            f.DueAt,
            f.SnoozedUntil,
            f.Status,
            isOverdue,
            f.IsAutoPausedOnReply,
            f.CompletedAt);
    }
}
