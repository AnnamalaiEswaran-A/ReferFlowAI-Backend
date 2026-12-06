using ReferFlow.Domain.Common;

namespace ReferFlow.Domain.Entities;

public class UserProfile : BaseEntity, IUserOwnedEntity
{
    public Guid UserId { get; set; }
    public string FullName { get; set; } = string.Empty;
    public string Headline { get; set; } = string.Empty;
    public string CurrentDesignation { get; set; } = string.Empty;
    public decimal TotalExperienceYears { get; set; }
    public string CurrentCompany { get; set; } = string.Empty;
    public List<string> TechnicalSkills { get; set; } = new();
    public List<string> PreferredRoles { get; set; } = new();
    public List<string> PreferredLocations { get; set; } = new();
    public string ContactEmail { get; set; } = string.Empty;
    public string? LinkedInUrl { get; set; }
    public string? PortfolioUrl { get; set; }
    public int DefaultFollowUpIntervalDays { get; set; } = 4;
    public string TimeZoneId { get; set; } = "UTC";
    public bool OnboardingCompleted { get; set; }
}

public class Resume : SoftDeletableEntity, IUserOwnedEntity
{
    public Guid UserId { get; set; }
    public string Title { get; set; } = string.Empty;
    public bool IsDefault { get; set; }
    public ICollection<ResumeVersion> Versions { get; set; } = new List<ResumeVersion>();
}

public class ResumeVersion : BaseEntity, IUserOwnedEntity
{
    public Guid UserId { get; set; }
    public Guid ResumeId { get; set; }
    public Resume Resume { get; set; } = null!;
    public int VersionNumber { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = "application/pdf";
    public long FileSizeBytes { get; set; }
    public string StoragePath { get; set; } = string.Empty;
    public string ExtractedText { get; set; } = string.Empty;
    public List<string> ExtractedSkills { get; set; } = new();
    public string? ExtractedSummary { get; set; }
    public bool IsActive { get; set; } = true;
}

public class UserAiConfig : BaseEntity, IUserOwnedEntity
{
    public Guid UserId { get; set; }
    public string Provider { get; set; } = "Gemini";
    public string Model { get; set; } = "gemini-2.0-flash";
    public string? BaseUrl { get; set; }
    public string EncryptedApiKey { get; set; } = string.Empty;
    public bool EnableWebJobSearch { get; set; } = true;
}
