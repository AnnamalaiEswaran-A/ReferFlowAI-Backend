using ReferFlow.Domain.Enums;

namespace ReferFlow.Application.DTOs;

public record EmailAccountDto(
    Guid Id,
    EmailProvider Provider,
    string EmailAddress,
    string? DisplayName,
    EmailAccountSyncStatus SyncStatus,
    DateTime? LastSyncedAt,
    string? LastSyncError,
    bool IsActive,
    bool CanTrashBounces = false);

public record ConnectEmailAccountRequest(
    string AuthorizationCode,
    string? RedirectUri);

public record ConnectEmailUrlResponse(string AuthorizationUrl, string State);

public record SendEmailRequest(
    Guid EmailAccountId,
    Guid ApplicationId,
    Guid ContactId,
    string Subject,
    string BodyText,
    string? BodyHtml = null,
    Guid? ResumeVersionId = null,
    bool AttachResume = false,
    bool CreateFollowUpReminder = true,
    int? FollowUpAfterDays = null,
    Guid? TempResumeId = null,
    string? ProbeGroupId = null);

public record ReplyEmailThreadRequest(
    string BodyText,
    string? BodyHtml = null,
    string? SubjectOverride = null,
    Guid? ResumeVersionId = null,
    bool AttachResume = false);

public record EmailThreadSummaryDto(
    Guid Id,
    Guid EmailAccountId,
    string AccountEmail,
    Guid? ApplicationId,
    Guid? JobId,
    string? JobTitle,
    string? CompanyName,
    Guid? ContactId,
    string? ContactName,
    string? ContactEmail,
    string ProviderThreadId,
    string Subject,
    EmailThreadStatus Status,
    bool IsImportant,
    bool IsUnmatched,
    DateTime LastMessageAt,
    int MessageCount,
    string? LastMessageSnippet);

public record EmailThreadDetailDto(
    EmailThreadSummaryDto Summary,
    string? InternalNotes,
    string? ExternalGmailUrl,
    List<EmailMessageDto> Messages);

public record EmailMessageDto(
    Guid Id,
    string ProviderMessageId,
    EmailDirection Direction,
    string FromEmail,
    string? FromName,
    string ToEmail,
    string? ToName,
    string Subject,
    string BodyText,
    string? BodyHtml,
    DateTime SentAt,
    string ProviderStatus,
    bool HasAttachments,
    List<EmailAttachmentDto> Attachments);

public record EmailAttachmentDto(
    Guid Id,
    string FileName,
    string ContentType,
    long SizeBytes,
    string? ProviderAttachmentId);

public record MatchEmailThreadRequest(Guid ApplicationId, Guid ContactId);
public record UpdateThreadNotesRequest(string? InternalNotes, bool? IsImportant = null);

public record EmailSyncResultDto(
    int AccountsSynced,
    int NewMessagesImported,
    int ThreadsMatched,
    int UnmatchedMessages,
    List<string> Warnings);
