using Microsoft.EntityFrameworkCore;
using ReferFlow.Domain.Entities;

namespace ReferFlow.Application.Interfaces;

public interface IApplicationDbContext
{
    DbSet<UserProfile> UserProfiles { get; }
    DbSet<Resume> Resumes { get; }
    DbSet<ResumeVersion> ResumeVersions { get; }
    DbSet<Company> Companies { get; }
    DbSet<Job> Jobs { get; }
    DbSet<Domain.Entities.Application> Applications { get; }
    DbSet<ApplicationStatusHistory> ApplicationStatusHistory { get; }
    DbSet<Contact> Contacts { get; }
    DbSet<ApplicationContact> ApplicationContacts { get; }
    DbSet<EmailAccount> EmailAccounts { get; }
    DbSet<EmailThread> EmailThreads { get; }
    DbSet<EmailMessage> EmailMessages { get; }
    DbSet<EmailAttachment> EmailAttachments { get; }
    DbSet<FollowUp> FollowUps { get; }
    DbSet<Note> Notes { get; }
    DbSet<Notification> Notifications { get; }
    DbSet<ActivityLog> ActivityLogs { get; }
    DbSet<AIEmailGeneration> AIEmailGenerations { get; }
    DbSet<UserAiConfig> UserAiConfigs { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}
