using ReferFlow.Domain.Common;
using ReferFlow.Domain.Enums;

namespace ReferFlow.Domain.Entities;

public class Company : BaseEntity, IUserOwnedEntity
{
    public Guid UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string NormalizedName { get; set; } = string.Empty;
    public string? Website { get; set; }
    public string? CareersUrl { get; set; }
    public string? Industry { get; set; }
    public ICollection<Job> Jobs { get; set; } = new List<Job>();
    public ICollection<Contact> Contacts { get; set; } = new List<Contact>();
}

public class Job : SoftDeletableEntity, IUserOwnedEntity
{
    public Guid UserId { get; set; }
    public Guid CompanyId { get; set; }
    public Company Company { get; set; } = null!;
    public string CompanyName { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? ExternalJobId { get; set; }
    public string? JobPlatform { get; set; }
    public string? JobUrl { get; set; }
    public string? CareersUrl { get; set; }
    public string Description { get; set; } = string.Empty;
    public List<string> RequiredSkills { get; set; } = new();
    public string? ExperienceRequirement { get; set; }
    public string? Location { get; set; }
    public WorkMode WorkMode { get; set; } = WorkMode.Unknown;
    public EmploymentType EmploymentType { get; set; } = EmploymentType.FullTime;
    public string? SalaryRange { get; set; }
    public DateTime? ApplicationDeadline { get; set; }
    public string? PersonalNotes { get; set; }
    public JobSourceMethod SourceMethod { get; set; } = JobSourceMethod.Manual;
    public ICollection<Application> Applications { get; set; } = new List<Application>();
}

public class Application : SoftDeletableEntity, IUserOwnedEntity
{
    public Guid UserId { get; set; }
    public Guid JobId { get; set; }
    public Job Job { get; set; } = null!;
    public ApplicationStatus Status { get; set; } = ApplicationStatus.Draft;
    public DateTime? AppliedAt { get; set; }
    public DateTime LastActivityAt { get; set; } = DateTime.UtcNow;
    public DateTime? NextFollowUpAt { get; set; }
    public string? Notes { get; set; }
    public ICollection<ApplicationContact> ApplicationContacts { get; set; } = new List<ApplicationContact>();
    public ICollection<ApplicationStatusHistory> StatusHistory { get; set; } = new List<ApplicationStatusHistory>();
    public ICollection<EmailThread> EmailThreads { get; set; } = new List<EmailThread>();
    public ICollection<FollowUp> FollowUps { get; set; } = new List<FollowUp>();
}

public class ApplicationStatusHistory : BaseEntity, IUserOwnedEntity
{
    public Guid UserId { get; set; }
    public Guid ApplicationId { get; set; }
    public Application Application { get; set; } = null!;
    public ApplicationStatus? FromStatus { get; set; }
    public ApplicationStatus ToStatus { get; set; }
    public string? Reason { get; set; }
    public DateTime ChangedAt { get; set; } = DateTime.UtcNow;
}

public class Contact : SoftDeletableEntity, IUserOwnedEntity
{
    public Guid UserId { get; set; }
    public Guid? CompanyId { get; set; }
    public Company? Company { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string? Designation { get; set; }
    public string? LinkedInUrl { get; set; }
    public string? ContactSource { get; set; }
    public ContactRelationshipType RelationshipType { get; set; } = ContactRelationshipType.Employee;
    public string? Notes { get; set; }
    public ICollection<ApplicationContact> ApplicationContacts { get; set; } = new List<ApplicationContact>();
}

public class ApplicationContact : BaseEntity, IUserOwnedEntity
{
    public Guid UserId { get; set; }
    public Guid ApplicationId { get; set; }
    public Application Application { get; set; } = null!;
    public Guid ContactId { get; set; }
    public Contact Contact { get; set; } = null!;
    public ContactOutreachStatus OutreachStatus { get; set; } = ContactOutreachStatus.NotContacted;
    public DateTime? LastContactedAt { get; set; }
    public DateTime? LastRepliedAt { get; set; }
    public string? Notes { get; set; }
}
