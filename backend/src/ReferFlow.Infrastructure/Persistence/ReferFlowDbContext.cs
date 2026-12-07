using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using ReferFlow.Application.Interfaces;
using ReferFlow.Domain.Entities;

namespace ReferFlow.Infrastructure.Persistence;

public class ReferFlowDbContext : DbContext, IApplicationDbContext
{
    public ReferFlowDbContext(DbContextOptions<ReferFlowDbContext> options) : base(options) { }

    public DbSet<ApplicationUser> Users => Set<ApplicationUser>();
    public DbSet<UserProfile> UserProfiles => Set<UserProfile>();
    public DbSet<Resume> Resumes => Set<Resume>();
    public DbSet<ResumeVersion> ResumeVersions => Set<ResumeVersion>();
    public DbSet<Company> Companies => Set<Company>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<Domain.Entities.Application> Applications => Set<Domain.Entities.Application>();
    public DbSet<ApplicationStatusHistory> ApplicationStatusHistory => Set<ApplicationStatusHistory>();
    public DbSet<Contact> Contacts => Set<Contact>();
    public DbSet<ApplicationContact> ApplicationContacts => Set<ApplicationContact>();
    public DbSet<EmailAccount> EmailAccounts => Set<EmailAccount>();
    public DbSet<EmailThread> EmailThreads => Set<EmailThread>();
    public DbSet<EmailMessage> EmailMessages => Set<EmailMessage>();
    public DbSet<EmailAttachment> EmailAttachments => Set<EmailAttachment>();
    public DbSet<FollowUp> FollowUps => Set<FollowUp>();
    public DbSet<Note> Notes => Set<Note>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<ActivityLog> ActivityLogs => Set<ActivityLog>();
    public DbSet<AIEmailGeneration> AIEmailGenerations => Set<AIEmailGeneration>();
    public DbSet<UserAiConfig> UserAiConfigs => Set<UserAiConfig>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        var stringListConverter = new ValueConverter<List<string>, string>(
            v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
            v => string.IsNullOrWhiteSpace(v) ? new List<string>() : JsonSerializer.Deserialize<List<string>>(v, (JsonSerializerOptions?)null) ?? new List<string>());

        var stringListComparer = new ValueComparer<List<string>>(
            (a, b) => a != null && b != null && a.SequenceEqual(b),
            v => v.Aggregate(0, (acc, item) => HashCode.Combine(acc, item.GetHashCode())),
            v => v.ToList());

        var isPostgres = string.Equals(
            Database.ProviderName,
            "Npgsql.EntityFrameworkCore.PostgreSQL",
            StringComparison.OrdinalIgnoreCase);

        void ConfigureStringList(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<List<string>> prop)
        {
            prop.HasConversion(stringListConverter, stringListComparer);
            if (isPostgres)
                prop.HasColumnType("jsonb");
        }

        builder.Entity<ApplicationUser>(e =>
        {
            e.ToTable("Users");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.NormalizedEmail).IsUnique();
        });

        builder.Entity<UserProfile>(e =>
        {
            e.ToTable("UserProfiles");
            e.HasIndex(x => x.UserId).IsUnique();
            ConfigureStringList(e.Property(x => x.TechnicalSkills));
            ConfigureStringList(e.Property(x => x.PreferredRoles));
            ConfigureStringList(e.Property(x => x.PreferredLocations));
            e.Property(x => x.TotalExperienceYears).HasPrecision(5, 2);
        });

        builder.Entity<Resume>(e =>
        {
            e.ToTable("Resumes");
            e.HasIndex(x => new { x.UserId, x.IsDeleted });
        });

        builder.Entity<ResumeVersion>(e =>
        {
            e.ToTable("ResumeVersions");
            e.HasIndex(x => new { x.ResumeId, x.VersionNumber }).IsUnique();
            ConfigureStringList(e.Property(x => x.ExtractedSkills));
            e.HasOne(x => x.Resume).WithMany(r => r.Versions).HasForeignKey(x => x.ResumeId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Company>(e =>
        {
            e.ToTable("Companies");
            e.HasIndex(x => new { x.UserId, x.NormalizedName }).IsUnique();
        });

        builder.Entity<Job>(e =>
        {
            e.ToTable("Jobs");
            e.HasIndex(x => new { x.UserId, x.IsDeleted, x.UpdatedAt });
            e.HasIndex(x => new { x.UserId, x.CompanyId });
            ConfigureStringList(e.Property(x => x.RequiredSkills));
            e.HasOne(x => x.Company).WithMany(c => c.Jobs).HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<Domain.Entities.Application>(e =>
        {
            e.ToTable("Applications");
            e.HasIndex(x => new { x.UserId, x.Status, x.IsDeleted });
            e.HasIndex(x => new { x.UserId, x.JobId });
            e.HasOne(x => x.Job).WithMany(j => j.Applications).HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ApplicationStatusHistory>(e =>
        {
            e.ToTable("ApplicationStatusHistory");
            e.HasIndex(x => new { x.ApplicationId, x.ChangedAt });
            e.HasOne(x => x.Application).WithMany(a => a.StatusHistory).HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Contact>(e =>
        {
            e.ToTable("Contacts");
            e.HasIndex(x => new { x.UserId, x.Email });
            e.HasOne(x => x.Company).WithMany(c => c.Contacts).HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<ApplicationContact>(e =>
        {
            e.ToTable("ApplicationContacts");
            e.HasIndex(x => new { x.ApplicationId, x.ContactId }).IsUnique();
            e.HasOne(x => x.Application).WithMany(a => a.ApplicationContacts).HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Contact).WithMany(c => c.ApplicationContacts).HasForeignKey(x => x.ContactId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<EmailAccount>(e =>
        {
            e.ToTable("EmailAccounts");
            e.HasIndex(x => new { x.UserId, x.EmailAddress }).IsUnique();
        });

        builder.Entity<EmailThread>(e =>
        {
            e.ToTable("EmailThreads");
            e.HasIndex(x => new { x.EmailAccountId, x.ProviderThreadId }).IsUnique();
            e.HasIndex(x => new { x.UserId, x.IsUnmatched, x.LastMessageAt });
            e.HasOne(x => x.EmailAccount).WithMany().HasForeignKey(x => x.EmailAccountId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Application).WithMany(a => a.EmailThreads).HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Job).WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Contact).WithMany().HasForeignKey(x => x.ContactId).OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<EmailMessage>(e =>
        {
            e.ToTable("EmailMessages");
            e.HasIndex(x => new { x.EmailAccountId, x.ProviderMessageId }).IsUnique();
            e.HasIndex(x => new { x.EmailThreadId, x.SentAt });
            e.HasOne(x => x.EmailThread).WithMany(t => t.Messages).HasForeignKey(x => x.EmailThreadId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<EmailAttachment>(e =>
        {
            e.ToTable("EmailAttachments");
            e.HasOne(x => x.EmailMessage).WithMany(m => m.Attachments).HasForeignKey(x => x.EmailMessageId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<FollowUp>(e =>
        {
            e.ToTable("FollowUps");
            e.HasIndex(x => new { x.UserId, x.Status, x.DueAt });
            e.HasOne(x => x.Application).WithMany(a => a.FollowUps).HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Contact).WithMany().HasForeignKey(x => x.ContactId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.EmailThread).WithMany().HasForeignKey(x => x.EmailThreadId).OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<Note>(e =>
        {
            e.ToTable("Notes");
            e.HasIndex(x => new { x.UserId, x.ApplicationId });
        });

        builder.Entity<Notification>(e =>
        {
            e.ToTable("Notifications");
            e.HasIndex(x => new { x.UserId, x.IsRead, x.CreatedAt });
        });

        builder.Entity<ActivityLog>(e =>
        {
            e.ToTable("ActivityLogs");
            e.HasIndex(x => new { x.UserId, x.CreatedAt });
        });

        builder.Entity<AIEmailGeneration>(e =>
        {
            e.ToTable("AIEmailGenerations");
            e.HasIndex(x => new { x.UserId, x.CreatedAt });
        });

        builder.Entity<UserAiConfig>(e =>
        {
            e.ToTable("UserAiConfigs");
            e.HasIndex(x => x.UserId).IsUnique();
        });
    }
}
