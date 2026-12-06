using ReferFlow.Domain.Enums;

namespace ReferFlow.Application.DTOs;

public record GenerateEmailRequest(
    Guid? ApplicationId,
    Guid? JobId,
    Guid? ContactId,
    Guid? ResumeVersionId,
    EmailType EmailType,
    EmailTone Tone = EmailTone.Professional,
    string? SectionToRegenerate = null,
    string? ExistingSubject = null,
    string? ExistingBody = null,
    string? CustomInstructions = null);

public record GenerateEmailResponse(
    Guid GenerationId,
    string Subject,
    string Body,
    string ModelUsed,
    List<string> HighlightedSkills,
    bool UsedFallbackTemplate);

public record GenerateReplyRequest(
    Guid EmailThreadId,
    EmailTone Tone = EmailTone.Professional,
    string? CustomInstructions = null);

public record AnalyzeJobRequest(
    Guid? JobId,
    string? JobDescription,
    Guid? ResumeVersionId);

public record AnalyzeJobResponse(
    List<string> ExtractedSkills,
    List<string> MatchingSkills,
    List<string> MissingSkills,
    int MatchScorePercent,
    string Summary,
    List<string> SuggestedOutreachAngles);

public record SaveAiDraftRequest(Guid GenerationId, string Subject, string Body);

public record AiConfigDto(
    string Provider,
    string Model,
    string? BaseUrl,
    bool HasApiKey,
    bool EnableWebJobSearch);

public record UpdateAiConfigRequest(
    string Provider,
    string Model,
    string? BaseUrl,
    string? ApiKey,
    bool EnableWebJobSearch = true);

public record TailorResumeRequest(
    Guid? ApplicationId,
    Guid? JobId,
    Guid? ResumeVersionId,
    string? JobDescriptionOverride = null);

public record TailorResumeResponse(
    Guid BaseResumeVersionId,
    string FileName,
    string JobTitle,
    string CompanyName,
    string OriginalSummary,
    string TailoredSummary,
    string OriginalText,
    string TailoredText,
    List<string> OriginalSkills,
    List<string> HighlightedSkills,
    List<string> ChangesSummary,
    string ModelUsed);

public record CreateTemporaryResumeRequest(
    Guid BaseResumeVersionId,
    string TailoredText,
    string? TailoredSummary = null);

public record TemporaryResumeDto(
    Guid TempResumeId,
    Guid BaseResumeVersionId,
    string FileName,
    string ContentType,
    long SizeBytes,
    DateTime ExpiresAt);
