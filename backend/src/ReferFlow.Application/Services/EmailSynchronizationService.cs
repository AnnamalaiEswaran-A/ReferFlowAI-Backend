using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Domain.Entities;
using ReferFlow.Domain.Enums;

namespace ReferFlow.Application.Services;

public interface IEmailSynchronizationService
{
    Task<EmailSyncResultDto> SyncUserAccountsAsync(Guid userId, CancellationToken ct = default);
    Task<EmailSyncResultDto> SyncAccountAsync(Guid emailAccountId, CancellationToken ct = default);
    Task SyncAllActiveAccountsAsync(CancellationToken ct = default);
}

public class EmailSynchronizationService : IEmailSynchronizationService
{
    private readonly IApplicationDbContext _db;
    private readonly IGmailIntegrationService _gmail;
    private readonly IEmailThreadMatchingService _matcher;
    private readonly INotificationService _notifications;
    private readonly ILogger<EmailSynchronizationService> _logger;

    public EmailSynchronizationService(
        IApplicationDbContext db,
        IGmailIntegrationService gmail,
        IEmailThreadMatchingService matcher,
        INotificationService notifications,
        ILogger<EmailSynchronizationService> logger)
    {
        _db = db;
        _gmail = gmail;
        _matcher = matcher;
        _notifications = notifications;
        _logger = logger;
    }

    public async Task<EmailSyncResultDto> SyncUserAccountsAsync(Guid userId, CancellationToken ct = default)
    {
        var accounts = await _db.EmailAccounts
            .Where(a => a.UserId == userId && a.IsActive)
            .Select(a => a.Id)
            .ToListAsync(ct);

        int totalNew = 0, totalMatched = 0, totalUnmatched = 0;
        var warnings = new List<string>();

        foreach (var id in accounts)
        {
            var res = await SyncAccountAsync(id, ct);
            totalNew += res.NewMessagesImported;
            totalMatched += res.ThreadsMatched;
            totalUnmatched += res.UnmatchedMessages;
            warnings.AddRange(res.Warnings);
        }

        return new EmailSyncResultDto(accounts.Count, totalNew, totalMatched, totalUnmatched, warnings);
    }

    public async Task SyncAllActiveAccountsAsync(CancellationToken ct = default)
    {
        var accountIds = await _db.EmailAccounts
            .AsNoTracking()
            .Where(a => a.IsActive)
            .Select(a => a.Id)
            .ToListAsync(ct);

        foreach (var id in accountIds)
        {
            try
            {
                await SyncAccountAsync(id, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Background email sync failed for EmailAccount {AccountId}", id);
            }
        }
    }

    public async Task<EmailSyncResultDto> SyncAccountAsync(Guid emailAccountId, CancellationToken ct = default)
    {
        var account = await _db.EmailAccounts.FirstOrDefaultAsync(a => a.Id == emailAccountId && a.IsActive, ct);
        if (account is null)
            return new EmailSyncResultDto(0, 0, 0, 0, new List<string> { "Email account not found or inactive." });

        var warnings = new List<string>();
        int newMessages = 0, matchedCount = 0, unmatchedCount = 0;

        try
        {
            account.SyncStatus = EmailAccountSyncStatus.Syncing;
            await _db.SaveChangesAsync(ct);

            var batch = await _gmail.SyncMessagesAsync(account, ct);

            foreach (var synced in batch.Messages.OrderBy(m => m.SentAt))
            {
                // Idempotency: skip if ProviderMessageId already stored for this EmailAccount
                var exists = await _db.EmailMessages.AnyAsync(m =>
                    m.EmailAccountId == account.Id && m.ProviderMessageId == synced.ProviderMessageId, ct);
                if (exists) continue;

                var match = await _matcher.MatchIncomingMessageAsync(account, synced, ct);
                var isBounce = EmailBounceDetector.TryParseBounce(synced, account.EmailAddress, out var bounce);
                var thread = match.ExistingThread;

                if (thread is null)
                {
                    thread = new EmailThread
                    {
                        UserId = account.UserId,
                        EmailAccountId = account.Id,
                        ApplicationId = match.ApplicationId,
                        JobId = match.JobId,
                        ContactId = match.ContactId,
                        ProviderThreadId = synced.ProviderThreadId,
                        Subject = synced.Subject,
                        Status = match.IsUnmatched
                            ? EmailThreadStatus.Unmatched
                            : isBounce
                                ? EmailThreadStatus.Bounced
                                : (synced.Direction == EmailDirection.Incoming ? EmailThreadStatus.Replied : EmailThreadStatus.AwaitingReply),
                        IsUnmatched = match.IsUnmatched,
                        LastMessageAt = synced.SentAt
                    };
                    _db.EmailThreads.Add(thread);
                }
                else
                {
                    if (synced.SentAt > thread.LastMessageAt)
                        thread.LastMessageAt = synced.SentAt;
                    if (!thread.IsUnmatched && synced.Direction == EmailDirection.Incoming)
                        thread.Status = isBounce ? EmailThreadStatus.Bounced : EmailThreadStatus.Replied;
                    thread.UpdatedAt = DateTime.UtcNow;
                }

                var msg = new EmailMessage
                {
                    UserId = account.UserId,
                    EmailThreadId = thread.Id,
                    EmailThread = thread,
                    EmailAccountId = account.Id,
                    ProviderMessageId = synced.ProviderMessageId,
                    RfcMessageId = synced.RfcMessageId,
                    InReplyTo = synced.InReplyTo,
                    Direction = synced.Direction,
                    FromEmail = synced.FromEmail,
                    FromName = synced.FromName,
                    ToEmail = synced.ToEmail,
                    ToName = synced.ToName,
                    Subject = synced.Subject,
                    BodyText = synced.BodyText,
                    BodyHtml = synced.BodyHtml,
                    SentAt = synced.SentAt,
                    ProviderStatus = isBounce ? "Bounced" : "Synced",
                    HasAttachments = synced.Attachments.Count > 0
                };
                _db.EmailMessages.Add(msg);

                foreach (var att in synced.Attachments)
                {
                    _db.EmailAttachments.Add(new EmailAttachment
                    {
                        UserId = account.UserId,
                        EmailMessageId = msg.Id,
                        FileName = att.FileName,
                        ContentType = att.ContentType,
                        SizeBytes = att.SizeBytes,
                        ProviderAttachmentId = att.ProviderAttachmentId
                    });
                }

                newMessages++;
                if (match.IsUnmatched) unmatchedCount++; else matchedCount++;

                // Handle bounce / undeliverable notices separately from genuine human replies
                if (isBounce && bounce is not null)
                {
                    var trashedFromGmail = await _gmail.TrashMessageAsync(account, synced.ProviderMessageId, ct);
                    if (trashedFromGmail)
                    {
                        thread.InternalNotes = string.IsNullOrWhiteSpace(thread.InternalNotes)
                            ? "[AutoTrashedBounce]"
                            : (thread.InternalNotes.Contains("[AutoTrashedBounce]", StringComparison.Ordinal)
                                ? thread.InternalNotes
                                : $"{thread.InternalNotes} [AutoTrashedBounce]");
                    }

                    var bouncedAddr = bounce.BouncedRecipientEmail;
                    var bouncedContact = thread.ContactId.HasValue
                        ? await _db.Contacts.FirstOrDefaultAsync(c => c.Id == thread.ContactId.Value, ct)
                        : await _db.Contacts.FirstOrDefaultAsync(c =>
                            c.UserId == account.UserId && !c.IsDeleted && c.Email.ToLower() == bouncedAddr, ct);

                    if (bouncedContact is not null && (bouncedContact.Notes is null || !bouncedContact.Notes.Contains("[Bounced", StringComparison.OrdinalIgnoreCase)))
                    {
                        bouncedContact.Notes = string.IsNullOrWhiteSpace(bouncedContact.Notes)
                            ? $"[Bounced: {bounce.DiagnosticReason}]"
                            : $"{bouncedContact.Notes} [Bounced: {bounce.DiagnosticReason}]";
                    }

                    var targetContactId = thread.ContactId ?? bouncedContact?.Id;
                    string? appLabel = null;
                    var hasSurvivingProbeSibling = false;

                    if (!match.IsUnmatched && thread.ApplicationId.HasValue)
                    {
                        var app = await _db.Applications.Include(a => a.Job)
                            .FirstOrDefaultAsync(a => a.Id == thread.ApplicationId.Value, ct);
                        if (app is not null)
                        {
                            app.LastActivityAt = synced.SentAt;
                            appLabel = $"{app.Job.CompanyName} — {app.Job.Title}";
                        }

                        if (targetContactId.HasValue)
                        {
                            var ac = await _db.ApplicationContacts.FirstOrDefaultAsync(x =>
                                x.ApplicationId == thread.ApplicationId.Value && x.ContactId == targetContactId.Value, ct);
                            if (ac is not null)
                            {
                                ac.OutreachStatus = ContactOutreachStatus.Bounced;
                                ac.Notes = $"Bounced: {bounce.DiagnosticReason}";
                            }
                        }

                        var probeTag = ExtractPatternProbeTag(thread.InternalNotes);
                        EmailThread? survivingSibling = null;
                        if (probeTag is not null)
                        {
                            survivingSibling = await _db.EmailThreads
                                .FirstOrDefaultAsync(t =>
                                    t.UserId == account.UserId &&
                                    t.ApplicationId == thread.ApplicationId.Value &&
                                    t.Id != thread.Id &&
                                    t.Status != EmailThreadStatus.Bounced &&
                                    t.InternalNotes != null &&
                                    t.InternalNotes.Contains(probeTag), ct);

                            if (survivingSibling is not null)
                            {
                                hasSurvivingProbeSibling = true;
                                if (!thread.InternalNotes!.Contains("[ProbeSuppressed]", StringComparison.Ordinal))
                                    thread.InternalNotes = $"{thread.InternalNotes} [ProbeSuppressed]";
                            }
                        }

                        var pendingFollowUps = await _db.FollowUps
                            .Where(f => f.ApplicationId == thread.ApplicationId.Value &&
                                        (targetContactId == null || f.ContactId == targetContactId) &&
                                        (f.Status == FollowUpStatus.Pending || f.Status == FollowUpStatus.Snoozed || f.Status == FollowUpStatus.PausedForReview))
                            .ToListAsync(ct);

                        foreach (var fu in pendingFollowUps)
                        {
                            if (survivingSibling is not null && survivingSibling.ContactId.HasValue)
                            {
                                fu.ContactId = survivingSibling.ContactId;
                                fu.EmailThreadId = survivingSibling.Id;
                                fu.Notes = $"Transferred from bounced pattern ({bouncedAddr})";
                                fu.UpdatedAt = DateTime.UtcNow;
                            }
                            else
                            {
                                fu.Status = FollowUpStatus.Cancelled;
                                fu.Notes = $"Auto-cancelled: {bouncedAddr} bounced ({bounce.DiagnosticReason})";
                                fu.UpdatedAt = DateTime.UtcNow;
                            }
                        }
                    }

                    if (!hasSurvivingProbeSibling)
                    {
                        await _notifications.CreateAndBroadcastAsync(
                            account.UserId,
                            NotificationType.EmailBounced,
                            appLabel is not null ? $"Email bounced on {appLabel}" : $"Email bounced: {bouncedAddr}",
                            $"{bouncedAddr} rejected delivery ({bounce.DiagnosticReason}).{(trashedFromGmail ? " Bounce spam removed from Gmail Inbox." : " Contact marked Bounced.")}",
                            nameof(EmailThread),
                            thread.Id,
                            ct);
                    }
                }
                // Update linked Application & Contact on genuine incoming reply
                else if (synced.Direction == EmailDirection.Incoming && !match.IsUnmatched && thread.ApplicationId.HasValue)
                {
                    var app = await _db.Applications.Include(a => a.Job)
                        .FirstOrDefaultAsync(a => a.Id == thread.ApplicationId.Value, ct);
                    if (app is not null)
                    {
                        app.LastActivityAt = synced.SentAt;
                        if (app.Status == ApplicationStatus.OutreachSent || app.Status == ApplicationStatus.AwaitingResponse || app.Status == ApplicationStatus.Draft)
                        {
                            var prev = app.Status;
                            app.Status = ApplicationStatus.Replied;
                            _db.ApplicationStatusHistory.Add(new ApplicationStatusHistory
                            {
                                UserId = account.UserId,
                                ApplicationId = app.Id,
                                FromStatus = prev,
                                ToStatus = ApplicationStatus.Replied,
                                Reason = $"Reply received from {synced.FromEmail}"
                            });
                        }

                        if (thread.ContactId.HasValue)
                        {
                            var ac = await _db.ApplicationContacts.FirstOrDefaultAsync(x =>
                                x.ApplicationId == app.Id && x.ContactId == thread.ContactId.Value, ct);
                            if (ac is not null)
                            {
                                ac.OutreachStatus = ContactOutreachStatus.Replied;
                                ac.LastRepliedAt = synced.SentAt;
                            }
                        }

                        // Pause pending follow-ups for review when a recipient replies
                        var pendingFollowUps = await _db.FollowUps
                            .Where(f => f.ApplicationId == app.Id &&
                                        (thread.ContactId == null || f.ContactId == thread.ContactId) &&
                                        (f.Status == FollowUpStatus.Pending || f.Status == FollowUpStatus.Snoozed))
                            .ToListAsync(ct);

                        foreach (var fu in pendingFollowUps)
                        {
                            fu.Status = FollowUpStatus.PausedForReview;
                            fu.IsAutoPausedOnReply = true;
                            fu.UpdatedAt = DateTime.UtcNow;
                        }

                        await _notifications.CreateAndBroadcastAsync(
                            account.UserId,
                            NotificationType.NewEmailReply,
                            $"New reply on {app.Job.CompanyName} — {app.Job.Title}",
                            $"{synced.FromName ?? synced.FromEmail} replied to your email.",
                            nameof(EmailThread),
                            thread.Id,
                            ct);
                    }
                }
                else if (synced.Direction == EmailDirection.Incoming)
                {
                    await _notifications.CreateAndBroadcastAsync(
                        account.UserId,
                        NotificationType.NewEmailReply,
                        "New unmatched email reply",
                        $"Reply from {synced.FromName ?? synced.FromEmail}: {synced.Subject}",
                        nameof(EmailThread),
                        thread.Id,
                        ct);
                }

                // Persist per-message cleanly so duplicate ProviderMessageId inside same batch is handled
                await _db.SaveChangesAsync(ct);
            }

            if (!string.IsNullOrWhiteSpace(batch.LatestHistoryId))
                account.LastHistoryId = batch.LatestHistoryId;

            account.SyncStatus = EmailAccountSyncStatus.Connected;
            account.LastSyncedAt = DateTime.UtcNow;
            account.LastSyncError = null;
            await _db.SaveChangesAsync(ct);
        }
        catch (UnauthorizedAccessException ex)
        {
            account.SyncStatus = EmailAccountSyncStatus.AuthExpired;
            account.LastSyncError = ex.Message;
            await _db.SaveChangesAsync(ct);

            await _notifications.CreateAndBroadcastAsync(
                account.UserId,
                NotificationType.EmailAuthExpired,
                "Gmail authentication expired",
                $"Please reconnect {account.EmailAddress} in Settings.",
                nameof(EmailAccount),
                account.Id,
                ct);

            warnings.Add(ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Email sync error for account {AccountId}", emailAccountId);
            account.SyncStatus = EmailAccountSyncStatus.Error;
            account.LastSyncError = ex.Message;
            await _db.SaveChangesAsync(ct);

            await _notifications.CreateAndBroadcastAsync(
                account.UserId,
                NotificationType.EmailSyncFailure,
                "Email sync failed",
                $"Sync failed for {account.EmailAddress}: {ex.Message}",
                nameof(EmailAccount),
                account.Id,
                ct);

            warnings.Add(ex.Message);
        }

        return new EmailSyncResultDto(1, newMessages, matchedCount, unmatchedCount, warnings);
    }

    private static string? ExtractPatternProbeTag(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes)) return null;
        var start = notes.IndexOf("[PatternProbe:", StringComparison.Ordinal);
        if (start < 0) return null;
        var end = notes.IndexOf(']', start);
        return end > start ? notes[start..(end + 1)] : null;
    }
}
