using ReferFlow.Domain.Common;
using ReferFlow.Domain.Enums;

namespace ReferFlow.Domain.Entities;

public class FollowUp : BaseEntity, IUserOwnedEntity
{
    public Guid UserId { get; set; }
    public Guid ApplicationId { get; set; }
    public Application Application { get; set; } = null!;
    public Guid? ContactId { get; set; }
    public Contact? Contact { get; set; }
    public Guid? EmailThreadId { get; set; }
    public EmailThread? EmailThread { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Notes { get; set; }
    public DateTime DueAt { get; set; }
    public DateTime? SnoozedUntil { get; set; }
    public FollowUpStatus Status { get; set; } = FollowUpStatus.Pending;
    public DateTime? CompletedAt { get; set; }
    public bool IsAutoPausedOnReply { get; set; }
}

public class Note : BaseEntity, IUserOwnedEntity
{
    public Guid UserId { get; set; }
    public Guid? ApplicationId { get; set; }
    public Guid? JobId { get; set; }
    public Guid? ContactId { get; set; }
    public Guid? EmailThreadId { get; set; }
    public string Content { get; set; } = string.Empty;
}

public class Notification : BaseEntity, IUserOwnedEntity
{
    public Guid UserId { get; set; }
    public NotificationType Type { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? EntityType { get; set; }
    public Guid? EntityId { get; set; }
    public bool IsRead { get; set; }
}

public class ActivityLog : BaseEntity, IUserOwnedEntity
{
    public Guid UserId { get; set; }
    public string Action { get; set; } = string.Empty;
    public string EntityType { get; set; } = string.Empty;
    public Guid? EntityId { get; set; }
    public string? MetadataJson { get; set; }
}

public class AIEmailGeneration : BaseEntity, IUserOwnedEntity
{
    public Guid UserId { get; set; }
    public Guid? ApplicationId { get; set; }
    public Guid? ContactId { get; set; }
    public Guid? ResumeVersionId { get; set; }
    public EmailType EmailType { get; set; }
    public EmailTone Tone { get; set; }
    public string PromptSummary { get; set; } = string.Empty;
    public string GeneratedSubject { get; set; } = string.Empty;
    public string GeneratedBody { get; set; } = string.Empty;
    public string ModelUsed { get; set; } = string.Empty;
    public bool IsDraftSaved { get; set; }
}
