using Microsoft.EntityFrameworkCore;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Domain.Entities;
using ReferFlow.Domain.Enums;
using ReferFlow.Domain.Exceptions;

namespace ReferFlow.Application.Services;

public interface IApplicationService
{
    Task<PagedResult<ApplicationDto>> GetApplicationsAsync(Guid userId, ApplicationFilterQuery query, CancellationToken ct = default);
    Task<ApplicationDetailDto> GetApplicationDetailAsync(Guid userId, Guid applicationId, CancellationToken ct = default);
    Task<ApplicationDto> CreateApplicationAsync(Guid userId, CreateApplicationRequest request, CancellationToken ct = default);
    Task<ApplicationDto> UpdateStatusAsync(Guid userId, Guid applicationId, UpdateApplicationStatusRequest request, CancellationToken ct = default);
    Task<List<ApplicationStatusHistoryDto>> GetTimelineAsync(Guid userId, Guid applicationId, CancellationToken ct = default);
    Task<NoteDto> AddNoteAsync(Guid userId, CreateNoteRequest request, CancellationToken ct = default);
}

public class ApplicationService : IApplicationService
{
    private readonly IApplicationDbContext _db;
    private readonly INotificationService _notifications;

    public ApplicationService(IApplicationDbContext db, INotificationService notifications)
    {
        _db = db;
        _notifications = notifications;
    }

    public async Task<PagedResult<ApplicationDto>> GetApplicationsAsync(Guid userId, ApplicationFilterQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);

        var q = _db.Applications
            .AsNoTracking()
            .Include(a => a.Job)
            .Include(a => a.ApplicationContacts)
            .Include(a => a.EmailThreads)
            .Include(a => a.FollowUps)
            .Where(a => a.UserId == userId && !a.IsDeleted && !a.Job.IsDeleted);

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim().ToLower();
            q = q.Where(a =>
                a.Job.Title.ToLower().Contains(term) ||
                a.Job.CompanyName.ToLower().Contains(term) ||
                (a.Job.ExternalJobId != null && a.Job.ExternalJobId.ToLower().Contains(term)));
        }

        if (query.Status.HasValue)
            q = q.Where(a => a.Status == query.Status.Value);

        if (!string.IsNullOrWhiteSpace(query.Company))
        {
            var comp = query.Company.Trim().ToLower();
            q = q.Where(a => a.Job.CompanyName.ToLower().Contains(comp));
        }

        q = (query.SortBy?.ToLowerInvariant(), query.SortDesc) switch
        {
            ("company", false) => q.OrderBy(a => a.Job.CompanyName),
            ("company", true) => q.OrderByDescending(a => a.Job.CompanyName),
            ("status", false) => q.OrderBy(a => a.Status),
            ("status", true) => q.OrderByDescending(a => a.Status),
            ("createdat", false) => q.OrderBy(a => a.CreatedAt),
            ("createdat", true) => q.OrderByDescending(a => a.CreatedAt),
            (_, false) => q.OrderBy(a => a.LastActivityAt),
            _ => q.OrderByDescending(a => a.LastActivityAt)
        };

        var total = await q.CountAsync(ct);
        var items = await q.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);

        return new PagedResult<ApplicationDto>(items.Select(MapSummary).ToList(), total, page, pageSize);
    }

    public async Task<ApplicationDetailDto> GetApplicationDetailAsync(Guid userId, Guid applicationId, CancellationToken ct = default)
    {
        var app = await _db.Applications
            .AsNoTracking()
            .Include(a => a.Job)
            .Include(a => a.ApplicationContacts).ThenInclude(ac => ac.Contact)
            .Include(a => a.StatusHistory)
            .Include(a => a.EmailThreads).ThenInclude(t => t.Messages)
            .Include(a => a.EmailThreads).ThenInclude(t => t.EmailAccount)
            .Include(a => a.EmailThreads).ThenInclude(t => t.Contact)
            .Include(a => a.FollowUps).ThenInclude(f => f.Contact)
            .FirstOrDefaultAsync(a => a.Id == applicationId && a.UserId == userId && !a.IsDeleted, ct)
            ?? throw new NotFoundException("Application", applicationId);

        var notes = await _db.Notes
            .AsNoTracking()
            .Where(n => n.UserId == userId && (n.ApplicationId == applicationId || n.JobId == app.JobId))
            .OrderByDescending(n => n.CreatedAt)
            .Select(n => new NoteDto(n.Id, n.Content, n.CreatedAt))
            .ToListAsync(ct);

        var contacts = app.ApplicationContacts
            .OrderByDescending(ac => ac.LastContactedAt ?? ac.CreatedAt)
            .Select(ac => new ApplicationContactDto(
                ac.Id, ac.ApplicationId, ac.ContactId,
                ac.Contact.Name, ac.Contact.Email, ac.Contact.Designation,
                ac.Contact.CompanyName, ac.Contact.RelationshipType,
                ac.OutreachStatus, ac.LastContactedAt, ac.LastRepliedAt, ac.Notes))
            .ToList();

        var history = app.StatusHistory
            .OrderByDescending(h => h.ChangedAt)
            .Select(h => new ApplicationStatusHistoryDto(h.Id, h.FromStatus, h.ToStatus, h.Reason, h.ChangedAt))
            .ToList();

        var threads = app.EmailThreads
            .OrderByDescending(t => t.LastMessageAt)
            .Select(t => EmailService.MapThreadSummary(t, app.Job))
            .ToList();

        var followUps = app.FollowUps
            .OrderBy(f => f.DueAt)
            .Select(f => FollowUpService.Map(f, app.Job))
            .ToList();

        return new ApplicationDetailDto(
            MapSummary(app),
            JobService.Map(app.Job),
            contacts,
            history,
            threads,
            followUps,
            notes);
    }

    public async Task<ApplicationDto> CreateApplicationAsync(Guid userId, CreateApplicationRequest request, CancellationToken ct = default)
    {
        var job = await _db.Jobs.FirstOrDefaultAsync(j => j.Id == request.JobId && j.UserId == userId && !j.IsDeleted, ct)
            ?? throw new NotFoundException("Job", request.JobId);

        var app = new Domain.Entities.Application
        {
            UserId = userId,
            JobId = job.Id,
            Job = job,
            Status = request.InitialStatus,
            AppliedAt = request.InitialStatus == ApplicationStatus.Applied ? DateTime.UtcNow : null,
            LastActivityAt = DateTime.UtcNow,
            Notes = request.Notes?.Trim()
        };

        _db.Applications.Add(app);
        _db.ApplicationStatusHistory.Add(new ApplicationStatusHistory
        {
            UserId = userId,
            ApplicationId = app.Id,
            FromStatus = null,
            ToStatus = request.InitialStatus,
            Reason = "Application created"
        });

        await _db.SaveChangesAsync(ct);
        return MapSummary(app);
    }

    public async Task<ApplicationDto> UpdateStatusAsync(Guid userId, Guid applicationId, UpdateApplicationStatusRequest request, CancellationToken ct = default)
    {
        var app = await _db.Applications
            .Include(a => a.Job)
            .Include(a => a.ApplicationContacts)
            .Include(a => a.EmailThreads)
            .Include(a => a.FollowUps)
            .FirstOrDefaultAsync(a => a.Id == applicationId && a.UserId == userId && !a.IsDeleted, ct)
            ?? throw new NotFoundException("Application", applicationId);

        if (app.Status == request.Status)
            return MapSummary(app);

        var previousStatus = app.Status;
        app.Status = request.Status;
        app.LastActivityAt = DateTime.UtcNow;
        app.UpdatedAt = DateTime.UtcNow;

        if (request.Status == ApplicationStatus.Applied && app.AppliedAt is null)
            app.AppliedAt = DateTime.UtcNow;

        _db.ApplicationStatusHistory.Add(new ApplicationStatusHistory
        {
            UserId = userId,
            ApplicationId = app.Id,
            FromStatus = previousStatus,
            ToStatus = request.Status,
            Reason = request.Reason?.Trim()
        });

        _db.ActivityLogs.Add(new ActivityLog
        {
            UserId = userId,
            Action = "ApplicationStatusChanged",
            EntityType = nameof(Domain.Entities.Application),
            EntityId = app.Id,
            MetadataJson = $"{{\"from\":\"{previousStatus}\",\"to\":\"{request.Status}\"}}"
        });

        await _db.SaveChangesAsync(ct);

        var notifType = request.Status switch
        {
            ApplicationStatus.ReferralConfirmed => NotificationType.ReferralConfirmed,
            ApplicationStatus.Interview => NotificationType.InterviewScheduled,
            _ => NotificationType.ApplicationStatusChange
        };

        await _notifications.CreateAndBroadcastAsync(
            userId,
            notifType,
            $"{app.Job.CompanyName}: {request.Status}",
            $"Application for {app.Job.Title} moved from {previousStatus} to {request.Status}.",
            nameof(Domain.Entities.Application),
            app.Id,
            ct);

        return MapSummary(app);
    }

    public async Task<List<ApplicationStatusHistoryDto>> GetTimelineAsync(Guid userId, Guid applicationId, CancellationToken ct = default)
    {
        var exists = await _db.Applications.AnyAsync(a => a.Id == applicationId && a.UserId == userId && !a.IsDeleted, ct);
        if (!exists)
            throw new NotFoundException("Application", applicationId);

        return await _db.ApplicationStatusHistory
            .AsNoTracking()
            .Where(h => h.UserId == userId && h.ApplicationId == applicationId)
            .OrderByDescending(h => h.ChangedAt)
            .Select(h => new ApplicationStatusHistoryDto(h.Id, h.FromStatus, h.ToStatus, h.Reason, h.ChangedAt))
            .ToListAsync(ct);
    }

    public async Task<NoteDto> AddNoteAsync(Guid userId, CreateNoteRequest request, CancellationToken ct = default)
    {
        var note = new Note
        {
            UserId = userId,
            ApplicationId = request.ApplicationId,
            JobId = request.JobId,
            ContactId = request.ContactId,
            EmailThreadId = request.EmailThreadId,
            Content = request.Content.Trim()
        };
        _db.Notes.Add(note);
        await _db.SaveChangesAsync(ct);
        return new NoteDto(note.Id, note.Content, note.CreatedAt);
    }

    public static ApplicationDto MapSummary(Domain.Entities.Application a) => new(
        a.Id,
        a.JobId,
        a.Job.Title,
        a.Job.CompanyName,
        a.Job.ExternalJobId,
        a.Job.Location,
        a.Job.WorkMode,
        a.Status,
        a.AppliedAt,
        a.LastActivityAt,
        a.NextFollowUpAt,
        a.Notes,
        a.ApplicationContacts.Count,
        a.EmailThreads.Count,
        a.FollowUps.Count(f => f.Status == FollowUpStatus.Pending || f.Status == FollowUpStatus.Snoozed),
        a.CreatedAt,
        a.UpdatedAt);
}
