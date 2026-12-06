using Microsoft.EntityFrameworkCore;
using ReferFlow.Application.Interfaces;
using ReferFlow.Domain.Entities;
using ReferFlow.Domain.Enums;

namespace ReferFlow.Application.Services;

public interface IEmailThreadMatchingService
{
    Task<ThreadMatchResult> MatchIncomingMessageAsync(EmailAccount account, GmailSyncedMessage message, CancellationToken ct = default);
}

public record ThreadMatchResult(
    EmailThread? ExistingThread,
    Guid? ApplicationId,
    Guid? JobId,
    Guid? ContactId,
    bool IsUnmatched);

public class EmailThreadMatchingService : IEmailThreadMatchingService
{
    private readonly IApplicationDbContext _db;

    public EmailThreadMatchingService(IApplicationDbContext db)
    {
        _db = db;
    }

    public async Task<ThreadMatchResult> MatchIncomingMessageAsync(EmailAccount account, GmailSyncedMessage message, CancellationToken ct = default)
    {
        // 1. Exact ProviderThreadId match within the same EmailAccount
        var existingThread = await _db.EmailThreads
            .FirstOrDefaultAsync(t => t.EmailAccountId == account.Id && t.ProviderThreadId == message.ProviderThreadId, ct);

        if (existingThread is not null)
        {
            return new ThreadMatchResult(
                existingThread,
                existingThread.ApplicationId,
                existingThread.JobId,
                existingThread.ContactId,
                existingThread.IsUnmatched);
        }

        // 2. Match via In-Reply-To / RFC Message-Id header
        if (!string.IsNullOrWhiteSpace(message.InReplyTo))
        {
            var parentMsg = await _db.EmailMessages
                .Include(m => m.EmailThread)
                .FirstOrDefaultAsync(m =>
                    m.EmailAccountId == account.Id &&
                    (m.RfcMessageId == message.InReplyTo || m.ProviderMessageId == message.InReplyTo), ct);

            if (parentMsg is not null)
            {
                var thread = parentMsg.EmailThread;
                return new ThreadMatchResult(thread, thread.ApplicationId, thread.JobId, thread.ContactId, thread.IsUnmatched);
            }
        }

        // 2.5 For SMTP bounce / Mail Delivery Subsystem notices, match back to the outgoing message/thread for the failed recipient
        EmailBounceDetector.TryParseBounce(message, account.EmailAddress, out var bounce);
        if (bounce is not null)
        {
            var bouncedLower = bounce.BouncedRecipientEmail;
            var bouncedOutMsg = await _db.EmailMessages
                .Include(m => m.EmailThread)
                .Where(m => m.EmailAccountId == account.Id &&
                            m.Direction == EmailDirection.Outgoing &&
                            m.ToEmail.ToLower() == bouncedLower)
                .OrderByDescending(m => m.SentAt)
                .FirstOrDefaultAsync(ct);

            if (bouncedOutMsg is not null)
            {
                var thread = bouncedOutMsg.EmailThread;
                return new ThreadMatchResult(thread, thread.ApplicationId, thread.JobId, thread.ContactId, thread.IsUnmatched);
            }
        }

        // 3. Conservative match for emails sent directly from Gmail (or replies/bounces on a new thread):
        // Only associate automatically if the counterpart email belongs to a Contact linked to a SINGLE active Application,
        // AND for outgoing messages sent directly from Gmail, or incoming replies/bounces from/for that contact when unambiguous.
        var counterpartEmail = (bounce is not null
                ? bounce.BouncedRecipientEmail
                : (message.Direction == EmailDirection.Outgoing ? message.ToEmail : message.FromEmail))
            .Trim().ToLowerInvariant();

        if (!string.IsNullOrWhiteSpace(counterpartEmail))
        {
            var contact = await _db.Contacts
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.UserId == account.UserId && !c.IsDeleted && c.Email.ToLower() == counterpartEmail, ct);

            if (contact is not null)
            {
                var candidateApps = await _db.ApplicationContacts
                    .AsNoTracking()
                    .Include(ac => ac.Application).ThenInclude(a => a.Job)
                    .Where(ac => ac.UserId == account.UserId && ac.ContactId == contact.Id && !ac.Application.IsDeleted)
                    .ToListAsync(ct);

                if (candidateApps.Count == 1)
                {
                    var onlyApp = candidateApps[0].Application;
                    return new ThreadMatchResult(null, onlyApp.Id, onlyApp.JobId, contact.Id, IsUnmatched: false);
                }

                // If multiple applications share this contact, try unambiguous subject match (job title or external job ID)
                if (candidateApps.Count > 1 && !string.IsNullOrWhiteSpace(message.Subject))
                {
                    var subjectLower = message.Subject.ToLowerInvariant();
                    var subjectMatches = candidateApps.Where(ac =>
                        (!string.IsNullOrWhiteSpace(ac.Application.Job.ExternalJobId) &&
                         subjectLower.Contains(ac.Application.Job.ExternalJobId.ToLowerInvariant())) ||
                        subjectLower.Contains(ac.Application.Job.Title.ToLowerInvariant()))
                        .ToList();

                    if (subjectMatches.Count == 1)
                    {
                        var matched = subjectMatches[0].Application;
                        return new ThreadMatchResult(null, matched.Id, matched.JobId, contact.Id, IsUnmatched: false);
                    }
                }

                // Contact is known, but application is ambiguous -> place in Unmatched Conversations (preserving ContactId)
                return new ThreadMatchResult(null, null, null, contact.Id, IsUnmatched: true);
            }
        }

        // 4. Cannot be confidently matched -> place in Unmatched Conversations
        return new ThreadMatchResult(null, null, null, null, IsUnmatched: true);
    }
}
