using ReferFlow.Application.DTOs;
using ReferFlow.Domain.Entities;
using ReferFlow.Domain.Enums;

namespace ReferFlow.Application.Interfaces;

public interface ICurrentUserService
{
    Guid UserId { get; }
    string Email { get; }
    bool IsAuthenticated { get; }
}

public interface ITokenEncryptionService
{
    string Encrypt(string plaintext);
    string Decrypt(string ciphertext);
}

public interface IFileStorageService
{
    Task<string> SaveFileAsync(Guid userId, string folder, string fileName, Stream content, string contentType, CancellationToken ct = default);
    Task<Stream?> OpenReadAsync(string storagePath, CancellationToken ct = default);
    Task DeleteFileAsync(string storagePath, CancellationToken ct = default);
}

public interface IResumeParserService
{
    Task<ParsedResumeResult> ParseAsync(Stream fileStream, string fileName, string contentType, CancellationToken ct = default);
    ParsedProfileSuggestion ExtractProfileSuggestion(string extractedText, IEnumerable<string>? skills = null);
}

public record ParsedResumeResult(
    string ExtractedText,
    List<string> ExtractedSkills,
    string Summary,
    ParsedProfileSuggestion? SuggestedProfile = null);

public record TemporaryResumeEntry(
    Guid TempResumeId,
    Guid UserId,
    Guid BaseResumeVersionId,
    string FileName,
    string ContentType,
    byte[] Content,
    DateTime ExpiresAt);

public interface ITemporaryResumeStore
{
    TemporaryResumeEntry Create(Guid userId, Guid baseResumeVersionId, string originalFileName, string tailoredText, string? tailoredSummary = null);
    TemporaryResumeEntry? Get(Guid userId, Guid tempResumeId);
}

public interface IJobExtractionService
{
    Task<JobExtractionResult> ExtractFromUrlAsync(string jobUrl, CancellationToken ct = default);
    Task<JobExtractionResult> LookupByJobIdAsync(string jobId, string platform, string? careersUrl, CancellationToken ct = default);
}

public interface IJobDiscoveryService
{
    Task<DiscoverJobsResponse> SearchWebJobsAsync(DiscoverJobsQuery query, AiClientOptions? aiOptions = null, CancellationToken ct = default);
    Task<BuildGoogleJobQueryResponse> BuildGoogleJobQueryAsync(string userQuery, AiClientOptions? aiOptions = null, CancellationToken ct = default, List<string>? portals = null);
    List<DiscoveredJobDto> ProcessCapturedJobs(ImportCapturedJobsRequest request);
}

public interface IContactDiscoveryService
{
    Task<DiscoverContactsResponse> DiscoverCompanyContactsAsync(Guid userId, DiscoverContactsRequest request, CancellationToken ct = default);
    Task<DiscoverContactsResponse> ProcessCapturedContactsAsync(Guid userId, ImportCapturedContactsRequest request, CancellationToken ct = default);
    Task<DiscoverContactsResponse> RetryFailedContactsAsync(Guid userId, RetryFailedContactsRequest request, CancellationToken ct = default);
    Task<ResolveDomainResponse> ResolveDomainFromWebsiteAsync(Guid userId, ResolveDomainFromWebsiteRequest request, CancellationToken ct = default);
    Task<DiscoveredContactDto> ResolveEmailFromNameAsync(ResolveEmailFromNameRequest request, CancellationToken ct = default);
}

public record JobExtractionResult(
    bool Succeeded,
    string? CompanyName,
    string? Title,
    string? ExternalJobId,
    string? JobPlatform,
    string? JobUrl,
    string? Description,
    List<string> RequiredSkills,
    string? ExperienceRequirement,
    string? Location,
    WorkMode WorkMode,
    EmploymentType EmploymentType,
    string? Message);

public interface IGmailIntegrationService
{
    string BuildAuthorizationUrl(Guid userId, string state);
    Task<GmailOAuthTokenResult> ExchangeCodeAsync(string code, string redirectUri, CancellationToken ct = default);
    Task<GmailOAuthTokenResult> RefreshAccessTokenAsync(string refreshToken, CancellationToken ct = default);
    Task<GmailSendResult> SendEmailAsync(EmailAccount account, GmailSendRequest request, CancellationToken ct = default);
    Task<GmailSyncBatchResult> SyncMessagesAsync(EmailAccount account, CancellationToken ct = default);
    Task<GmailWatchResult?> RegisterWatchAsync(EmailAccount account, CancellationToken ct = default);
    Task<byte[]?> DownloadAttachmentAsync(EmailAccount account, string messageId, string attachmentId, CancellationToken ct = default);
    Task<bool> TrashMessageAsync(EmailAccount account, string providerMessageId, CancellationToken ct = default);
}

public record GmailOAuthTokenResult(string EmailAddress, string? DisplayName, string AccessToken, string RefreshToken, DateTime ExpiresAt, string Scopes);

public record GmailSendRequest(
    string ToEmail,
    string? ToName,
    string Subject,
    string BodyText,
    string? BodyHtml,
    string? ProviderThreadId,
    string? InReplyToMessageId,
    IReadOnlyList<EmailAttachmentUpload>? Attachments = null);

public record EmailAttachmentUpload(string FileName, string ContentType, byte[] Content);

public record GmailSendResult(string ProviderMessageId, string ProviderThreadId, string? RfcMessageId, DateTime SentAt);

public record GmailSyncedMessage(
    string ProviderMessageId,
    string ProviderThreadId,
    string? RfcMessageId,
    string? InReplyTo,
    EmailDirection Direction,
    string FromEmail,
    string? FromName,
    string ToEmail,
    string? ToName,
    string Subject,
    string BodyText,
    string? BodyHtml,
    DateTime SentAt,
    IReadOnlyList<GmailSyncedAttachment> Attachments);

public record GmailSyncedAttachment(string FileName, string ContentType, long SizeBytes, string? ProviderAttachmentId);

public record GmailSyncBatchResult(IReadOnlyList<GmailSyncedMessage> Messages, string? LatestHistoryId);

public record GmailWatchResult(string HistoryId, DateTime ExpirationUtc);

public record AiClientOptions(string Provider, string ApiKey, string Model, string? BaseUrl = null, bool EnableWebJobSearch = true);

public interface IAiProviderClient
{
    Task<AiCompletionResult> GenerateCompletionAsync(string systemPrompt, string userPrompt, AiClientOptions? options = null, CancellationToken ct = default);
    Task<List<DiscoveredJobDto>> SearchJobsWithAiAsync(DiscoverJobsQuery query, AiClientOptions options, CancellationToken ct = default);
}

public record AiCompletionResult(string Subject, string Body, string ModelUsed);

public interface INotificationBroadcaster
{
    Task SendToUserAsync(Guid userId, NotificationDto notification, CancellationToken ct = default);
    Task SendCapturedContactsToUserAsync(Guid userId, DiscoverContactsResponse response, CancellationToken ct = default);
    Task SendCapturedJobsToUserAsync(Guid userId, List<DiscoveredJobDto> jobs, CancellationToken ct = default);
    Task SendCapturedDomainToUserAsync(Guid userId, ResolveDomainResponse response, CancellationToken ct = default);
}

public interface IBackgroundJobScheduler
{
    void EnqueueEmailSync(Guid emailAccountId);
    void ScheduleEmailSync(Guid emailAccountId, TimeSpan delay);
}
