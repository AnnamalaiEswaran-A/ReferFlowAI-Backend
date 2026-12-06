using ReferFlow.Domain.Common;
using ReferFlow.Domain.Enums;

namespace ReferFlow.Domain.Entities;

public class EmailAccount : BaseEntity, IUserOwnedEntity
{
    public Guid UserId { get; set; }
    public EmailProvider Provider { get; set; } = EmailProvider.Gmail;
    public string EmailAddress { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public string EncryptedAccessToken { get; set; } = string.Empty;
    public string EncryptedRefreshToken { get; set; } = string.Empty;
    public DateTime? TokenExpiresAt { get; set; }
    public string Scopes { get; set; } = string.Empty;
    public string? LastHistoryId { get; set; }
    public DateTime? WatchExpiration { get; set; }
    public EmailAccountSyncStatus SyncStatus { get; set; } = EmailAccountSyncStatus.Connected;
    public DateTime? LastSyncedAt { get; set; }
    public string? LastSyncError { get; set; }
    public bool IsActive { get; set; } = true;
}

public class EmailThread : BaseEntity, IUserOwnedEntity
{
    public Guid UserId { get; set; }
    public Guid EmailAccountId { get; set; }
    public EmailAccount EmailAccount { get; set; } = null!;
    public Guid? ApplicationId { get; set; }
    public Application? Application { get; set; }
    public Guid? JobId { get; set; }
    public Job? Job { get; set; }
    public Guid? ContactId { get; set; }
    public Contact? Contact { get; set; }
    public string ProviderThreadId { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public EmailThreadStatus Status { get; set; } = EmailThreadStatus.Active;
    public bool IsImportant { get; set; }
    public bool IsUnmatched { get; set; }
    public DateTime LastMessageAt { get; set; } = DateTime.UtcNow;
    public string? InternalNotes { get; set; }
    public ICollection<EmailMessage> Messages { get; set; } = new List<EmailMessage>();
}

public class EmailMessage : BaseEntity, IUserOwnedEntity
{
    public Guid UserId { get; set; }
    public Guid EmailThreadId { get; set; }
    public EmailThread EmailThread { get; set; } = null!;
    public Guid EmailAccountId { get; set; }
    public string ProviderMessageId { get; set; } = string.Empty;
    public string? RfcMessageId { get; set; }
    public string? InReplyTo { get; set; }
    public EmailDirection Direction { get; set; }
    public string FromEmail { get; set; } = string.Empty;
    public string? FromName { get; set; }
    public string ToEmail { get; set; } = string.Empty;
    public string? ToName { get; set; }
    public string Subject { get; set; } = string.Empty;
    public string BodyText { get; set; } = string.Empty;
    public string? BodyHtml { get; set; }
    public DateTime SentAt { get; set; } = DateTime.UtcNow;
    public string ProviderStatus { get; set; } = "Synced";
    public bool HasAttachments { get; set; }
    public ICollection<EmailAttachment> Attachments { get; set; } = new List<EmailAttachment>();
}

public class EmailAttachment : BaseEntity, IUserOwnedEntity
{
    public Guid UserId { get; set; }
    public Guid EmailMessageId { get; set; }
    public EmailMessage EmailMessage { get; set; } = null!;
    public string FileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = "application/octet-stream";
    public long SizeBytes { get; set; }
    public string? ProviderAttachmentId { get; set; }
    public string? StoragePath { get; set; }
}
