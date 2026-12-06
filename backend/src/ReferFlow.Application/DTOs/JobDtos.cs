using ReferFlow.Domain.Enums;

namespace ReferFlow.Application.DTOs;

public record JobDto(
    Guid Id,
    Guid CompanyId,
    string CompanyName,
    string Title,
    string? ExternalJobId,
    string? JobPlatform,
    string? JobUrl,
    string? CareersUrl,
    string Description,
    List<string> RequiredSkills,
    string? ExperienceRequirement,
    string? Location,
    WorkMode WorkMode,
    EmploymentType EmploymentType,
    string? SalaryRange,
    DateTime? ApplicationDeadline,
    string? PersonalNotes,
    JobSourceMethod SourceMethod,
    int ApplicationCount,
    Guid? PrimaryApplicationId,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public record CreateJobRequest(
    string CompanyName,
    string Title,
    string? ExternalJobId,
    string? JobPlatform,
    string? JobUrl,
    string? CareersUrl,
    string Description,
    List<string>? RequiredSkills,
    string? ExperienceRequirement,
    string? Location,
    WorkMode WorkMode = WorkMode.Unknown,
    EmploymentType EmploymentType = EmploymentType.FullTime,
    string? SalaryRange = null,
    DateTime? ApplicationDeadline = null,
    string? PersonalNotes = null,
    JobSourceMethod SourceMethod = JobSourceMethod.Manual,
    bool CreateApplicationAutomatically = true);

public record UpdateJobRequest(
    string CompanyName,
    string Title,
    string? ExternalJobId,
    string? JobPlatform,
    string? JobUrl,
    string? CareersUrl,
    string Description,
    List<string>? RequiredSkills,
    string? ExperienceRequirement,
    string? Location,
    WorkMode WorkMode,
    EmploymentType EmploymentType,
    string? SalaryRange,
    DateTime? ApplicationDeadline,
    string? PersonalNotes);

public record ImportJobRequest(
    JobSourceMethod Method,
    string? JobUrl,
    string? ExternalJobId,
    string? JobPlatform,
    string? CareersUrl,
    bool AutoSaveIfExtracted = false);

public record ImportJobResponse(
    bool Succeeded,
    string? Message,
    JobDto? CreatedJob,
    CreateJobRequest? ExtractedDraft,
    bool RequiresManualReview);

public record JobFilterQuery(
    string? Search = null,
    string? Company = null,
    WorkMode? WorkMode = null,
    EmploymentType? EmploymentType = null,
    int Page = 1,
    int PageSize = 20);

public record DiscoverJobsQuery(
    string Query,
    string? Location = null,
    string? Portal = null,
    bool RemoteOnly = false,
    int Limit = 40);

public record DiscoverJobsResponse(
    List<DiscoveredJobDto> Jobs,
    List<string> ActiveSources,
    bool LinkedInIndeedNaukriApiConfigured);

public record DiscoveredJobDto(
    string ExternalId,
    string Source,
    string CompanyName,
    string Title,
    string JobUrl,
    string Description,
    List<string> Tags,
    string? Location,
    WorkMode WorkMode,
    EmploymentType EmploymentType,
    string? SalaryRange,
    DateTime? PublishedAt);

public record BuildGoogleJobQueryRequest(string Query, List<string>? Portals = null);

public record BuildGoogleJobQueryResponse(
    string OriginalQuery,
    string ReframedQuery,
    string GoogleSearchUrl);

public record CapturedJobItem(
    string Title,
    string? CompanyName,
    string? JobUrl,
    string? Snippet,
    string? Source = null,
    string? Location = null,
    string? PostedText = null,
    DateTime? PublishedAt = null);

public record ImportCapturedJobsRequest(
    string? SearchQuery,
    List<CapturedJobItem> Jobs);
