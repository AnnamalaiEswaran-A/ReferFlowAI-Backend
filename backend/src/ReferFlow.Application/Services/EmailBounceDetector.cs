using System.Text.RegularExpressions;
using ReferFlow.Application.Interfaces;
using ReferFlow.Domain.Enums;

namespace ReferFlow.Application.Services;

public record ParsedBounceInfo(string BouncedRecipientEmail, string DiagnosticReason);

public static class EmailBounceDetector
{
    private static readonly Regex DiagnosticCodeRegex = new(
        @"(550[\s\-][^\r\n]{5,180}|55[134][\s\-][^\r\n]{5,180}|Recipient address rejected[^\r\n]{0,140}|User unknown[^\r\n]{0,120}|Address not found[^\r\n]{0,120})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex[] RecipientExtractionPatterns =
    {
        new(@"(?:Your message to|wasn't delivered to|couldn't be delivered to|delivery to the following recipient failed permanently:?|failed for)\s*<?([a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,24})>?", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"(?:Final-Recipient|Original-Recipient)\s*:\s*rfc822\s*;\s*<?([a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,24})>?", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\b(?:To|Recipient)\s*:\s*<?([a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,24})>?", RegexOptions.IgnoreCase | RegexOptions.Compiled)
    };

    private static readonly Regex AnyEmailRegex = new(
        @"\b([a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,24})\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool TryParseBounce(GmailSyncedMessage message, string? accountEmail, out ParsedBounceInfo? bounce)
    {
        bounce = null;
        if (message.Direction != EmailDirection.Incoming)
            return false;

        var from = (message.FromEmail ?? string.Empty).ToLowerInvariant();
        var fromName = (message.FromName ?? string.Empty).ToLowerInvariant();
        var subject = message.Subject ?? string.Empty;
        var body = message.BodyText ?? string.Empty;
        var combined = $"{subject}\n{body}";

        var isMailerDaemonSender = from.StartsWith("mailer-daemon@") ||
                                   from.StartsWith("postmaster@") ||
                                   fromName.Contains("mail delivery subsystem") ||
                                   fromName.Contains("postmaster");

        var hasBounceText =
            combined.Contains("Delivery Status Notification (Failure)", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Message blocked", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Address not found", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("550 5.4.1", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("550 5.1.1", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("550 5.1.10", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("550-5.1.1", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Recipient address rejected", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("RESOLVER.ADR.RecipientNotFound", StringComparison.OrdinalIgnoreCase) ||
            subject.StartsWith("Undeliverable:", StringComparison.OrdinalIgnoreCase) ||
            subject.Contains("Returned mail", StringComparison.OrdinalIgnoreCase) ||
            subject.Contains("Mail delivery failed", StringComparison.OrdinalIgnoreCase);

        if (!isMailerDaemonSender && !hasBounceText)
            return false;

        var selfEmail = (accountEmail ?? message.ToEmail ?? string.Empty).Trim().ToLowerInvariant();
        string? bouncedEmail = null;

        foreach (var rx in RecipientExtractionPatterns)
        {
            var m = rx.Match(body);
            if (m.Success)
            {
                var em = m.Groups[1].Value.Trim().ToLowerInvariant();
                if (IsCandidateBouncedRecipient(em, selfEmail, from))
                {
                    bouncedEmail = em;
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(bouncedEmail))
        {
            foreach (Match m in AnyEmailRegex.Matches(combined))
            {
                var em = m.Groups[1].Value.Trim().ToLowerInvariant();
                if (IsCandidateBouncedRecipient(em, selfEmail, from))
                {
                    bouncedEmail = em;
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(bouncedEmail))
            return false;

        var diagMatch = DiagnosticCodeRegex.Match(body);
        var reason = diagMatch.Success
            ? Regex.Replace(diagMatch.Groups[1].Value, @"\s+", " ").Trim()
            : "SMTP bounce (undeliverable recipient)";
        if (reason.Length > 180) reason = reason[..177] + "...";

        bounce = new ParsedBounceInfo(bouncedEmail, reason);
        return true;
    }

    private static bool IsCandidateBouncedRecipient(string candidate, string selfEmail, string senderEmail)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        if (candidate == selfEmail || candidate == senderEmail) return false;
        if (candidate.StartsWith("mailer-daemon@") || candidate.StartsWith("postmaster@")) return false;
        if (candidate.EndsWith(".prod.outlook.com") || candidate.EndsWith("@googlemail.com")) return false;
        return true;
    }
}
