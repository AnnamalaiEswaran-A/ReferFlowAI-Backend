using Microsoft.EntityFrameworkCore;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Domain.Enums;

namespace ReferFlow.Application.Services;

public interface IAnalyticsService
{
    Task<DashboardSummaryDto> GetDashboardAsync(Guid userId, DateRangeQuery range, CancellationToken ct = default);
    Task<OutreachAnalyticsDto> GetOutreachAnalyticsAsync(Guid userId, AnalyticsFilterQuery filter, CancellationToken ct = default);
}

public class AnalyticsService : IAnalyticsService
{
    private readonly IApplicationDbContext _db;

    public AnalyticsService(IApplicationDbContext db)
    {
        _db = db;
    }

    public async Task<DashboardSummaryDto> GetDashboardAsync(Guid userId, DateRangeQuery range, CancellationToken ct = default)
    {
        var from = range.From?.ToUniversalTime();
        var to = range.To?.ToUniversalTime();

        var jobsQuery = _db.Jobs.AsNoTracking().Where(j => j.UserId == userId && !j.IsDeleted);
        var appsQuery = _db.Applications.AsNoTracking()
            .Include(a => a.Job)
            .Include(a => a.ApplicationContacts)
            .Include(a => a.EmailThreads)
            .Include(a => a.FollowUps)
            .Where(a => a.UserId == userId && !a.IsDeleted && !a.Job.IsDeleted);
        var messagesQuery = _db.EmailMessages.AsNoTracking().Where(m => m.UserId == userId);

        if (from.HasValue)
        {
            jobsQuery = jobsQuery.Where(j => j.CreatedAt >= from.Value);
            appsQuery = appsQuery.Where(a => a.CreatedAt >= from.Value);
            messagesQuery = messagesQuery.Where(m => m.SentAt >= from.Value);
        }
        if (to.HasValue)
        {
            jobsQuery = jobsQuery.Where(j => j.CreatedAt <= to.Value);
            appsQuery = appsQuery.Where(a => a.CreatedAt <= to.Value);
            messagesQuery = messagesQuery.Where(m => m.SentAt <= to.Value);
        }

        var totalJobs = await jobsQuery.CountAsync(ct);
        var apps = await appsQuery.ToListAsync(ct);
        var messages = await messagesQuery.ToListAsync(ct);
        var threads = await _db.EmailThreads.AsNoTracking()
            .Include(t => t.EmailAccount)
            .Include(t => t.Job)
            .Include(t => t.Contact)
            .Include(t => t.Messages)
            .Where(t => t.UserId == userId)
            .OrderByDescending(t => t.LastMessageAt)
            .ToListAsync(ct);

        var sentThreads = threads.Where(t => t.Messages.Any(m => m.Direction == EmailDirection.Outgoing)).ToList();
        var repliedThreads = sentThreads.Where(t => t.Messages.Any(m => m.Direction == EmailDirection.Incoming)).ToList();

        var emailsSent = messages.Count(m => m.Direction == EmailDirection.Outgoing);
        var repliesReceived = messages.Count(m => m.Direction == EmailDirection.Incoming);
        var responsePct = sentThreads.Count == 0 ? 0m : Math.Round((decimal)repliedThreads.Count / sentThreads.Count * 100m, 1);
        var pendingResponses = sentThreads.Count(t => t.Status == EmailThreadStatus.AwaitingReply || !t.Messages.Any(m => m.Direction == EmailDirection.Incoming));

        var followUpsDue = await _db.FollowUps.AsNoTracking()
            .Where(f => f.UserId == userId &&
                        (f.Status == FollowUpStatus.Pending || f.Status == FollowUpStatus.Snoozed) &&
                        (f.SnoozedUntil ?? f.DueAt) <= DateTime.UtcNow.AddDays(3))
            .CountAsync(ct);

        var referralsConfirmed = apps.Count(a => a.Status == ApplicationStatus.ReferralConfirmed);
        var interviews = apps.Count(a => a.Status == ApplicationStatus.Interview);
        var offers = apps.Count(a => a.Status == ApplicationStatus.Offer);

        var statusDist = Enum.GetValues<ApplicationStatus>()
            .Select(s => new StatusCountDto(s, s.ToString(), apps.Count(a => a.Status == s)))
            .Where(x => x.Count > 0)
            .ToList();

        var monthly = BuildMonthlyActivity(messages, apps.Select(a => a.CreatedAt).ToList());
        var trends = monthly.Select(m => new ResponseTrendPointDto(
            m.Month,
            m.EmailsSent == 0 ? 0m : Math.Round((decimal)m.RepliesReceived / m.EmailsSent * 100m, 1),
            m.EmailsSent,
            m.RepliesReceived)).ToList();

        var upcomingFollowUps = await _db.FollowUps.AsNoTracking()
            .Include(f => f.Application).ThenInclude(a => a.Job)
            .Include(f => f.Contact)
            .Where(f => f.UserId == userId && (f.Status == FollowUpStatus.Pending || f.Status == FollowUpStatus.Snoozed))
            .OrderBy(f => f.DueAt)
            .Take(6)
            .ToListAsync(ct);

        var recentApps = apps.OrderByDescending(a => a.LastActivityAt).Take(6).Select(ApplicationService.MapSummary).ToList();
        var recentThreads = threads.Take(6).Select(t => EmailService.MapThreadSummary(t, t.Job)).ToList();

        return new DashboardSummaryDto(
            totalJobs,
            apps.Count,
            emailsSent,
            repliesReceived,
            responsePct,
            pendingResponses,
            followUpsDue,
            referralsConfirmed,
            interviews,
            offers,
            statusDist,
            monthly,
            trends,
            upcomingFollowUps.Select(f => FollowUpService.Map(f, f.Application.Job)).ToList(),
            recentApps,
            recentThreads);
    }

    public async Task<OutreachAnalyticsDto> GetOutreachAnalyticsAsync(Guid userId, AnalyticsFilterQuery filter, CancellationToken ct = default)
    {
        var appsQ = _db.Applications.AsNoTracking()
            .Include(a => a.Job)
            .Include(a => a.ApplicationContacts).ThenInclude(ac => ac.Contact)
            .Include(a => a.EmailThreads).ThenInclude(t => t.Messages)
            .Where(a => a.UserId == userId && !a.IsDeleted && !a.Job.IsDeleted);

        if (filter.From.HasValue) appsQ = appsQ.Where(a => a.CreatedAt >= filter.From.Value.ToUniversalTime());
        if (filter.To.HasValue) appsQ = appsQ.Where(a => a.CreatedAt <= filter.To.Value.ToUniversalTime());
        if (!string.IsNullOrWhiteSpace(filter.Company))
        {
            var c = filter.Company.Trim().ToLower();
            appsQ = appsQ.Where(a => a.Job.CompanyName.ToLower().Contains(c));
        }
        if (!string.IsNullOrWhiteSpace(filter.Role))
        {
            var r = filter.Role.Trim().ToLower();
            appsQ = appsQ.Where(a => a.Job.Title.ToLower().Contains(r));
        }
        if (filter.Status.HasValue) appsQ = appsQ.Where(a => a.Status == filter.Status.Value);

        var apps = await appsQ.ToListAsync(ct);
        var allMessages = apps.SelectMany(a => a.EmailThreads).SelectMany(t => t.Messages).ToList();
        var sentThreads = apps.SelectMany(a => a.EmailThreads).Where(t => t.Messages.Any(m => m.Direction == EmailDirection.Outgoing)).ToList();
        var repliedThreads = sentThreads.Where(t => t.Messages.Any(m => m.Direction == EmailDirection.Incoming)).ToList();

        int outreachCount = allMessages.Count(m => m.Direction == EmailDirection.Outgoing);
        decimal responseRate = sentThreads.Count == 0 ? 0m : Math.Round((decimal)repliedThreads.Count / sentThreads.Count * 100m, 1);

        int appsWithOutreach = apps.Count(a => a.EmailThreads.Any() || a.Status >= ApplicationStatus.OutreachSent);
        decimal referralRate = appsWithOutreach == 0 ? 0m : Math.Round((decimal)apps.Count(a => a.Status >= ApplicationStatus.ReferralConfirmed && a.Status <= ApplicationStatus.Offer) / appsWithOutreach * 100m, 1);
        decimal appConversion = apps.Count == 0 ? 0m : Math.Round((decimal)apps.Count(a => a.Status >= ApplicationStatus.Applied && a.Status <= ApplicationStatus.Offer) / apps.Count * 100m, 1);
        decimal interviewConversion = apps.Count == 0 ? 0m : Math.Round((decimal)apps.Count(a => a.Status == ApplicationStatus.Interview || a.Status == ApplicationStatus.Offer) / apps.Count * 100m, 1);
        decimal offerConversion = apps.Count == 0 ? 0m : Math.Round((decimal)apps.Count(a => a.Status == ApplicationStatus.Offer) / apps.Count * 100m, 1);

        var companyActivity = apps
            .GroupBy(a => a.Job.CompanyName)
            .Select(g => new CompanyActivityDto(
                g.Key,
                g.Select(x => x.JobId).Distinct().Count(),
                g.Count(),
                g.SelectMany(x => x.EmailThreads).SelectMany(t => t.Messages).Count(m => m.Direction == EmailDirection.Outgoing),
                g.SelectMany(x => x.EmailThreads).SelectMany(t => t.Messages).Count(m => m.Direction == EmailDirection.Incoming),
                g.Count(x => x.Status == ApplicationStatus.Interview || x.Status == ApplicationStatus.Offer)))
            .OrderByDescending(c => c.EmailsSent)
            .ThenByDescending(c => c.ApplicationsCount)
            .ToList();

        var sourceBreakdown = apps
            .Select(a => a.Job)
            .DistinctBy(j => j.Id)
            .GroupBy(j => j.SourceMethod)
            .Select(g => new SourceBreakdownDto(g.Key, g.Key.ToString(), g.Count()))
            .ToList();

        var contactStats = apps
            .SelectMany(a => a.ApplicationContacts)
            .Where(ac => ac.OutreachStatus != ContactOutreachStatus.NotContacted)
            .GroupBy(ac => ac.Contact.RelationshipType)
            .Select(g =>
            {
                var contacted = g.Count();
                var replied = g.Count(x => x.OutreachStatus == ContactOutreachStatus.Replied || x.OutreachStatus == ContactOutreachStatus.Referred);
                var rate = contacted == 0 ? 0m : Math.Round((decimal)replied / contacted * 100m, 1);
                return new RelationshipStatDto(g.Key, g.Key.ToString(), contacted, replied, rate);
            })
            .ToList();

        var monthly = BuildMonthlyActivity(allMessages, apps.Select(a => a.CreatedAt).ToList());

        return new OutreachAnalyticsDto(
            outreachCount,
            responseRate,
            referralRate,
            appConversion,
            interviewConversion,
            offerConversion,
            companyActivity,
            sourceBreakdown,
            contactStats,
            monthly);
    }

    private static List<MonthlyActivityDto> BuildMonthlyActivity(List<Domain.Entities.EmailMessage> messages, List<DateTime> appDates)
    {
        var now = DateTime.UtcNow;
        var result = new List<MonthlyActivityDto>();
        for (int i = 5; i >= 0; i--)
        {
            var dt = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(-i);
            var next = dt.AddMonths(1);
            result.Add(new MonthlyActivityDto(
                dt.ToString("MMM yyyy"),
                messages.Count(m => m.Direction == EmailDirection.Outgoing && m.SentAt >= dt && m.SentAt < next),
                messages.Count(m => m.Direction == EmailDirection.Incoming && m.SentAt >= dt && m.SentAt < next),
                appDates.Count(d => d >= dt && d < next)));
        }
        return result;
    }
}
