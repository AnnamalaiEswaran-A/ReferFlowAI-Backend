using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ReferFlow.Application.Interfaces;
using ReferFlow.Domain.Entities;
using ReferFlow.Domain.Enums;

namespace ReferFlow.Infrastructure.Services;

public class GmailIntegrationService : IGmailIntegrationService
{
    private readonly HttpClient _http;
    private readonly IConfiguration _config;
    private readonly ITokenEncryptionService _encryption;
    private readonly ILogger<GmailIntegrationService> _logger;

    private const string Scopes = "https://www.googleapis.com/auth/gmail.send https://www.googleapis.com/auth/gmail.modify https://www.googleapis.com/auth/userinfo.email";

    public GmailIntegrationService(
        HttpClient http,
        IConfiguration config,
        ITokenEncryptionService encryption,
        ILogger<GmailIntegrationService> logger)
    {
        _http = http;
        _config = config;
        _encryption = encryption;
        _logger = logger;
    }

    private bool IsGoogleOAuthConfigured =>
        !string.IsNullOrWhiteSpace(_config["Gmail:ClientId"]) &&
        !string.IsNullOrWhiteSpace(_config["Gmail:ClientSecret"]);

    public string BuildAuthorizationUrl(Guid userId, string state)
    {
        if (!IsGoogleOAuthConfigured)
            throw new Domain.Exceptions.DomainException("Google OAuth ClientId and ClientSecret are not configured. Set Gmail:ClientId and Gmail:ClientSecret in appsettings or environment variables.", "GMAIL_OAUTH_NOT_CONFIGURED");

        var clientId = _config["Gmail:ClientId"]!;
        var redirectUri = _config["Gmail:RedirectUri"] ?? "http://localhost:5173/settings?gmail_callback=1";
        return $"https://accounts.google.com/o/oauth2/v2/auth" +
               $"?client_id={Uri.EscapeDataString(clientId)}" +
               $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
               $"&response_type=code" +
               $"&scope={Uri.EscapeDataString(Scopes)}" +
               $"&access_type=offline" +
               $"&prompt=consent" +
               $"&state={Uri.EscapeDataString(state)}";
    }

    public async Task<GmailOAuthTokenResult> ExchangeCodeAsync(string code, string redirectUri, CancellationToken ct = default)
    {
        if (!IsGoogleOAuthConfigured)
            throw new InvalidOperationException("Google OAuth ClientId/ClientSecret are not configured. Set Gmail:ClientId and Gmail:ClientSecret or use the local dev connection mode.");

        var effectiveRedirect = string.IsNullOrWhiteSpace(redirectUri)
            ? (_config["Gmail:RedirectUri"] ?? "http://localhost:5173/settings?gmail_callback=1")
            : redirectUri;

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = code,
            ["client_id"] = _config["Gmail:ClientId"]!,
            ["client_secret"] = _config["Gmail:ClientSecret"]!,
            ["redirect_uri"] = effectiveRedirect,
            ["grant_type"] = "authorization_code"
        });

        var tokenResp = await _http.PostAsync("https://oauth2.googleapis.com/token", form, ct);
        tokenResp.EnsureSuccessStatusCode();
        using var tokenDoc = JsonDocument.Parse(await tokenResp.Content.ReadAsStringAsync(ct));
        var root = tokenDoc.RootElement;

        var accessToken = root.GetProperty("access_token").GetString()!;
        var refreshToken = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() ?? "" : "";
        var expiresIn = root.TryGetProperty("expires_in", out var ei) ? ei.GetInt32() : 3600;

        using var profileReq = new HttpRequestMessage(HttpMethod.Get, "https://gmail.googleapis.com/gmail/v1/users/me/profile");
        profileReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var profileResp = await _http.SendAsync(profileReq, ct);
        profileResp.EnsureSuccessStatusCode();
        using var profileDoc = JsonDocument.Parse(await profileResp.Content.ReadAsStringAsync(ct));
        var emailAddress = profileDoc.RootElement.GetProperty("emailAddress").GetString()!;

        return new GmailOAuthTokenResult(emailAddress, emailAddress.Split('@')[0], accessToken, refreshToken, DateTime.UtcNow.AddSeconds(expiresIn), Scopes);
    }

    public async Task<GmailOAuthTokenResult> RefreshAccessTokenAsync(string refreshToken, CancellationToken ct = default)
    {
        if (!IsGoogleOAuthConfigured)
            throw new UnauthorizedAccessException("Google OAuth is not configured for token refresh.");

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["refresh_token"] = refreshToken,
            ["client_id"] = _config["Gmail:ClientId"]!,
            ["client_secret"] = _config["Gmail:ClientSecret"]!,
            ["grant_type"] = "refresh_token"
        });

        var resp = await _http.PostAsync("https://oauth2.googleapis.com/token", form, ct);
        if (!resp.IsSuccessStatusCode)
            throw new UnauthorizedAccessException("Failed to refresh Gmail OAuth token. Re-authentication required.");

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var accessToken = doc.RootElement.GetProperty("access_token").GetString()!;
        var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var ei) ? ei.GetInt32() : 3600;
        return new GmailOAuthTokenResult(string.Empty, null, accessToken, refreshToken, DateTime.UtcNow.AddSeconds(expiresIn), Scopes);
    }

    public async Task<GmailSendResult> SendEmailAsync(EmailAccount account, GmailSendRequest request, CancellationToken ct = default)
    {
        var accessToken = await EnsureValidAccessTokenAsync(account, ct);

        var rawMime = BuildRfc2822Mime(account.EmailAddress, request);
        var encoded = Base64UrlEncode(Encoding.UTF8.GetBytes(rawMime));

        var payload = new Dictionary<string, object?> { ["raw"] = encoded };
        if (!string.IsNullOrWhiteSpace(request.ProviderThreadId))
            payload["threadId"] = request.ProviderThreadId;

        using var httpReq = new HttpRequestMessage(HttpMethod.Post, "https://gmail.googleapis.com/gmail/v1/users/me/messages/send")
        {
            Content = JsonContent.Create(payload)
        };
        httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        var resp = await SendWithRetryAsync(httpReq, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw new UnauthorizedAccessException("Gmail OAuth token rejected.");
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var id = doc.RootElement.GetProperty("id").GetString()!;
        var tid = doc.RootElement.GetProperty("threadId").GetString()!;
        return new GmailSendResult(id, tid, $"<{id}@mail.gmail.com>", DateTime.UtcNow);
    }

    public async Task<GmailSyncBatchResult> SyncMessagesAsync(EmailAccount account, CancellationToken ct = default)
    {
        var accessToken = await EnsureValidAccessTokenAsync(account, ct);

        var messageIds = new HashSet<string>();
        string? latestHistoryId = account.LastHistoryId;

        if (!string.IsNullOrWhiteSpace(account.LastHistoryId))
        {
            var histUrl = $"https://gmail.googleapis.com/gmail/v1/users/me/history?startHistoryId={Uri.EscapeDataString(account.LastHistoryId)}&historyTypes=messageAdded";
            using var histReq = new HttpRequestMessage(HttpMethod.Get, histUrl);
            histReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            var histResp = await SendWithRetryAsync(histReq, ct);
            if (histResp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await histResp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.TryGetProperty("historyId", out var hId))
                    latestHistoryId = hId.GetString();
                if (doc.RootElement.TryGetProperty("history", out var arr))
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        if (item.TryGetProperty("messagesAdded", out var added))
                        {
                            foreach (var m in added.EnumerateArray())
                            {
                                if (m.TryGetProperty("message", out var msgObj) && msgObj.TryGetProperty("id", out var idEl))
                                    messageIds.Add(idEl.GetString()!);
                            }
                        }
                    }
                }
            }
            else if (histResp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // History ID expired; fallback to recent message list
                await CollectRecentMessageIdsAsync(accessToken, messageIds, ct);
            }
        }
        else
        {
            await CollectRecentMessageIdsAsync(accessToken, messageIds, ct);
        }

        var synced = new List<GmailSyncedMessage>();
        foreach (var msgId in messageIds.Take(50))
        {
            var parsed = await FetchMessageAsync(accessToken, account.EmailAddress, msgId, ct);
            if (parsed is not null) synced.Add(parsed);
        }

        return new GmailSyncBatchResult(synced, latestHistoryId);
    }

    public async Task<GmailWatchResult?> RegisterWatchAsync(EmailAccount account, CancellationToken ct = default)
    {
        var topic = _config["Gmail:PubSubTopicName"];
        var accessToken = await EnsureValidAccessTokenAsync(account, ct);
        if (string.IsNullOrWhiteSpace(topic))
            return null;

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://gmail.googleapis.com/gmail/v1/users/me/watch")
        {
            Content = JsonContent.Create(new { topicName = topic, labelIds = new[] { "INBOX", "SENT" } })
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var historyId = doc.RootElement.GetProperty("historyId").GetString()!;
        var expMs = long.Parse(doc.RootElement.GetProperty("expiration").GetString()!);
        return new GmailWatchResult(historyId, DateTimeOffset.FromUnixTimeMilliseconds(expMs).UtcDateTime);
    }

    public async Task<byte[]?> DownloadAttachmentAsync(EmailAccount account, string messageId, string attachmentId, CancellationToken ct = default)
    {
        var accessToken = await EnsureValidAccessTokenAsync(account, ct);

        using var req = new HttpRequestMessage(HttpMethod.Get,
            $"https://gmail.googleapis.com/gmail/v1/users/me/messages/{Uri.EscapeDataString(messageId)}/attachments/{Uri.EscapeDataString(attachmentId)}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var data = doc.RootElement.GetProperty("data").GetString();
        return data is null ? null : Base64UrlDecode(data);
    }

    public async Task<bool> TrashMessageAsync(EmailAccount account, string providerMessageId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerMessageId))
            return false;

        try
        {
            var accessToken = await EnsureValidAccessTokenAsync(account, ct);
            using var req = new HttpRequestMessage(
                HttpMethod.Post,
                $"https://gmail.googleapis.com/gmail/v1/users/me/messages/{Uri.EscapeDataString(providerMessageId)}/trash");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            var resp = await SendWithRetryAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Could not trash Gmail message {MessageId} for {Email} (HTTP {Status}). Reconnect Gmail to grant gmail.modify if needed.",
                    providerMessageId, account.EmailAddress, (int)resp.StatusCode);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to move bounced Gmail message {MessageId} to Trash.", providerMessageId);
            return false;
        }
    }

    private async Task CollectRecentMessageIdsAsync(string accessToken, HashSet<string> ids, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://gmail.googleapis.com/gmail/v1/users/me/messages?maxResults=25");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var resp = await SendWithRetryAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (doc.RootElement.TryGetProperty("messages", out var msgs))
        {
            foreach (var m in msgs.EnumerateArray())
                if (m.TryGetProperty("id", out var idEl)) ids.Add(idEl.GetString()!);
        }
    }

    private async Task<GmailSyncedMessage?> FetchMessageAsync(string accessToken, string accountEmail, string messageId, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://gmail.googleapis.com/gmail/v1/users/me/messages/{Uri.EscapeDataString(messageId)}?format=full");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var resp = await SendWithRetryAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        var threadId = root.GetProperty("threadId").GetString()!;
        var internalMs = root.TryGetProperty("internalDate", out var idt) && long.TryParse(idt.GetString(), out var ms) ? ms : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var sentAt = DateTimeOffset.FromUnixTimeMilliseconds(internalMs).UtcDateTime;

        var payload = root.GetProperty("payload");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (payload.TryGetProperty("headers", out var hdrArr))
        {
            foreach (var h in hdrArr.EnumerateArray())
                headers[h.GetProperty("name").GetString()!] = h.GetProperty("value").GetString() ?? "";
        }

        var fromRaw = headers.GetValueOrDefault("From", "");
        var toRaw = headers.GetValueOrDefault("To", "");
        var (fromName, fromEmail) = ParseEmailHeader(fromRaw);
        var (toName, toEmail) = ParseEmailHeader(toRaw);
        var direction = string.Equals(fromEmail, accountEmail, StringComparison.OrdinalIgnoreCase)
            ? EmailDirection.Outgoing
            : EmailDirection.Incoming;

        var subject = headers.GetValueOrDefault("Subject", "(No Subject)");
        var rfcMsgId = headers.GetValueOrDefault("Message-ID");
        var inReplyTo = headers.GetValueOrDefault("In-Reply-To");

        var attachments = new List<GmailSyncedAttachment>();
        var bodyText = ExtractBodyPart(payload, "text/plain", attachments) ??
                       (root.TryGetProperty("snippet", out var snip) ? snip.GetString() ?? "" : "");
        var bodyHtml = ExtractBodyPart(payload, "text/html", attachments);

        return new GmailSyncedMessage(
            messageId, threadId, rfcMsgId, inReplyTo, direction,
            fromEmail, fromName, toEmail, toName, subject, bodyText, bodyHtml, sentAt, attachments);
    }

    private async Task<string> EnsureValidAccessTokenAsync(EmailAccount account, CancellationToken ct)
    {
        var accessToken = _encryption.Decrypt(account.EncryptedAccessToken);

        if (account.TokenExpiresAt.HasValue && account.TokenExpiresAt.Value <= DateTime.UtcNow.AddMinutes(2))
        {
            var refresh = _encryption.Decrypt(account.EncryptedRefreshToken);
            if (string.IsNullOrWhiteSpace(refresh))
                throw new UnauthorizedAccessException("Gmail refresh token missing.");

            var refreshed = await RefreshAccessTokenAsync(refresh, ct);
            account.EncryptedAccessToken = _encryption.Encrypt(refreshed.AccessToken);
            account.TokenExpiresAt = refreshed.ExpiresAt;
            return refreshed.AccessToken;
        }
        return accessToken;
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(HttpRequestMessage request, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var cloned = new HttpRequestMessage(request.Method, request.RequestUri) { Content = request.Content };
            foreach (var h in request.Headers) cloned.Headers.TryAddWithoutValidation(h.Key, h.Value);
            var resp = await _http.SendAsync(cloned, ct);
            if ((int)resp.StatusCode != 429 && (int)resp.StatusCode < 500)
                return resp;
            await Task.Delay(TimeSpan.FromMilliseconds(300 * Math.Pow(2, attempt)), ct);
        }
        return await _http.SendAsync(request, ct);
    }

    private static string BuildRfc2822Mime(string fromEmail, GmailSendRequest req)
    {
        var boundary = $"----=_Part_{Guid.NewGuid():N}";
        var sb = new StringBuilder();
        sb.AppendLine($"From: {fromEmail}");
        sb.AppendLine($"To: {(string.IsNullOrWhiteSpace(req.ToName) ? req.ToEmail : $"\"{req.ToName}\" <{req.ToEmail}>")}");
        sb.AppendLine($"Subject: {req.Subject}");
        if (!string.IsNullOrWhiteSpace(req.InReplyToMessageId))
        {
            sb.AppendLine($"In-Reply-To: {req.InReplyToMessageId}");
            sb.AppendLine($"References: {req.InReplyToMessageId}");
        }
        sb.AppendLine("MIME-Version: 1.0");

        if (req.Attachments is { Count: > 0 })
        {
            sb.AppendLine($"Content-Type: multipart/mixed; boundary=\"{boundary}\"");
            sb.AppendLine();
            sb.AppendLine($"--{boundary}");
            sb.AppendLine("Content-Type: text/plain; charset=\"UTF-8\"");
            sb.AppendLine();
            sb.AppendLine(req.BodyText);

            foreach (var att in req.Attachments)
            {
                sb.AppendLine($"--{boundary}");
                sb.AppendLine($"Content-Type: {att.ContentType}; name=\"{att.FileName}\"");
                sb.AppendLine("Content-Transfer-Encoding: base64");
                sb.AppendLine($"Content-Disposition: attachment; filename=\"{att.FileName}\"");
                sb.AppendLine();
                sb.AppendLine(Convert.ToBase64String(att.Content, Base64FormattingOptions.InsertLineBreaks));
            }
            sb.AppendLine($"--{boundary}--");
        }
        else
        {
            sb.AppendLine("Content-Type: text/plain; charset=\"UTF-8\"");
            sb.AppendLine();
            sb.AppendLine(req.BodyText);
        }

        return sb.ToString();
    }

    private static string? ExtractBodyPart(JsonElement payload, string targetMime, List<GmailSyncedAttachment> attachments)
    {
        var mime = payload.TryGetProperty("mimeType", out var mEl) ? mEl.GetString() : "";
        if (mime == targetMime && payload.TryGetProperty("body", out var bEl) && bEl.TryGetProperty("data", out var dEl))
        {
            var bytes = Base64UrlDecode(dEl.GetString() ?? "");
            return bytes is null ? null : Encoding.UTF8.GetString(bytes);
        }

        if (payload.TryGetProperty("filename", out var fnEl) && !string.IsNullOrWhiteSpace(fnEl.GetString()) &&
            payload.TryGetProperty("body", out var attBody))
        {
            var attId = attBody.TryGetProperty("attachmentId", out var aid) ? aid.GetString() : null;
            var size = attBody.TryGetProperty("size", out var sz) ? sz.GetInt64() : 0;
            if (!attachments.Any(a => a.FileName == fnEl.GetString()))
                attachments.Add(new GmailSyncedAttachment(fnEl.GetString()!, mime ?? "application/octet-stream", size, attId));
        }

        if (payload.TryGetProperty("parts", out var parts))
        {
            foreach (var part in parts.EnumerateArray())
            {
                var found = ExtractBodyPart(part, targetMime, attachments);
                if (found is not null) return found;
            }
        }
        return null;
    }

    private static (string? Name, string Email) ParseEmailHeader(string raw)
    {
        var lt = raw.IndexOf('<');
        var gt = raw.IndexOf('>');
        if (lt >= 0 && gt > lt)
        {
            var name = raw[..lt].Trim().Trim('"');
            var email = raw[(lt + 1)..gt].Trim();
            return (string.IsNullOrWhiteSpace(name) ? null : name, email);
        }
        return (null, raw.Trim());
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[]? Base64UrlDecode(string input)
    {
        try
        {
            var s = input.Replace('-', '+').Replace('_', '/');
            switch (s.Length % 4)
            {
                case 2: s += "=="; break;
                case 3: s += "="; break;
            }
            return Convert.FromBase64String(s);
        }
        catch { return null; }
    }
}
