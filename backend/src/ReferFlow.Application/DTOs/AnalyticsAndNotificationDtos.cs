using ReferFlow.Domain.Enums;

namespace ReferFlow.Application.DTOs;

public record DashboardSummaryDto(
    int TotalTrackedJobs,
    int TotalApplications,
    int ReferralEmailsSent,
    int RepliesReceived,
    decimal ResponsePercentage,
    int PendingResponses,
    int FollowUpsDue,
    int ReferralsConfirmed,
    int Interviews,
    int Offers,
    List<StatusCountDto> StatusDistribution,
    List<MonthlyActivityDto> MonthlyOutreachActivity,
    List<ResponseTrendPointDto> ResponseRateTrends,
    List<FollowUpDto> UpcomingFollowUps,
    List<ApplicationDto> RecentlyUpdatedApplications,
    List<EmailThreadSummaryDto> RecentEmailConversations);

public record StatusCountDto(ApplicationStatus Status, string Label, int Count);
public record MonthlyActivityDto(string Month, int EmailsSent, int RepliesReceived, int ApplicationsCreated);
public record ResponseTrendPointDto(string Period, decimal ResponseRatePercent, int Sent, int Replied);

public record OutreachAnalyticsDto(
    int TotalOutreachSent,
    decimal ResponseRatePercent,
    decimal ReferralConversionRatePercent,
    decimal ApplicationConversionRatePercent,
    decimal InterviewConversionRatePercent,
    decimal OfferConversionRatePercent,
    List<CompanyActivityDto> CompanyWiseActivity,
    List<SourceBreakdownDto> JobSourceAnalysis,
    List<RelationshipStatDto> ContactResponseStats,
    List<MonthlyActivityDto> MonthlyPerformance);

public record CompanyActivityDto(string CompanyName, int JobsCount, int ApplicationsCount, int EmailsSent, int RepliesReceived, int Interviews);
public record SourceBreakdownDto(JobSourceMethod SourceMethod, string Label, int Count);
public record RelationshipStatDto(ContactRelationshipType RelationshipType, string Label, int Contacted, int Replied, decimal ResponseRatePercent);

public record AnalyticsFilterQuery(
    DateTime? From = null,
    DateTime? To = null,
    string? Company = null,
    string? Role = null,
    ApplicationStatus? Status = null);

public record NotificationDto(
    Guid Id,
    NotificationType Type,
    string Title,
    string Message,
    string? EntityType,
    Guid? EntityId,
    bool IsRead,
    DateTime CreatedAt);
