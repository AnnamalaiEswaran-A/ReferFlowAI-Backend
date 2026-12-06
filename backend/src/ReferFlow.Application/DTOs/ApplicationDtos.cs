using ReferFlow.Domain.Enums;

namespace ReferFlow.Application.DTOs;

public record ApplicationDto(
    Guid Id,
    Guid JobId,
    string JobTitle,
    string CompanyName,
    string? ExternalJobId,
    string? Location,
    WorkMode WorkMode,
    ApplicationStatus Status,
    DateTime? AppliedAt,
    DateTime LastActivityAt,
    DateTime? NextFollowUpAt,
    string? Notes,
    int ContactCount,
    int ThreadCount,
    int PendingFollowUpCount,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public record ApplicationDetailDto(
    ApplicationDto Summary,
    JobDto Job,
    List<ApplicationContactDto> Contacts,
    List<ApplicationStatusHistoryDto> StatusHistory,
    List<EmailThreadSummaryDto> EmailThreads,
    List<FollowUpDto> FollowUps,
    List<NoteDto> Notes);

public record ApplicationStatusHistoryDto(
    Guid Id,
    ApplicationStatus? FromStatus,
    ApplicationStatus ToStatus,
    string? Reason,
    DateTime ChangedAt);

public record CreateApplicationRequest(
    Guid JobId,
    ApplicationStatus InitialStatus = ApplicationStatus.Draft,
    string? Notes = null);

public record UpdateApplicationStatusRequest(
    ApplicationStatus Status,
    string? Reason = null);

public record ApplicationFilterQuery(
    string? Search = null,
    ApplicationStatus? Status = null,
    string? Company = null,
    string? SortBy = "LastActivityAt",
    bool SortDesc = true,
    int Page = 1,
    int PageSize = 20);

public record NoteDto(Guid Id, string Content, DateTime CreatedAt);
public record CreateNoteRequest(Guid? ApplicationId, Guid? JobId, Guid? ContactId, Guid? EmailThreadId, string Content);
