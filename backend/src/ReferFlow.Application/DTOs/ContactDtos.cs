using ReferFlow.Domain.Enums;

namespace ReferFlow.Application.DTOs;

public record ContactDto(
    Guid Id,
    string Name,
    string Email,
    string CompanyName,
    string? Designation,
    string? LinkedInUrl,
    string? ContactSource,
    ContactRelationshipType RelationshipType,
    string? Notes,
    int LinkedApplicationCount,
    DateTime CreatedAt);

public record CreateContactRequest(
    string Name,
    string Email,
    string CompanyName,
    string? Designation,
    string? LinkedInUrl,
    string? ContactSource,
    ContactRelationshipType RelationshipType = ContactRelationshipType.Employee,
    string? Notes = null);

public record UpdateContactRequest(
    string Name,
    string Email,
    string CompanyName,
    string? Designation,
    string? LinkedInUrl,
    string? ContactSource,
    ContactRelationshipType RelationshipType,
    string? Notes);

public record ContactFilterQuery(
    string? Search = null,
    string? Company = null,
    ContactRelationshipType? RelationshipType = null,
    int Page = 1,
    int PageSize = 20);

public record ApplicationContactDto(
    Guid Id,
    Guid ApplicationId,
    Guid ContactId,
    string ContactName,
    string ContactEmail,
    string? Designation,
    string CompanyName,
    ContactRelationshipType RelationshipType,
    ContactOutreachStatus OutreachStatus,
    DateTime? LastContactedAt,
    DateTime? LastRepliedAt,
    string? Notes);

public record AttachContactToApplicationRequest(
    Guid ContactId,
    ContactOutreachStatus InitialOutreachStatus = ContactOutreachStatus.NotContacted,
    string? Notes = null);

public record UpdateApplicationContactStatusRequest(
    ContactOutreachStatus OutreachStatus,
    string? Notes = null);

public record DiscoverContactsRequest(
    string CompanyName,
    string? CompanyDomain = null,
    string? JobTitle = null,
    Guid? JobId = null,
    Guid? ApplicationId = null,
    int Limit = 20);

public record DiscoveredContactDto(
    string Name,
    string Email,
    string Role,
    string RoleCategory,
    string CompanyName,
    string Source,
    string VerificationStatus,
    string? LinkedInUrl,
    bool EmailIsPatternSuggestion,
    List<string> AlternativeEmails);

public record FailedCapturedProfileDto(
    string Name,
    string Role,
    string RoleCategory,
    string CompanyName,
    string? LinkedInUrl,
    string? TestedEmail,
    string FailureReason,
    string? RawHeadline = null);

public record DiscoverContactsResponse(
    string CompanyName,
    string? ResolvedDomain,
    bool HasValidMxRecords,
    List<DiscoveredContactDto> Contacts,
    List<string> SourcesChecked,
    string? DetectedPattern = null,
    string? PatternSource = null,
    string? SmtpStatus = null,
    List<FailedCapturedProfileDto>? FailedContacts = null);

public record RetryFailedContactsRequest(
    string CompanyName,
    string? CompanyDomain,
    string? JobTitle,
    List<FailedCapturedProfileDto> FailedProfiles,
    string? PreviouslyTestedPattern = null,
    bool AllowPatternFallback = false);

public record ResolveDomainFromWebsiteRequest(
    string? CompanyName,
    string? WebsiteUrl,
    List<string>? CapturedEmails = null,
    List<string>? CandidateUrls = null);

public record ResolveDomainResponse(
    string CompanyName,
    string? ResolvedDomain,
    string? WebsiteUrl,
    bool HasValidMxRecords,
    string DomainSource,
    List<string> FoundEmails,
    List<string> PagesChecked);

public record ResolveEmailFromNameRequest(
    string FullName,
    string CompanyDomain,
    string? Role = null,
    string? CompanyName = null);

public record EnsureContactsItem(
    string Name,
    string Email,
    string CompanyName,
    string? Designation,
    string? LinkedInUrl,
    string? ContactSource,
    ContactRelationshipType RelationshipType);

public record EnsureContactsLinkedRequest(
    Guid? ApplicationId,
    List<EnsureContactsItem> Contacts);

public record CapturedPersonItem(
    string Name,
    string? Headline,
    string? ProfileUrl,
    string? Email = null);

public record ImportCapturedContactsRequest(
    string CompanyName,
    string? CompanyDomain,
    string? JobTitle,
    List<CapturedPersonItem> People);
