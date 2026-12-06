namespace ReferFlow.Application.DTOs;

public record RegisterRequest(string Email, string Password, string FullName);
public record LoginRequest(string Email, string Password);
public record ForgotPasswordRequest(string Email);
public record ResetPasswordRequest(string Email, string Token, string NewPassword);

public record AuthResponse(
    string AccessToken,
    DateTime ExpiresAt,
    UserSummaryDto User);

public record UserSummaryDto(
    Guid Id,
    string Email,
    string FullName,
    bool OnboardingCompleted);

public record UserProfileDto(
    Guid Id,
    Guid UserId,
    string FullName,
    string Headline,
    string CurrentDesignation,
    decimal TotalExperienceYears,
    string CurrentCompany,
    List<string> TechnicalSkills,
    List<string> PreferredRoles,
    List<string> PreferredLocations,
    string ContactEmail,
    string? LinkedInUrl,
    string? PortfolioUrl,
    int DefaultFollowUpIntervalDays,
    string TimeZoneId,
    bool OnboardingCompleted);

public record UpsertUserProfileRequest(
    string FullName,
    string Headline,
    string CurrentDesignation,
    decimal TotalExperienceYears,
    string CurrentCompany,
    List<string> TechnicalSkills,
    List<string> PreferredRoles,
    List<string> PreferredLocations,
    string ContactEmail,
    string? LinkedInUrl,
    string? PortfolioUrl,
    int DefaultFollowUpIntervalDays = 4,
    string TimeZoneId = "UTC",
    bool OnboardingCompleted = true);

public record ParsedProfileSuggestion(
    string? FullName,
    string? ContactEmail,
    string? Headline,
    string? CurrentDesignation,
    string? CurrentCompany,
    double? TotalExperienceYears,
    List<string> TechnicalSkills,
    List<string> PreferredRoles,
    List<string> PreferredLocations,
    string? LinkedInUrl,
    string? PortfolioUrl);

public record ResumeDto(
    Guid Id,
    string Title,
    bool IsDefault,
    DateTime CreatedAt,
    List<ResumeVersionDto> Versions,
    ParsedProfileSuggestion? SuggestedProfile = null);

public record ResumeVersionDto(
    Guid Id,
    Guid ResumeId,
    int VersionNumber,
    string FileName,
    string ContentType,
    long FileSizeBytes,
    string ExtractedText,
    List<string> ExtractedSkills,
    string? ExtractedSummary,
    bool IsActive,
    DateTime CreatedAt);

public record UpdateResumeVersionDetailsRequest(
    string ExtractedText,
    List<string> ExtractedSkills,
    string? ExtractedSummary);
