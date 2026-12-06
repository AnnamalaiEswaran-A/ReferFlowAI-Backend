using ReferFlow.Domain.Enums;

namespace ReferFlow.Application.DTOs;

public record FollowUpDto(
    Guid Id,
    Guid ApplicationId,
    string JobTitle,
    string CompanyName,
    Guid? ContactId,
    string? ContactName,
    string? ContactEmail,
    Guid? EmailThreadId,
    string Title,
    string? Notes,
    DateTime DueAt,
    DateTime? SnoozedUntil,
    FollowUpStatus Status,
    bool IsOverdue,
    bool IsAutoPausedOnReply,
    DateTime? CompletedAt);

public record CreateFollowUpRequest(
    Guid ApplicationId,
    Guid? ContactId,
    Guid? EmailThreadId,
    string Title,
    string? Notes,
    DateTime DueAt);

public record UpdateFollowUpRequest(
    string Title,
    string? Notes,
    DateTime DueAt,
    DateTime? SnoozedUntil = null,
    FollowUpStatus? Status = null);

public record SnoozeFollowUpRequest(DateTime SnoozeUntil);
