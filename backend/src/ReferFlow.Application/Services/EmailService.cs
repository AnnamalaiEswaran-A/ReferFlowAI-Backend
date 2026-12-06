using Microsoft.EntityFrameworkCore;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Domain.Entities;
using ReferFlow.Domain.Enums;
using ReferFlow.Domain.Exceptions;

namespace ReferFlow.Application.Services;

public interface IEmailService
{
    Task<List<EmailAccountDto>> GetAccountsAsync(Guid userId, CancellationToken ct = default);
    Task<ConnectEmailUrlResponse> GetGmailAuthUrlAsync(Guid userId, string redirectUri, CancellationToken ct = default);
    Task<EmailAccountDto> ConnectGmailAccountAsync(Guid userId, ConnectEmailAccountRequest request, CancellationToken ct = default);
    Task DisconnectAccountAsync(Guid userId, Guid accountId, CancellationToken ct = default);
    Task<EmailThreadDetailDto> SendOutreachEmailAsync(Guid userId, SendEmailRequest request, CancellationToken ct = default);
    Task<EmailThreadDetailDto> ReplyToThreadAsync(Guid userId, Guid threadId, ReplyEmailThreadRequest request, CancellationToken ct = default);
    Task<PagedResult<EmailThreadSummaryDto>> GetThreadsAsync(Guid userId, bool? unmatchedOnly, bool? importantOnly, Guid? applicationId, string? search, int page = 1, int pageSize = 25, CancellationToken ct = default, bool? bouncedOnly = null);
    Task<EmailThreadDetailDto> GetThreadDetailAsync(Guid userId, Guid threadId, CancellationToken ct = default);
    Task<EmailThreadDetailDto> MatchThreadToApplicationAsync(Guid userId, Guid threadId, MatchEmailThreadRequest request, CancellationToken ct = default);
    Task<EmailThreadDetailDto> UpdateThreadMetadataAsync(Guid userId, Guid threadId, UpdateThreadNotesRequest request, CancellationToken ct = default);
}

public class EmailService : IEmailService
{
    private readonly IApplicationDbContext _db;
    private readonly IGmailIntegrationService _gmail;
    private readonly ITokenEncryptionService _encryption;
    private readonly IFileStorageService _storage;
    private readonly INotificationService _notifications;
    private readonly ITemporaryResumeStore? _tempResumes;
    private readonly IBackgroundJobScheduler? _scheduler;

    public EmailService(
        IApplicationDbContext db,
        IGmailIntegrationService gmail,
        ITokenEncryptionService encryption,
        IFileStorageService storage,
        INotificationService notifications,
        ITemporaryResumeStore? tempResumes = null,
        IBackgroundJobScheduler? scheduler = null)
    {
        _db = db;
        _gmail = gmail;
        _encryption = encryption;
        _storage = storage;
        _notifications = notifications;
        _tempResumes = tempResumes;
        _scheduler = scheduler;
    }

    public async Task<List<EmailAccountDto>> GetAccountsAsync(Guid userId, CancellationToken ct = default)
    {
        var accounts = await _db.EmailAccounts
            .AsNoTracking()
            .Where(a => a.UserId == userId)
            .OrderByDescending(a => a.IsActive)
            .ThenBy(a => a.EmailAddress)
            .ToListAsync(ct);

        return accounts.Select(MapAccount).ToList();
    }

    public Task<ConnectEmailUrlResponse> GetGmailAuthUrlAsync(Guid userId, string redirectUri, CancellationToken ct = default)
    {
        var state = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{userId}:{Guid.NewGuid():N}"));
        var url = _gmail.BuildAuthorizationUrl(userId, state);
        return Task.FromResult(new ConnectEmailUrlResponse(url, state));
    }

    public async Task<EmailAccountDto> ConnectGmailAccountAsync(Guid userId, ConnectEmailAccountRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.AuthorizationCode))
            throw new DomainException("Authorization code is required to connect a Gmail account.", "MISSING_AUTH_CODE");

        var tokens = await _gmail.ExchangeCodeAsync(request.AuthorizationCode, request.RedirectUri ?? string.Empty, ct);

        var emailLower = tokens.EmailAddress.Trim().ToLowerInvariant();
        var account = await _db.EmailAccounts.FirstOrDefaultAsync(a => a.UserId == userId && a.EmailAddress.ToLower() == emailLower, ct);
        if (account is null)
        {
            account = new EmailAccount
            {
                UserId = userId,
                Provider = EmailProvider.Gmail,
                EmailAddress = tokens.EmailAddress.Trim()
            };
            _db.EmailAccounts.Add(account);
        }

        account.DisplayName = tokens.DisplayName;
        account.EncryptedAccessToken = _encryption.Encrypt(tokens.AccessToken);
        account.EncryptedRefreshToken = _encryption.Encrypt(tokens.RefreshToken);
        account.TokenExpiresAt = tokens.ExpiresAt;
        account.Scopes = tokens.Scopes;
        account.SyncStatus = EmailAccountSyncStatus.Connected;
        account.LastSyncError = null;
        account.IsActive = true;
        account.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(ct);

        // Register Gmail Pub/Sub watch if supported
        var watch = await _gmail.RegisterWatchAsync(account, ct);
        if (watch is not null)
        {
            account.LastHistoryId = watch.HistoryId;
            account.WatchExpiration = watch.ExpirationUtc;
            await _db.SaveChangesAsync(ct);
        }

        return MapAccount(account);
    }

    public async Task DisconnectAccountAsync(Guid userId, Guid accountId, CancellationToken ct = default)
    {
        var account = await _db.EmailAccounts.FirstOrDefaultAsync(a => a.Id == accountId && a.UserId == userId, ct)
            ?? throw new NotFoundException("EmailAccount", accountId);

        account.IsActive = false;
        account.SyncStatus = EmailAccountSyncStatus.Disconnected;
        account.EncryptedAccessToken = string.Empty;
        account.EncryptedRefreshToken = string.Empty;
        account.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    public async Task<EmailThreadDetailDto> SendOutreachEmailAsync(Guid userId, SendEmailRequest request, CancellationToken ct = default)
    {
        var account = await _db.EmailAccounts.FirstOrDefaultAsync(a => a.Id == request.EmailAccountId && a.UserId == userId && a.IsActive, ct)
            ?? throw new NotFoundException("EmailAccount", request.EmailAccountId);

        var app = await _db.Applications
            .Include(a => a.Job)
            .FirstOrDefaultAsync(a => a.Id == request.ApplicationId && a.UserId == userId && !a.IsDeleted, ct)
            ?? throw new NotFoundException("Application", request.ApplicationId);

        var contact = await _db.Contacts
            .FirstOrDefaultAsync(c => c.Id == request.ContactId && c.UserId == userId && !c.IsDeleted, ct)
            ?? throw new NotFoundException("Contact", request.ContactId);

        // Prevent accidental duplicate initial outreach to the same contact for the same opportunity
        var appContact = await _db.ApplicationContacts
            .FirstOrDefaultAsync(ac => ac.ApplicationId == app.Id && ac.ContactId == contact.Id && ac.UserId == userId, ct);

        if (appContact is not null && (appContact.OutreachStatus == ContactOutreachStatus.EmailSent || appContact.OutreachStatus == ContactOutreachStatus.AwaitingReply))
        {
            throw new ConflictException(
                $"An outreach email was already sent to {contact.Name} for {app.Job.Title}. Reply on the existing thread instead.",
                "DUPLICATE_CONTACT_OUTREACH");
        }

        if (appContact is null)
        {
            appContact = new ApplicationContact
            {
                UserId = userId,
                ApplicationId = app.Id,
                ContactId = contact.Id
            };
            _db.ApplicationContacts.Add(appContact);
        }

        var attachments = await LoadAttachmentUploadsAsync(
            userId,
            request.AttachResume ? request.ResumeVersionId : null,
            ct,
            request.AttachResume ? request.TempResumeId : null);

        var sendResult = await _gmail.SendEmailAsync(account, new GmailSendRequest(
            contact.Email,
            contact.Name,
            request.Subject.Trim(),
            request.BodyText,
            request.BodyHtml,
            ProviderThreadId: null,
            InReplyToMessageId: null,
            Attachments: attachments), ct);

        var probeGroupTag = !string.IsNullOrWhiteSpace(request.ProbeGroupId)
            ? $"[PatternProbe:{request.ProbeGroupId.Trim()}]"
            : null;

        var thread = new EmailThread
        {
            UserId = userId,
            EmailAccountId = account.Id,
            EmailAccount = account,
            ApplicationId = app.Id,
            Application = app,
            JobId = app.JobId,
            Job = app.Job,
            ContactId = contact.Id,
            Contact = contact,
            ProviderThreadId = sendResult.ProviderThreadId,
            Subject = request.Subject.Trim(),
            Status = EmailThreadStatus.AwaitingReply,
            IsUnmatched = false,
            LastMessageAt = sendResult.SentAt,
            InternalNotes = probeGroupTag
        };
        _db.EmailThreads.Add(thread);

        var msg = new EmailMessage
        {
            UserId = userId,
            EmailThreadId = thread.Id,
            EmailThread = thread,
            EmailAccountId = account.Id,
            ProviderMessageId = sendResult.ProviderMessageId,
            RfcMessageId = sendResult.RfcMessageId,
            Direction = EmailDirection.Outgoing,
            FromEmail = account.EmailAddress,
            FromName = account.DisplayName,
            ToEmail = contact.Email,
            ToName = contact.Name,
            Subject = request.Subject.Trim(),
            BodyText = request.BodyText,
            BodyHtml = request.BodyHtml,
            SentAt = sendResult.SentAt,
            ProviderStatus = "Sent",
            HasAttachments = attachments.Count > 0
        };
        _db.EmailMessages.Add(msg);

        foreach (var att in attachments)
        {
            _db.EmailAttachments.Add(new EmailAttachment
            {
                UserId = userId,
                EmailMessageId = msg.Id,
                FileName = att.FileName,
                ContentType = att.ContentType,
                SizeBytes = att.Content.Length
            });
        }

        // Update contact outreach status & application status
        appContact.OutreachStatus = ContactOutreachStatus.AwaitingReply;
        appContact.LastContactedAt = sendResult.SentAt;
        appContact.UpdatedAt = DateTime.UtcNow;

        if (app.Status == ApplicationStatus.Draft)
        {
            var prev = app.Status;
            app.Status = ApplicationStatus.OutreachSent;
            _db.ApplicationStatusHistory.Add(new ApplicationStatusHistory
            {
                UserId = userId,
                ApplicationId = app.Id,
                FromStatus = prev,
                ToStatus = ApplicationStatus.OutreachSent,
                Reason = $"Referral outreach sent to {contact.Name}"
            });
        }
        app.LastActivityAt = sendResult.SentAt;

        if (request.CreateFollowUpReminder)
        {
            var profile = await _db.UserProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId, ct);
            var days = request.FollowUpAfterDays ?? profile?.DefaultFollowUpIntervalDays ?? 4;
            var dueAt = DateTime.UtcNow.AddDays(days);

            var hasPendingFollowUp = await _db.FollowUps.AnyAsync(f =>
                f.UserId == userId &&
                f.ApplicationId == app.Id &&
                f.ContactId == contact.Id &&
                (f.Status == FollowUpStatus.Pending || f.Status == FollowUpStatus.Snoozed), ct);

            if (!hasPendingFollowUp && probeGroupTag is not null)
            {
                var siblingProbeContactIds = await _db.EmailThreads
                    .Where(t => t.UserId == userId &&
                                t.ApplicationId == app.Id &&
                                t.ContactId.HasValue &&
                                t.InternalNotes != null &&
                                t.InternalNotes.Contains(probeGroupTag))
                    .Select(t => t.ContactId!.Value)
                    .ToListAsync(ct);

                if (siblingProbeContactIds.Count > 0)
                {
                    hasPendingFollowUp = await _db.FollowUps.AnyAsync(f =>
                        f.UserId == userId &&
                        f.ApplicationId == app.Id &&
                        f.ContactId.HasValue &&
                        siblingProbeContactIds.Contains(f.ContactId.Value) &&
                        (f.Status == FollowUpStatus.Pending || f.Status == FollowUpStatus.Snoozed), ct);
                }
            }

            if (!hasPendingFollowUp)
            {
                _db.FollowUps.Add(new FollowUp
                {
                    UserId = userId,
                    ApplicationId = app.Id,
                    ContactId = contact.Id,
                    EmailThreadId = thread.Id,
                    Title = $"Follow up with {contact.Name} on {app.Job.Title}",
                    DueAt = dueAt,
                    Status = FollowUpStatus.Pending
                });
                app.NextFollowUpAt = dueAt;
            }
        }

        _db.ActivityLogs.Add(new ActivityLog
        {
            UserId = userId,
            Action = "EmailSent",
            EntityType = nameof(EmailThread),
            EntityId = thread.Id
        });

        await _db.SaveChangesAsync(ct);
        if (probeGroupTag is not null)
            _scheduler?.ScheduleEmailSync(account.Id, TimeSpan.FromSeconds(45));
        return await GetThreadDetailAsync(userId, thread.Id, ct);
    }

    public async Task<EmailThreadDetailDto> ReplyToThreadAsync(Guid userId, Guid threadId, ReplyEmailThreadRequest request, CancellationToken ct = default)
    {
        var thread = await _db.EmailThreads
            .Include(t => t.EmailAccount)
            .Include(t => t.Contact)
            .Include(t => t.Application).ThenInclude(a => a!.Job)
            .Include(t => t.Messages)
            .FirstOrDefaultAsync(t => t.Id == threadId && t.UserId == userId, ct)
            ?? throw new NotFoundException("EmailThread", threadId);

        if (!thread.EmailAccount.IsActive)
            throw new DomainException("The connected email account for this thread is inactive.", "ACCOUNT_INACTIVE");

        var lastMsg = thread.Messages.OrderByDescending(m => m.SentAt).FirstOrDefault();
        var toEmail = thread.Contact?.Email ??
            (lastMsg?.Direction == EmailDirection.Incoming ? lastMsg.FromEmail : lastMsg?.ToEmail) ??
            throw new DomainException("Recipient email could not be determined for this thread.", "RECIPIENT_UNKNOWN");
        var toName = thread.Contact?.Name ?? (lastMsg?.Direction == EmailDirection.Incoming ? lastMsg.FromName : lastMsg?.ToName);

        var subject = !string.IsNullOrWhiteSpace(request.SubjectOverride)
            ? request.SubjectOverride.Trim()
            : (thread.Subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) ? thread.Subject : $"Re: {thread.Subject}");

        var attachments = await LoadAttachmentUploadsAsync(userId, request.AttachResume ? request.ResumeVersionId : null, ct);

        var sendResult = await _gmail.SendEmailAsync(thread.EmailAccount, new GmailSendRequest(
            toEmail,
            toName,
            subject,
            request.BodyText,
            request.BodyHtml,
            ProviderThreadId: thread.ProviderThreadId,
            InReplyToMessageId: lastMsg?.RfcMessageId ?? lastMsg?.ProviderMessageId,
            Attachments: attachments), ct);

        var msg = new EmailMessage
        {
            UserId = userId,
            EmailThreadId = thread.Id,
            EmailAccountId = thread.EmailAccountId,
            ProviderMessageId = sendResult.ProviderMessageId,
            RfcMessageId = sendResult.RfcMessageId,
            InReplyTo = lastMsg?.RfcMessageId,
            Direction = EmailDirection.Outgoing,
            FromEmail = thread.EmailAccount.EmailAddress,
            FromName = thread.EmailAccount.DisplayName,
            ToEmail = toEmail,
            ToName = toName,
            Subject = subject,
            BodyText = request.BodyText,
            BodyHtml = request.BodyHtml,
            SentAt = sendResult.SentAt,
            ProviderStatus = "Sent",
            HasAttachments = attachments.Count > 0
        };
        _db.EmailMessages.Add(msg);

        thread.Status = EmailThreadStatus.AwaitingReply;
        thread.LastMessageAt = sendResult.SentAt;
        thread.UpdatedAt = DateTime.UtcNow;

        if (thread.ApplicationId.HasValue && thread.ContactId.HasValue)
        {
            var ac = await _db.ApplicationContacts.FirstOrDefaultAsync(x => x.ApplicationId == thread.ApplicationId && x.ContactId == thread.ContactId, ct);
            if (ac is not null)
            {
                ac.LastContactedAt = sendResult.SentAt;
                ac.OutreachStatus = ContactOutreachStatus.AwaitingReply;
            }
        }

        if (thread.Application is not null)
            thread.Application.LastActivityAt = sendResult.SentAt;

        await _db.SaveChangesAsync(ct);
        return await GetThreadDetailAsync(userId, thread.Id, ct);
    }

    public async Task<PagedResult<EmailThreadSummaryDto>> GetThreadsAsync(
        Guid userId,
        bool? unmatchedOnly,
        bool? importantOnly,
        Guid? applicationId,
        string? search,
        int page = 1,
        int pageSize = 25,
        CancellationToken ct = default,
        bool? bouncedOnly = null)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var q = _db.EmailThreads
            .AsNoTracking()
            .Include(t => t.EmailAccount)
            .Include(t => t.Job)
            .Include(t => t.Contact)
            .Include(t => t.Messages)
            .Where(t => t.UserId == userId);

        if (bouncedOnly == true)
        {
            q = q.Where(t =>
                (t.InternalNotes == null || !t.InternalNotes.Contains("[ProbeSuppressed]")) &&
                (t.Status == EmailThreadStatus.Bounced ||
                t.Messages.Any(m =>
                    m.ProviderStatus == "Bounced" ||
                    m.FromEmail.ToLower().StartsWith("mailer-daemon@") ||
                    m.FromEmail.ToLower().StartsWith("postmaster@") ||
                    m.Subject.ToLower().Contains("delivery status notification (failure)") ||
                    m.BodyText.ToLower().Contains("550 5.4.1") ||
                    m.BodyText.ToLower().Contains("550 5.1.1") ||
                    m.BodyText.ToLower().Contains("recipient address rejected"))));
        }
        else if (unmatchedOnly == true)
        {
            q = q.Where(t =>
                t.IsUnmatched &&
                t.Status != EmailThreadStatus.Bounced &&
                !t.Messages.Any(m =>
                    m.ProviderStatus == "Bounced" ||
                    m.FromEmail.ToLower().StartsWith("mailer-daemon@") ||
                    m.FromEmail.ToLower().StartsWith("postmaster@") ||
                    m.Subject.ToLower().Contains("delivery status notification (failure)") ||
                    m.BodyText.ToLower().Contains("550 5.4.1") ||
                    m.BodyText.ToLower().Contains("550 5.1.1") ||
                    m.BodyText.ToLower().Contains("recipient address rejected")));
        }
        else if (unmatchedOnly == false)
        {
            // Matched tab: ONLY real non-bounced conversations
            q = q.Where(t =>
                !t.IsUnmatched &&
                t.Status != EmailThreadStatus.Bounced &&
                !t.Messages.Any(m =>
                    m.ProviderStatus == "Bounced" ||
                    m.FromEmail.ToLower().StartsWith("mailer-daemon@") ||
                    m.FromEmail.ToLower().StartsWith("postmaster@") ||
                    m.Subject.ToLower().Contains("delivery status notification (failure)") ||
                    m.BodyText.ToLower().Contains("550 5.4.1") ||
                    m.BodyText.ToLower().Contains("550 5.1.1") ||
                    m.BodyText.ToLower().Contains("recipient address rejected")));
        }

        else
        {
            q = q.Where(t => t.InternalNotes == null || !t.InternalNotes.Contains("[ProbeSuppressed]"));
        }

        if (importantOnly == true)
            q = q.Where(t => t.IsImportant);

        if (applicationId.HasValue)
            q = q.Where(t => t.ApplicationId == applicationId.Value);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            q = q.Where(t =>
                t.Subject.ToLower().Contains(term) ||
                (t.Contact != null && (t.Contact.Name.ToLower().Contains(term) || t.Contact.Email.ToLower().Contains(term))) ||
                (t.Job != null && (t.Job.Title.ToLower().Contains(term) || t.Job.CompanyName.ToLower().Contains(term))));
        }

        var total = await q.CountAsync(ct);
        var items = await q.OrderByDescending(t => t.LastMessageAt).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);

        return new PagedResult<EmailThreadSummaryDto>(items.Select(t => MapThreadSummary(t, t.Job)).ToList(), total, page, pageSize);
    }

    public async Task<EmailThreadDetailDto> GetThreadDetailAsync(Guid userId, Guid threadId, CancellationToken ct = default)
    {
        var thread = await _db.EmailThreads
            .AsNoTracking()
            .Include(t => t.EmailAccount)
            .Include(t => t.Job)
            .Include(t => t.Contact)
            .Include(t => t.Messages).ThenInclude(m => m.Attachments)
            .FirstOrDefaultAsync(t => t.Id == threadId && t.UserId == userId, ct)
            ?? throw new NotFoundException("EmailThread", threadId);

        var summary = MapThreadSummary(thread, thread.Job);
        var messages = thread.Messages
            .OrderBy(m => m.SentAt)
            .Select(m => new EmailMessageDto(
                m.Id, m.ProviderMessageId, m.Direction, m.FromEmail, m.FromName,
                m.ToEmail, m.ToName, m.Subject, m.BodyText, m.BodyHtml, m.SentAt,
                m.ProviderStatus, m.HasAttachments,
                m.Attachments.Select(a => new EmailAttachmentDto(a.Id, a.FileName, a.ContentType, a.SizeBytes, a.ProviderAttachmentId)).ToList()))
            .ToList();

        var gmailUrl = !string.IsNullOrWhiteSpace(thread.ProviderThreadId)
            ? $"https://mail.google.com/mail/u/0/#inbox/{thread.ProviderThreadId}"
            : null;

        return new EmailThreadDetailDto(summary, thread.InternalNotes, gmailUrl, messages);
    }

    public async Task<EmailThreadDetailDto> MatchThreadToApplicationAsync(Guid userId, Guid threadId, MatchEmailThreadRequest request, CancellationToken ct = default)
    {
        var thread = await _db.EmailThreads
            .Include(t => t.Messages)
            .FirstOrDefaultAsync(t => t.Id == threadId && t.UserId == userId, ct)
            ?? throw new NotFoundException("EmailThread", threadId);

        var app = await _db.Applications.Include(a => a.Job)
            .FirstOrDefaultAsync(a => a.Id == request.ApplicationId && a.UserId == userId && !a.IsDeleted, ct)
            ?? throw new NotFoundException("Application", request.ApplicationId);

        var contact = await _db.Contacts
            .FirstOrDefaultAsync(c => c.Id == request.ContactId && c.UserId == userId && !c.IsDeleted, ct)
            ?? throw new NotFoundException("Contact", request.ContactId);

        thread.ApplicationId = app.Id;
        thread.JobId = app.JobId;
        thread.ContactId = contact.Id;
        thread.IsUnmatched = false;
        if (thread.Status == EmailThreadStatus.Unmatched)
        {
            thread.Status = thread.Messages.Any(m => m.Direction == EmailDirection.Incoming)
                ? EmailThreadStatus.Replied
                : EmailThreadStatus.Active;
        }
        thread.UpdatedAt = DateTime.UtcNow;

        var ac = await _db.ApplicationContacts.FirstOrDefaultAsync(x => x.ApplicationId == app.Id && x.ContactId == contact.Id, ct);
        if (ac is null)
        {
            ac = new ApplicationContact
            {
                UserId = userId,
                ApplicationId = app.Id,
                ContactId = contact.Id,
                OutreachStatus = thread.Messages.Any(m => m.Direction == EmailDirection.Incoming)
                    ? ContactOutreachStatus.Replied
                    : ContactOutreachStatus.EmailSent,
                LastContactedAt = thread.Messages.Min(m => m.SentAt)
            };
            _db.ApplicationContacts.Add(ac);
        }

        await _db.SaveChangesAsync(ct);
        return await GetThreadDetailAsync(userId, thread.Id, ct);
    }

    public async Task<EmailThreadDetailDto> UpdateThreadMetadataAsync(Guid userId, Guid threadId, UpdateThreadNotesRequest request, CancellationToken ct = default)
    {
        var thread = await _db.EmailThreads.FirstOrDefaultAsync(t => t.Id == threadId && t.UserId == userId, ct)
            ?? throw new NotFoundException("EmailThread", threadId);

        if (request.InternalNotes is not null)
            thread.InternalNotes = request.InternalNotes;
        if (request.IsImportant.HasValue)
            thread.IsImportant = request.IsImportant.Value;
        thread.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(ct);
        return await GetThreadDetailAsync(userId, thread.Id, ct);
    }

    private async Task<List<EmailAttachmentUpload>> LoadAttachmentUploadsAsync(
        Guid userId, Guid? resumeVersionId, CancellationToken ct, Guid? tempResumeId = null)
    {
        var list = new List<EmailAttachmentUpload>();

        if (tempResumeId.HasValue)
        {
            var temp = _tempResumes?.Get(userId, tempResumeId.Value)
                ?? throw new NotFoundException("TemporaryResume", tempResumeId.Value);
            list.Add(new EmailAttachmentUpload(temp.FileName, temp.ContentType, temp.Content));
            return list;
        }

        if (!resumeVersionId.HasValue) return list;

        var rv = await _db.ResumeVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == resumeVersionId.Value && v.UserId == userId, ct)
            ?? throw new NotFoundException("ResumeVersion", resumeVersionId.Value);

        await using var stream = await _storage.OpenReadAsync(rv.StoragePath, ct);
        if (stream is not null)
        {
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, ct);
            list.Add(new EmailAttachmentUpload(rv.FileName, rv.ContentType, ms.ToArray()));
        }
        return list;
    }

    public static EmailAccountDto MapAccount(EmailAccount a) => new(
        a.Id, a.Provider, a.EmailAddress, a.DisplayName, a.SyncStatus, a.LastSyncedAt, a.LastSyncError, a.IsActive,
        a.Scopes.Contains("gmail.modify", StringComparison.OrdinalIgnoreCase));

    public static EmailThreadSummaryDto MapThreadSummary(EmailThread t, Job? job)
    {
        var lastMsg = t.Messages.OrderByDescending(m => m.SentAt).FirstOrDefault();
        var snippet = lastMsg is null ? null : (lastMsg.BodyText.Length > 140 ? lastMsg.BodyText[..140] + "..." : lastMsg.BodyText);

        var hasBounceMessage = t.Status == EmailThreadStatus.Bounced || t.Messages.Any(m =>
            m.ProviderStatus == "Bounced" ||
            m.FromEmail.StartsWith("mailer-daemon@", StringComparison.OrdinalIgnoreCase) ||
            m.FromEmail.StartsWith("postmaster@", StringComparison.OrdinalIgnoreCase) ||
            m.Subject.Contains("Delivery Status Notification (Failure)", StringComparison.OrdinalIgnoreCase) ||
            m.BodyText.Contains("550 5.4.1", StringComparison.OrdinalIgnoreCase) ||
            m.BodyText.Contains("550 5.1.1", StringComparison.OrdinalIgnoreCase) ||
            m.BodyText.Contains("Recipient address rejected", StringComparison.OrdinalIgnoreCase));

        return new EmailThreadSummaryDto(
            t.Id,
            t.EmailAccountId,
            t.EmailAccount?.EmailAddress ?? string.Empty,
            t.ApplicationId,
            t.JobId,
            job?.Title ?? t.Job?.Title,
            job?.CompanyName ?? t.Job?.CompanyName,
            t.ContactId,
            t.Contact?.Name,
            t.Contact?.Email,
            t.ProviderThreadId,
            t.Subject,
            hasBounceMessage ? EmailThreadStatus.Bounced : t.Status,
            t.IsImportant,
            t.IsUnmatched,
            t.LastMessageAt,
            t.Messages.Count,
            snippet);
    }
}
