using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Application.Services;
using ReferFlow.Domain.Entities;
using ReferFlow.Domain.Enums;
using ReferFlow.Domain.Exceptions;
using ReferFlow.Infrastructure.Persistence;
using Xunit;

namespace ReferFlow.UnitTests;

public class TestHelpers
{
    public static (ReferFlowDbContext Db, SqliteConnection Conn) CreateInMemoryDb()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var opts = new DbContextOptionsBuilder<ReferFlowDbContext>().UseSqlite(conn).Options;
        var db = new ReferFlowDbContext(opts);
        db.Database.EnsureCreated();
        return (db, conn);
    }

    public class FakeBroadcaster : INotificationBroadcaster
    {
        public List<NotificationDto> Sent { get; } = new();
        public Task SendToUserAsync(Guid userId, NotificationDto notification, CancellationToken ct = default)
        {
            Sent.Add(notification);
            return Task.CompletedTask;
        }
        public Task SendCapturedContactsToUserAsync(Guid userId, DiscoverContactsResponse response, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task SendCapturedJobsToUserAsync(Guid userId, List<DiscoveredJobDto> jobs, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task SendCapturedDomainToUserAsync(Guid userId, ResolveDomainResponse response, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    public class FakeJobExtractor : IJobExtractionService
    {
        public Task<JobExtractionResult> ExtractFromUrlAsync(string jobUrl, CancellationToken ct = default) =>
            Task.FromResult(new JobExtractionResult(false, null, null, null, null, jobUrl, null, new(), null, null, WorkMode.Unknown, EmploymentType.FullTime, "Blocked"));

        public Task<JobExtractionResult> LookupByJobIdAsync(string jobId, string platform, string? careersUrl, CancellationToken ct = default) =>
            Task.FromResult(new JobExtractionResult(false, null, null, jobId, platform, null, null, new(), null, null, WorkMode.Unknown, EmploymentType.FullTime, "Not found"));
    }

    public class FakeJobDiscovery : IJobDiscoveryService
    {
        public Task<DiscoverJobsResponse> SearchWebJobsAsync(DiscoverJobsQuery query, AiClientOptions? aiOptions = null, CancellationToken ct = default) =>
            Task.FromResult(new DiscoverJobsResponse(new List<DiscoveredJobDto>(), new List<string>(), false));
        public Task<BuildGoogleJobQueryResponse> BuildGoogleJobQueryAsync(string userQuery, AiClientOptions? aiOptions = null, CancellationToken ct = default, List<string>? portals = null) =>
            Task.FromResult(new BuildGoogleJobQueryResponse(userQuery, userQuery, "https://www.google.com/search?q=" + Uri.EscapeDataString(userQuery)));
        public List<DiscoveredJobDto> ProcessCapturedJobs(ImportCapturedJobsRequest request) => new();
    }

    public class NoopAiEmail : IAIEmailService
    {
        public Task<GenerateEmailResponse> GenerateEmailAsync(Guid userId, GenerateEmailRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<GenerateEmailResponse> GenerateReplyAsync(Guid userId, GenerateReplyRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AnalyzeJobResponse> AnalyzeJobAsync(Guid userId, AnalyzeJobRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task SaveDraftAsync(Guid userId, SaveAiDraftRequest request, CancellationToken ct = default) => Task.CompletedTask;
        public Task<AiConfigDto> GetAiConfigAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(new AiConfigDto("Gemini", "gemini-2.0-flash", null, false, true));
        public Task<AiConfigDto> UpdateAiConfigAsync(Guid userId, UpdateAiConfigRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AiClientOptions?> ResolveUserAiOptionsAsync(Guid userId, CancellationToken ct = default) => Task.FromResult<AiClientOptions?>(null);
        public Task<TailorResumeResponse> TailorResumeForJobAsync(Guid userId, TailorResumeRequest request, CancellationToken ct = default) => throw new NotImplementedException();
    }
}

public class JobServiceTests
{
    [Fact]
    public async Task Allows_Multiple_Jobs_For_Same_Company_With_Different_Ids()
    {
        var (db, conn) = TestHelpers.CreateInMemoryDb();
        await using var _ = conn;
        var userId = Guid.NewGuid();
        var svc = new JobService(db, new TestHelpers.FakeJobExtractor(), new TestHelpers.FakeJobDiscovery(), new TestHelpers.NoopAiEmail());

        var job1 = await svc.CreateJobAsync(userId, new CreateJobRequest("Stripe", "Backend Engineer", "REQ-100", "Greenhouse", "https://stripe.com/jobs/100", null, "Build distributed payment systems.", null, null, null));
        var job2 = await svc.CreateJobAsync(userId, new CreateJobRequest("Stripe", "Frontend Engineer", "REQ-101", "Greenhouse", "https://stripe.com/jobs/101", null, "Build merchant dashboards.", null, null, null));

        Assert.Equal(job1.CompanyId, job2.CompanyId);
        Assert.NotEqual(job1.Id, job2.Id);
        Assert.Equal(2, await db.Applications.CountAsync(a => a.UserId == userId));
    }

    [Fact]
    public async Task Rejects_Duplicate_ExternalJobId_Within_Same_Company()
    {
        var (db, conn) = TestHelpers.CreateInMemoryDb();
        await using var _ = conn;
        var userId = Guid.NewGuid();
        var svc = new JobService(db, new TestHelpers.FakeJobExtractor(), new TestHelpers.FakeJobDiscovery(), new TestHelpers.NoopAiEmail());

        await svc.CreateJobAsync(userId, new CreateJobRequest("Datadog", "SWE I", "DD-999", null, null, null, "Ingest metrics.", null, null, null));

        await Assert.ThrowsAsync<ConflictException>(() =>
            svc.CreateJobAsync(userId, new CreateJobRequest("Datadog", "SWE II", "DD-999", null, null, null, "Duplicate job ID.", null, null, null)));
    }
}

public class EmailSynchronizationAndMatchingTests
{
    private class StubGmail : IGmailIntegrationService
    {
        private readonly List<GmailSyncedMessage> _messages;
        public StubGmail(List<GmailSyncedMessage> messages) => _messages = messages;
        public string BuildAuthorizationUrl(Guid userId, string state) => "https://accounts.google.com/o/oauth2/v2/auth";
        public Task<GmailOAuthTokenResult> ExchangeCodeAsync(string code, string redirectUri, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<GmailOAuthTokenResult> RefreshAccessTokenAsync(string refreshToken, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<GmailSendResult> SendEmailAsync(EmailAccount account, GmailSendRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<GmailSyncBatchResult> SyncMessagesAsync(EmailAccount account, CancellationToken ct = default) =>
            Task.FromResult(new GmailSyncBatchResult(_messages, "hist-2"));
        public Task<GmailWatchResult?> RegisterWatchAsync(EmailAccount account, CancellationToken ct = default) => Task.FromResult<GmailWatchResult?>(null);
        public Task<byte[]?> DownloadAttachmentAsync(EmailAccount account, string messageId, string attachmentId, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);
        public Task<bool> TrashMessageAsync(EmailAccount account, string providerMessageId, CancellationToken ct = default) => Task.FromResult(true);
    }

    [Fact]
    public async Task Sync_Is_Idempotent_And_Updates_Application_And_Pauses_FollowUp_On_Reply()
    {
        var (db, conn) = TestHelpers.CreateInMemoryDb();
        await using var _ = conn;
        var userId = Guid.NewGuid();

        var company = new Company { UserId = userId, Name = "Linear", NormalizedName = "linear" };
        var job = new Job { UserId = userId, Company = company, CompanyId = company.Id, CompanyName = "Linear", Title = "Product Engineer", Description = "Build fast UI." };
        var app = new Domain.Entities.Application { UserId = userId, Job = job, JobId = job.Id, Status = ApplicationStatus.OutreachSent };
        var contact = new Contact { UserId = userId, CompanyId = company.Id, Name = "Karri", Email = "karri@linear.example.com", CompanyName = "Linear" };
        var appContact = new ApplicationContact { UserId = userId, Application = app, ApplicationId = app.Id, Contact = contact, ContactId = contact.Id, OutreachStatus = ContactOutreachStatus.AwaitingReply };
        var account = new EmailAccount { UserId = userId, EmailAddress = "me@referflow.dev", EncryptedAccessToken = "x", EncryptedRefreshToken = "y", IsActive = true };
        var thread = new EmailThread { UserId = userId, EmailAccount = account, EmailAccountId = account.Id, Application = app, ApplicationId = app.Id, JobId = job.Id, ContactId = contact.Id, ProviderThreadId = "thr-123", Subject = "Referral" };
        var followUp = new FollowUp { UserId = userId, Application = app, ApplicationId = app.Id, ContactId = contact.Id, Title = "Bump Karri", DueAt = DateTime.UtcNow.AddDays(2), Status = FollowUpStatus.Pending };

        db.AddRange(company, job, app, contact, appContact, account, thread, followUp);
        await db.SaveChangesAsync();

        var incoming = new GmailSyncedMessage(
            "msg-reply-1", "thr-123", "<reply1@linear.example.com>", null,
            EmailDirection.Incoming, "karri@linear.example.com", "Karri",
            "me@referflow.dev", "Me", "Re: Referral", "Happy to refer you!", null,
            DateTime.UtcNow, Array.Empty<GmailSyncedAttachment>());

        var broadcaster = new TestHelpers.FakeBroadcaster();
        var notifSvc = new NotificationService(db, broadcaster);
        var syncSvc = new EmailSynchronizationService(
            db,
            new StubGmail(new List<GmailSyncedMessage> { incoming }),
            new EmailThreadMatchingService(db),
            notifSvc,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<EmailSynchronizationService>.Instance);

        // First sync
        var r1 = await syncSvc.SyncAccountAsync(account.Id);
        // Second sync (duplicate replay)
        var r2 = await syncSvc.SyncAccountAsync(account.Id);

        Assert.Equal(1, r1.NewMessagesImported);
        Assert.Equal(0, r2.NewMessagesImported); // Idempotent
        Assert.Equal(1, await db.EmailMessages.CountAsync(m => m.ProviderMessageId == "msg-reply-1"));

        var updatedApp = await db.Applications.FindAsync(app.Id);
        Assert.Equal(ApplicationStatus.Replied, updatedApp!.Status);

        var updatedFu = await db.FollowUps.FindAsync(followUp.Id);
        Assert.Equal(FollowUpStatus.PausedForReview, updatedFu!.Status);
        Assert.True(updatedFu.IsAutoPausedOnReply);
        Assert.Single(broadcaster.Sent);
    }

    [Fact]
    public async Task Unknown_Thread_Is_Placed_In_Unmatched_Conversations()
    {
        var (db, conn) = TestHelpers.CreateInMemoryDb();
        await using var _ = conn;
        var userId = Guid.NewGuid();
        var account = new EmailAccount { UserId = userId, EmailAddress = "me@referflow.dev", EncryptedAccessToken = "x", EncryptedRefreshToken = "y", IsActive = true };
        db.EmailAccounts.Add(account);
        await db.SaveChangesAsync();

        var unknownMsg = new GmailSyncedMessage(
            "msg-unknown-1", "thr-unknown-9", null, null,
            EmailDirection.Incoming, "stranger@company.example.com", "Stranger",
            "me@referflow.dev", "Me", "Quick intro", "Hello there", null,
            DateTime.UtcNow, Array.Empty<GmailSyncedAttachment>());

        var matcher = new EmailThreadMatchingService(db);
        var match = await matcher.MatchIncomingMessageAsync(account, unknownMsg);

        Assert.True(match.IsUnmatched);
        Assert.Null(match.ApplicationId);
    }
}

public class AiAndFollowUpTests
{
    private class FallbackAiClient : IAiProviderClient
    {
        public Task<AiCompletionResult> GenerateCompletionAsync(string systemPrompt, string userPrompt, AiClientOptions? options = null, CancellationToken ct = default) =>
            Task.FromResult(new AiCompletionResult(string.Empty, string.Empty, "template-fallback-v1"));
        public Task<List<DiscoveredJobDto>> SearchJobsWithAiAsync(DiscoverJobsQuery query, AiClientOptions options, CancellationToken ct = default) =>
            Task.FromResult(new List<DiscoveredJobDto>());
    }

    [Fact]
    public async Task AiEmailService_Highlights_Only_Verified_User_Skills()
    {
        var (db, conn) = TestHelpers.CreateInMemoryDb();
        await using var _ = conn;
        var userId = Guid.NewGuid();

        db.UserProfiles.Add(new UserProfile
        {
            UserId = userId,
            FullName = "Priya Nair",
            Headline = "Backend Engineer",
            CurrentDesignation = "Software Engineer",
            TotalExperienceYears = 4,
            CurrentCompany = "CloudCo",
            TechnicalSkills = new List<string> { "C#", "PostgreSQL", "Docker" },
            ContactEmail = "priya@example.com"
        });
        var company = new Company { UserId = userId, Name = "Vercel", NormalizedName = "vercel" };
        var job = new Job
        {
            UserId = userId,
            Company = company,
            CompanyId = company.Id,
            CompanyName = "Vercel",
            Title = "Systems Engineer",
            RequiredSkills = new List<string> { "PostgreSQL", "Rust", "Kubernetes" },
            Description = "Edge infrastructure."
        };
        db.AddRange(company, job);
        await db.SaveChangesAsync();

        var aiSvc = new AIEmailService(db, new FallbackAiClient(), new ReferFlow.Infrastructure.Services.TokenEncryptionService(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")));
        var res = await aiSvc.GenerateEmailAsync(userId, new GenerateEmailRequest(null, job.Id, null, null, EmailType.ReferralRequest));

        Assert.Contains("PostgreSQL", res.HighlightedSkills);
        Assert.DoesNotContain("Rust", res.HighlightedSkills);
        Assert.DoesNotContain("Rust", res.Body);
    }

    [Fact]
    public async Task FollowUpService_Prevents_Duplicate_Active_Reminders()
    {
        var (db, conn) = TestHelpers.CreateInMemoryDb();
        await using var _ = conn;
        var userId = Guid.NewGuid();

        var company = new Company { UserId = userId, Name = "Stripe", NormalizedName = "stripe" };
        var job = new Job { UserId = userId, Company = company, CompanyId = company.Id, CompanyName = "Stripe", Title = "SWE", Description = "Payments." };
        var app = new Domain.Entities.Application { UserId = userId, Job = job, JobId = job.Id };
        db.AddRange(company, job, app);
        await db.SaveChangesAsync();

        var fuSvc = new FollowUpService(db, new NotificationService(db, new TestHelpers.FakeBroadcaster()));
        await fuSvc.CreateFollowUpAsync(userId, new CreateFollowUpRequest(app.Id, null, null, "Follow up #1", null, DateTime.UtcNow.AddDays(3)));

        await Assert.ThrowsAsync<ConflictException>(() =>
            fuSvc.CreateFollowUpAsync(userId, new CreateFollowUpRequest(app.Id, null, null, "Follow up #2", null, DateTime.UtcNow.AddDays(5))));
    }

    private class StubMailboxVerifier : ReferFlow.Infrastructure.Services.IMailboxVerifier
    {
        private readonly HashSet<string> _validSmtp;
        private readonly HashSet<string> _gravatar;
        private readonly ReferFlow.Infrastructure.Services.SmtpDomainStatus _status;

        public StubMailboxVerifier(
            IEnumerable<string> validSmtpEmails,
            IEnumerable<string>? gravatarEmails = null,
            ReferFlow.Infrastructure.Services.SmtpDomainStatus status = ReferFlow.Infrastructure.Services.SmtpDomainStatus.StrictReachable)
        {
            _validSmtp = new HashSet<string>(validSmtpEmails, StringComparer.OrdinalIgnoreCase);
            _gravatar = new HashSet<string>(gravatarEmails ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            _status = status;
        }

        public Task<List<string>> GetMxHostsAsync(string domain, CancellationToken ct = default)
            => Task.FromResult(_status == ReferFlow.Infrastructure.Services.SmtpDomainStatus.NoMx
                ? new List<string>()
                : new List<string> { $"mx1.{domain}" });

        public Task<ReferFlow.Infrastructure.Services.DomainMxProbeResult> ProbeBatchAsync(string domain, IReadOnlyList<string> candidateEmails, CancellationToken ct = default)
        {
            var dict = new Dictionary<string, ReferFlow.Infrastructure.Services.MailboxCheckOutcome>(StringComparer.OrdinalIgnoreCase);
            foreach (var em in candidateEmails)
            {
                dict[em] = _status switch
                {
                    ReferFlow.Infrastructure.Services.SmtpDomainStatus.NoMx => ReferFlow.Infrastructure.Services.MailboxCheckOutcome.NoMx,
                    ReferFlow.Infrastructure.Services.SmtpDomainStatus.CatchAll => ReferFlow.Infrastructure.Services.MailboxCheckOutcome.CatchAll,
                    ReferFlow.Infrastructure.Services.SmtpDomainStatus.Blocked => ReferFlow.Infrastructure.Services.MailboxCheckOutcome.Blocked,
                    _ => _validSmtp.Contains(em)
                        ? ReferFlow.Infrastructure.Services.MailboxCheckOutcome.Valid
                        : ReferFlow.Infrastructure.Services.MailboxCheckOutcome.Rejected
                };
            }
            return Task.FromResult(new ReferFlow.Infrastructure.Services.DomainMxProbeResult(
                _status != ReferFlow.Infrastructure.Services.SmtpDomainStatus.NoMx,
                new List<string> { $"mx1.{domain}" },
                _status,
                dict));
        }

        public Task<bool> HasGravatarAsync(string email, CancellationToken ct = default)
            => Task.FromResult(_gravatar.Contains(email));
    }

    [Fact]
    public void ContactDiscovery_Generates_Ranked_Corporate_Email_Candidates()
    {
        // Two-word name: first.last and first.<last initial> only (patterns 2-7 removed)
        var twoWord = ReferFlow.Infrastructure.Services.ContactDiscoveryService
            .GenerateEmailCandidates("Maya Chen", "stripe.com", ReferFlow.Infrastructure.Services.ContactDiscoveryService.EmailPattern.FirstDotLastInitial);

        Assert.Equal(new[] { "maya.c@stripe.com", "maya.chen@stripe.com" }, twoWord);

        // Multi-word (3+ words): first.<first letter of last word available>
        var multiWord = ReferFlow.Infrastructure.Services.ContactDiscoveryService
            .GenerateEmailCandidates("Sai Kiran Varma Reddy", "stripe.com", ReferFlow.Infrastructure.Services.ContactDiscoveryService.EmailPattern.FirstDotLast);

        Assert.Equal(new[] { "sai.reddy@stripe.com", "sai.r@stripe.com" }, multiWord);
        Assert.DoesNotContain("sreddy@stripe.com", multiWord);
        Assert.DoesNotContain("sai@stripe.com", multiWord);
        Assert.DoesNotContain("saireddy@stripe.com", multiWord);
    }

    [Fact]
    public async Task ProcessCapturedContacts_Uses_Real_Domain_Pattern_Shows_Only_Succeeded_And_Retries_Failed()
    {
        var (db, conn) = TestHelpers.CreateInMemoryDb();
        await using var _ = conn;
        var userId = Guid.NewGuid();

        // Seed existing saved contact showing this company uses FirstDotLastInitial ("first.l@acme.com")
        db.Contacts.Add(new Contact
        {
            UserId = userId,
            Name = "Chris Morgan",
            Email = "chris.m@acme.com",
            CompanyName = "Acme"
        });
        await db.SaveChangesAsync();

        var verifier = new StubMailboxVerifier(
            validSmtpEmails: new[]
            {
                "elena.v@acme.com",      // matches primary detected first.l pattern
                "jordan.l@acme.com",     // matches primary detected first.l pattern
                "samir.patel@acme.com",  // failed primary (samir.p rejected), matches alt pattern FirstDotLast!
                "priya.sharma@acme.com"  // failed primary (priya.n rejected on middle-name last), matches alt name split!
            },
            gravatarEmails: new[] { "rehan.khan@acme.com" });

        var svc = new ReferFlow.Infrastructure.Services.ContactDiscoveryService(
            db,
            new HttpClient(),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ReferFlow.Infrastructure.Services.ContactDiscoveryService>.Instance,
            verifier);

        var res = await svc.ProcessCapturedContactsAsync(userId, new ImportCapturedContactsRequest(
            "Acme",
            "acme.com",
            "Backend Engineer",
            new List<CapturedPersonItem>
            {
                new("Elena Vance - Engineering Manager | LinkedIn", "Engineering Manager", "https://linkedin.com/in/elena-vance"),
                new("Jordan Lee - Technical Recruiter | LinkedIn", "Technical Recruiter", "https://linkedin.com/in/jordan-lee"),
                new("Samir Patel - Staff Backend Engineer | LinkedIn", "Staff Backend Engineer", "https://linkedin.com/in/samir-patel"),
                new("Priya Sharma Nair - Tech Lead | LinkedIn", "Tech Lead", "https://linkedin.com/in/priya-sharma"),
                new("Rehan Khan - VP Engineering | LinkedIn", "VP Engineering", "https://linkedin.com/in/rehan-khan"),
                new("Ghost Person - Unknown | LinkedIn", "Unknown", "https://linkedin.com/in/ghost")
            }));

        Assert.Equal("first.l@acme.com", res.DetectedPattern);
        Assert.Equal("Saved Contacts", res.PatternSource);

        // Only succeeded profiles returned in Contacts (elena.v + jordan.l)
        Assert.Equal(2, res.Contacts.Count);
        Assert.Contains(res.Contacts, c => c.Name == "Elena Vance" && c.RoleCategory == "Manager" && c.Email == "elena.v@acme.com" && c.VerificationStatus == "SMTP Verified");
        Assert.Contains(res.Contacts, c => c.Name == "Jordan Lee" && c.RoleCategory == "HR / Recruiter" && c.Email == "jordan.l@acme.com");

        // Rejected profiles placed in FailedContacts (Samir Patel, Priya Sharma Nair, Rehan Khan, Ghost Person)
        Assert.NotNull(res.FailedContacts);
        Assert.Equal(4, res.FailedContacts!.Count);

        // Trigger "Try Different Approach" on failed profiles
        var retry = await svc.RetryFailedContactsAsync(userId, new RetryFailedContactsRequest(
            "Acme", "acme.com", "Backend Engineer", res.FailedContacts!, res.DetectedPattern));

        Assert.Equal(3, retry.Contacts.Count); // Samir (FirstDotLast), Priya (First+Middle split), Rehan (Gravatar alt pattern)
        Assert.Contains(retry.Contacts, c => c.Name == "Samir Patel" && c.Email == "samir.patel@acme.com");
        Assert.Contains(retry.Contacts, c => c.Name == "Priya Sharma Nair" && c.Email == "priya.sharma@acme.com");
        Assert.Contains(retry.Contacts, c => c.Name == "Rehan Khan" && c.Email == "rehan.khan@acme.com" && c.VerificationStatus == "Gravatar Verified (Alt Approach)");

        Assert.NotNull(retry.FailedContacts);
        var ghost = Assert.Single(retry.FailedContacts!);
        Assert.Equal("Ghost Person", ghost.Name);
    }

    [Fact]
    public async Task ResolveDomainFromWebsite_Extracts_Corporate_Domain_From_Sales_Emails_And_Persists()
    {
        var (db, conn) = TestHelpers.CreateInMemoryDb();
        await using var _ = conn;
        var userId = Guid.NewGuid();

        db.Companies.Add(new Company { UserId = userId, Name = "Acme Tech", NormalizedName = "acme tech" });
        await db.SaveChangesAsync();

        var verifier = new StubMailboxVerifier(validSmtpEmails: new[] { "elena.vance@acmecorp.com" });
        var svc = new ReferFlow.Infrastructure.Services.ContactDiscoveryService(
            db,
            new HttpClient(),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ReferFlow.Infrastructure.Services.ContactDiscoveryService>.Instance,
            verifier);

        // Marketing site is "getacme.io", but official contact/sales emails expose "@acmecorp.com" (and third-party zendesk is ignored)
        var domRes = await svc.ResolveDomainFromWebsiteAsync(userId, new ResolveDomainFromWebsiteRequest(
            "Acme Tech",
            "https://www.getacme.io",
            CapturedEmails: new List<string>
            {
                "ticket@zendesk.com",
                "sales@acmecorp.com",
                "support@acmecorp.com"
            }));

        Assert.Equal("acmecorp.com", domRes.ResolvedDomain);
        Assert.True(domRes.HasValidMxRecords);
        Assert.Contains("Official website email", domRes.DomainSource);

        // Subsequent extension people capture WITHOUT passing CompanyDomain reuses the saved "acmecorp.com" domain automatically!
        var capRes = await svc.ProcessCapturedContactsAsync(userId, new ImportCapturedContactsRequest(
            "Acme Tech",
            null,
            "Backend Engineer",
            new List<CapturedPersonItem>
            {
                new("Elena Vance - Engineering Manager | LinkedIn", "Engineering Manager", "https://linkedin.com/in/elena-vance")
            }));

        Assert.Equal("acmecorp.com", capRes.ResolvedDomain);
        var elena = Assert.Single(capRes.Contacts);
        Assert.Equal("elena.vance@acmecorp.com", elena.Email);
    }

    [Fact]
    public async Task JobDiscovery_Builds_Latest_Google_Query_And_Parses_Captured_Jobs()
    {
        var svc = new ReferFlow.Infrastructure.Services.JobDiscoveryService(
            new HttpClient(),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            new FallbackAiClient(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ReferFlow.Infrastructure.Services.JobDiscoveryService>.Instance);

        var queryRes = await svc.BuildGoogleJobQueryAsync("Senior React Engineer", portals: new List<string> { "LinkedIn", "Indeed" });
        Assert.Contains("tbs=qdr:w", queryRes.GoogleSearchUrl);
        Assert.Contains("Senior React Engineer", queryRes.ReframedQuery);
        Assert.Contains("site:linkedin.com/jobs", queryRes.ReframedQuery);
        Assert.Contains("site:indeed.com", queryRes.ReframedQuery);
        Assert.DoesNotContain("site:naukri.com", queryRes.ReframedQuery);
        Assert.DoesNotContain("\"", queryRes.ReframedQuery); // Must NOT wrap/end query in quotation marks

        var parsed = svc.ProcessCapturedJobs(new ImportCapturedJobsRequest("Senior React Engineer", new List<CapturedJobItem>
        {
            new("Senior React Engineer at Stripe | LinkedIn", null, "https://www.linkedin.com/jobs/view/123456", "Remote US React TypeScript role", "LinkedIn", null, "3 days ago"),
            new("Stripe hiring Staff Frontend Engineer - Greenhouse", null, "https://boards.greenhouse.io/stripe/jobs/999", "Full-time frontend"),
            new("Java Developer - Bengaluru, Karnataka - Indeed.com", "Bengaluru, Karnataka", "https://in.indeed.com/viewjob?jk=abc123", "Apply for Java Developer at Infosys in Bengaluru. 2 weeks ago", "Indeed", null, "2 weeks ago"),
            new("Backend Engineer - TCS - Chennai, Tamil Nadu - Naukri.com", null, "https://www.naukri.com/job-listings-backend-tcs-chennai-999", "5 days ago · 3-5 yrs · Chennai", "Naukri", null, "5 days ago")
        }));

        Assert.Equal(4, parsed.Count);
        Assert.Equal("Stripe", parsed[0].CompanyName);
        Assert.Equal("Senior React Engineer", parsed[0].Title);
        Assert.Equal("LinkedIn", parsed[0].Source);
        Assert.Equal(WorkMode.Remote, parsed[0].WorkMode);
        Assert.NotNull(parsed[0].PublishedAt);
        Assert.True(parsed[0].PublishedAt! < DateTime.UtcNow.AddDays(-2));

        Assert.Equal("Stripe", parsed[1].CompanyName);
        Assert.Equal("Greenhouse", parsed[1].Source);
        Assert.Null(parsed[1].PublishedAt); // Should NOT fake DateTime.UtcNow when no posted date exists

        // Indeed job must extract Infosys (from snippet), NOT put "Bengaluru, Karnataka" in CompanyName
        Assert.Equal("Infosys", parsed[2].CompanyName);
        Assert.Equal("Bengaluru, Karnataka", parsed[2].Location);
        Assert.Equal("Indeed", parsed[2].Source);
        Assert.NotNull(parsed[2].PublishedAt);
        Assert.True(parsed[2].PublishedAt! < DateTime.UtcNow.AddDays(-12));

        // Naukri job must separate TCS as CompanyName and Chennai, Tamil Nadu as Location
        Assert.Equal("TCS", parsed[3].CompanyName);
        Assert.Equal("Chennai, Tamil Nadu", parsed[3].Location);
        Assert.Equal("Naukri", parsed[3].Source);
        Assert.NotNull(parsed[3].PublishedAt);
    }

    [Fact]
    public async Task EmailSync_Detects_550_Bounce_Marks_Contact_Bounced_And_Discovery_Skips_Bounced_Pattern()
    {
        var (db, conn) = TestHelpers.CreateInMemoryDb();
        await using var _ = conn;
        var userId = Guid.NewGuid();

        var company = new Company { UserId = userId, Name = "Siemens", NormalizedName = "siemens", Website = "https://siemens.example" };
        var job = new Job { UserId = userId, Company = company, CompanyId = company.Id, CompanyName = "Siemens", Title = "Backend Engineer", Description = "Microservices" };
        var app = new Domain.Entities.Application { UserId = userId, Job = job, JobId = job.Id, Status = ApplicationStatus.OutreachSent };
        var contact = new Contact { UserId = userId, CompanyId = company.Id, Name = "Parinitha Shankar", Email = "parinitha.shankar@siemens.example", CompanyName = "Siemens" };
        var appContact = new ApplicationContact { UserId = userId, Application = app, ApplicationId = app.Id, Contact = contact, ContactId = contact.Id, OutreachStatus = ContactOutreachStatus.AwaitingReply };
        var account = new EmailAccount { UserId = userId, EmailAddress = "me@gmail.com", EncryptedAccessToken = "x", EncryptedRefreshToken = "y", IsActive = true };
        var outThread = new EmailThread { UserId = userId, EmailAccount = account, EmailAccountId = account.Id, Application = app, ApplicationId = app.Id, JobId = job.Id, ContactId = contact.Id, ProviderThreadId = "thr-out-1", Subject = "Referral Request", Status = EmailThreadStatus.AwaitingReply };
        var outMsg = new EmailMessage { UserId = userId, EmailThread = outThread, EmailAccountId = account.Id, ProviderMessageId = "msg-out-1", Direction = EmailDirection.Outgoing, FromEmail = "me@gmail.com", ToEmail = "parinitha.shankar@siemens.example", Subject = "Referral Request", BodyText = "Hi Parinitha", SentAt = DateTime.UtcNow.AddMinutes(-5) };
        var followUp = new FollowUp { UserId = userId, Application = app, ApplicationId = app.Id, ContactId = contact.Id, Title = "Follow up", DueAt = DateTime.UtcNow.AddDays(3), Status = FollowUpStatus.Pending };

        db.AddRange(company, job, app, contact, appContact, account, outThread, outMsg, followUp);
        await db.SaveChangesAsync();

        // Separate Gmail thread DSN bounce message from Mail Delivery Subsystem
        var bounceMsg = new GmailSyncedMessage(
            "msg-bounce-1",
            "thr-dsn-999",
            "<bounce@googlemail.com>",
            null,
            EmailDirection.Incoming,
            "mailer-daemon@googlemail.com",
            "Mail Delivery Subsystem",
            "me@gmail.com",
            "Me",
            "Delivery Status Notification (Failure)",
            "Message blocked\nYour message to parinitha.shankar@siemens.example has been blocked.\n550 5.4.1 Recipient address rejected: Access denied.",
            null,
            DateTime.UtcNow,
            Array.Empty<GmailSyncedAttachment>());

        var stubGmail = new StubGmailForBounceTest(new List<GmailSyncedMessage> { bounceMsg });
        var broadcaster = new TestHelpers.FakeBroadcaster();
        var syncSvc = new EmailSynchronizationService(
            db,
            stubGmail,
            new EmailThreadMatchingService(db),
            new NotificationService(db, broadcaster),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<EmailSynchronizationService>.Instance);

        var syncRes = await syncSvc.SyncAccountAsync(account.Id);

        Assert.Equal(1, syncRes.NewMessagesImported);
        Assert.Equal(1, syncRes.ThreadsMatched);
        Assert.Equal(0, syncRes.UnmatchedMessages);

        var refreshedThread = await db.EmailThreads.FindAsync(outThread.Id);
        Assert.Equal(EmailThreadStatus.Bounced, refreshedThread!.Status);

        var refreshedApp = await db.Applications.FindAsync(app.Id);
        Assert.Equal(ApplicationStatus.OutreachSent, refreshedApp!.Status); // Not falsely marked Replied

        var refreshedAc = await db.ApplicationContacts.FindAsync(appContact.Id);
        Assert.Equal(ContactOutreachStatus.Bounced, refreshedAc!.OutreachStatus);

        var refreshedFu = await db.FollowUps.FindAsync(followUp.Id);
        Assert.Equal(FollowUpStatus.Cancelled, refreshedFu!.Status);

        var refreshedContact = await db.Contacts.FindAsync(contact.Id);
        Assert.Contains("[Bounced:", refreshedContact!.Notes);
        Assert.Contains(broadcaster.Sent, n => n.Type == NotificationType.EmailBounced);

        // ContactDiscoveryService skips bounced contacts & shifts default pattern away from bounced FirstDotLast
        var discoverySvc = new ReferFlow.Infrastructure.Services.ContactDiscoveryService(
            db,
            new HttpClient(),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ReferFlow.Infrastructure.Services.ContactDiscoveryService>.Instance,
            new StubMailboxVerifier(Array.Empty<string>(), status: ReferFlow.Infrastructure.Services.SmtpDomainStatus.Blocked));

        var discRes = await discoverySvc.ProcessCapturedContactsAsync(userId, new ImportCapturedContactsRequest(
            "Siemens",
            "siemens.example",
            "Software Engineer",
            new List<CapturedPersonItem>
            {
                new("Sofia Mahajan - HR | LinkedIn", "HR", "https://linkedin.com/in/sofia-mahajan")
            }));

        Assert.Equal("first.l@siemens.example", discRes.DetectedPattern);

        // Verify Inbox filtering: Matched excludes bounced threads; Failed tab returns bounced threads
        var realThread = new EmailThread { UserId = userId, EmailAccountId = account.Id, ApplicationId = app.Id, JobId = job.Id, ContactId = contact.Id, ProviderThreadId = "thr-real-1", Subject = "Real Conversation", Status = EmailThreadStatus.Replied, LastMessageAt = DateTime.UtcNow };
        db.EmailThreads.Add(realThread);
        db.EmailMessages.Add(new EmailMessage { UserId = userId, EmailThread = realThread, EmailAccountId = account.Id, ProviderMessageId = "msg-real-1", Direction = EmailDirection.Incoming, FromEmail = "recruiter@siemens.example", ToEmail = "me@gmail.com", Subject = "Real Conversation", BodyText = "Let's schedule a chat!", SentAt = DateTime.UtcNow, ProviderStatus = "Synced" });
        await db.SaveChangesAsync();

        var emailSvc = new EmailService(
            db,
            stubGmail,
            new ReferFlow.Infrastructure.Services.TokenEncryptionService(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),
            new ReferFlow.Infrastructure.Services.LocalFileStorageService(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()),
            new NotificationService(db, broadcaster));

        var matchedPage = await emailSvc.GetThreadsAsync(userId, unmatchedOnly: false, importantOnly: null, applicationId: null, search: null);
        Assert.Single(matchedPage.Items);
        Assert.Equal(realThread.Id, matchedPage.Items[0].Id);

        var failedPage = await emailSvc.GetThreadsAsync(userId, unmatchedOnly: null, importantOnly: null, applicationId: null, search: null, bouncedOnly: true);
        Assert.Single(failedPage.Items);
        Assert.Equal(outThread.Id, failedPage.Items[0].Id);
        Assert.Equal(EmailThreadStatus.Bounced, failedPage.Items[0].Status);
    }

    [Fact]
    public async Task ResumeParser_Decodes_FlateDecode_And_CMap_Pdf_And_Extracts_Profile_Fields()
    {
        // Build a real compressed PDF containing both a FlateDecode content stream and an Identity-H ToUnicode CMap
        static byte[] CompressZlib(string ascii)
        {
            using var ms = new MemoryStream();
            using (var zs = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            {
                var b = System.Text.Encoding.Latin1.GetBytes(ascii);
                zs.Write(b, 0, b.Length);
            }
            return ms.ToArray();
        }

        // Map glyph codes <0001>..<0004> to "Asha" inside ToUnicode CMap
        var cmapSource = "/CIDInit /ProcSet findresource begin 12 dict begin begincmap\n" +
                         "4 beginbfchar\n<0001> <0041>\n<0002> <0073>\n<0003> <0068>\n<0004> <0061>\nendbfchar\nendcmap";
        var contentSource = "BT /F1 12 Tf 50 750 Tm <0001000200030004> Tj ( Nair) Tj\n" +
                            "0 -18 Td (Senior Backend Engineer at Google) Tj\n" +
                            "0 -18 Td (asha.nair@example.com | linkedin.com/in/asha-nair | Bengaluru, India) Tj\n" +
                            "0 -18 Td (6 years of experience building C#, .NET, PostgreSQL, Docker) Tj ET";

        var cmapBytes = CompressZlib(cmapSource);
        var contentBytes = CompressZlib(contentSource);

        using var pdf = new MemoryStream();
        void WriteStr(string s) { var b = System.Text.Encoding.Latin1.GetBytes(s); pdf.Write(b, 0, b.Length); }

        WriteStr("%PDF-1.5\n");
        WriteStr("1 0 obj << /Type /Font /Subtype /Type0 /ToUnicode 2 0 R >> endobj\n");
        WriteStr("3 0 obj << /Resources << /Font << /F1 1 0 R >> >> >> endobj\n");
        WriteStr($"2 0 obj << /Length {cmapBytes.Length} /Filter /FlateDecode >> stream\n");
        pdf.Write(cmapBytes, 0, cmapBytes.Length);
        WriteStr("\nendstream\nendobj\n");
        WriteStr($"4 0 obj << /Length {contentBytes.Length} /Filter /FlateDecode >> stream\n");
        pdf.Write(contentBytes, 0, contentBytes.Length);
        WriteStr("\nendstream\nendobj\n%%EOF");

        pdf.Position = 0;
        var parser = new ReferFlow.Infrastructure.Services.ResumeParserService();
        var result = await parser.ParseAsync(pdf, "Asha_Resume.pdf", "application/pdf");

        Assert.Contains("Asha Nair", result.ExtractedText);
        Assert.NotNull(result.SuggestedProfile);
        Assert.Equal("Asha Nair", result.SuggestedProfile!.FullName);
        Assert.Equal("asha.nair@example.com", result.SuggestedProfile.ContactEmail);
        Assert.Equal("Senior Backend Engineer", result.SuggestedProfile.CurrentDesignation);
        Assert.Equal("Google", result.SuggestedProfile.CurrentCompany);
        Assert.Equal(6, result.SuggestedProfile.TotalExperienceYears);
        Assert.Equal("https://linkedin.com/in/asha-nair", result.SuggestedProfile.LinkedInUrl);
        Assert.Contains("C#", result.ExtractedSkills);
        Assert.Contains("PostgreSQL", result.ExtractedSkills);
        Assert.DoesNotContain("Go", result.ExtractedSkills); // Should NOT match "Google" as "Go"
    }

    [Fact]
    public async Task TailorResumeForJob_Adapts_For_JD_Keeps_Original_Untouched_And_Attaches_Temporary_File()
    {
        var (db, conn) = TestHelpers.CreateInMemoryDb();
        await using var _ = conn;
        var userId = Guid.NewGuid();

        db.UserProfiles.Add(new UserProfile
        {
            UserId = userId,
            FullName = "Asha Nair",
            Headline = "Backend Engineer",
            CurrentDesignation = "Senior Backend Engineer",
            TotalExperienceYears = 6,
            CurrentCompany = "CloudCo",
            TechnicalSkills = new List<string> { "C#", "PostgreSQL", "Docker" },
            ContactEmail = "asha@example.com"
        });
        var company = new Company { UserId = userId, Name = "Stripe", NormalizedName = "stripe" };
        var job = new Job { UserId = userId, Company = company, CompanyId = company.Id, CompanyName = "Stripe", Title = "Staff Backend Engineer", RequiredSkills = new List<string> { "PostgreSQL", "C#" }, Description = "Distributed payments & C# services." };
        var app = new Domain.Entities.Application { UserId = userId, Job = job, JobId = job.Id };
        var contact = new Contact { UserId = userId, CompanyId = company.Id, Name = "Maya Chen", Email = "maya@stripe.example", CompanyName = "Stripe" };
        var account = new EmailAccount { UserId = userId, EmailAddress = "asha@gmail.com", EncryptedAccessToken = "x", EncryptedRefreshToken = "y", IsActive = true };
        var resume = new Resume { UserId = userId, Title = "Main Resume", IsDefault = true };
        var version = new ResumeVersion
        {
            UserId = userId,
            Resume = resume,
            ResumeId = resume.Id,
            VersionNumber = 1,
            FileName = "Asha_Resume.pdf",
            ContentType = "application/pdf",
            FileSizeBytes = 1024,
            StoragePath = "unused/original.pdf",
            ExtractedText = "Asha Nair\nasha@example.com\nSenior Backend Engineer\nBuilt C# and PostgreSQL APIs at CloudCo.",
            ExtractedSkills = new List<string> { "C#", "PostgreSQL" },
            ExtractedSummary = "Backend engineer focused on APIs."
        };
        db.AddRange(company, job, app, contact, account, resume, version);
        await db.SaveChangesAsync();

        var encryption = new ReferFlow.Infrastructure.Services.TokenEncryptionService(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test"));
        var aiSvc = new AIEmailService(db, new FallbackAiClient(), encryption);

        var tailored = await aiSvc.TailorResumeForJobAsync(userId, new TailorResumeRequest(app.Id, null, version.Id));
        Assert.Equal("Asha_Resume.pdf", tailored.FileName);
        Assert.Contains("Stripe", tailored.TailoredSummary);
        Assert.Contains("Staff Backend Engineer", tailored.TailoredSummary);
        Assert.Contains("PostgreSQL", tailored.HighlightedSkills);

        var tempStore = new ReferFlow.Infrastructure.Services.TemporaryResumeStore();
        var storage = new ReferFlow.Infrastructure.Services.LocalFileStorageService(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        var parser = new ReferFlow.Infrastructure.Services.ResumeParserService();
        var resumeSvc = new ResumeService(db, storage, parser, tempStore);

        // Save temporary tailored PDF keeping exact original filename; verify DB ResumeVersions still == 1
        var tempDto = await resumeSvc.CreateTemporaryResumeAsync(userId, new CreateTemporaryResumeRequest(version.Id, tailored.TailoredText, tailored.TailoredSummary));
        Assert.Equal("Asha_Resume.pdf", tempDto.FileName);
        Assert.Equal("application/pdf", tempDto.ContentType);
        Assert.Equal(1, await db.ResumeVersions.CountAsync(v => v.UserId == userId));

        // Verify generated temporary PDF and DOCX round-trip cleanly through ResumeParserService
        var storedPdf = tempStore.Get(userId, tempDto.TempResumeId)!;
        using (var pdfMs = new MemoryStream(storedPdf.Content))
        {
            var reparsedPdf = await parser.ParseAsync(pdfMs, storedPdf.FileName, storedPdf.ContentType);
            Assert.Contains("Staff Backend Engineer", reparsedPdf.ExtractedText);
        }
        var tempDocx = tempStore.Create(userId, version.Id, "Asha_Resume.docx", tailored.TailoredText, tailored.TailoredSummary);
        using (var docxMs = new MemoryStream(tempDocx.Content))
        {
            var reparsedDocx = await parser.ParseAsync(docxMs, tempDocx.FileName, tempDocx.ContentType);
            Assert.Contains("Staff Backend Engineer", reparsedDocx.ExtractedText);
        }

        // Send email attaching TempResumeId and verify the tailored temporary attachment bytes are passed to Gmail
        var recordingGmail = new RecordingGmailForTempAttachment();
        var emailSvc = new EmailService(db, recordingGmail, encryption, storage, new NotificationService(db, new TestHelpers.FakeBroadcaster()), tempStore);

        await emailSvc.SendOutreachEmailAsync(userId, new SendEmailRequest(
            account.Id, app.Id, contact.Id, "Referral inquiry", "Hi Maya, please see attached.",
            ResumeVersionId: version.Id, AttachResume: true, TempResumeId: tempDto.TempResumeId));

        Assert.NotNull(recordingGmail.LastAttachments);
        var sentAtt = Assert.Single(recordingGmail.LastAttachments!);
        Assert.Equal("Asha_Resume.pdf", sentAtt.FileName);
        Assert.Equal(tempDto.SizeBytes, sentAtt.Content.Length);
    }

    [Fact]
    public async Task PdfTextExtractor_Joins_SameLine_BT_ET_Tm_Blocks_And_SelfHeals_Corrupt_Tailored_Resume()
    {
        static byte[] CompressZlib(string ascii)
        {
            using var ms = new MemoryStream();
            using (var zs = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            {
                var b = System.Text.Encoding.Latin1.GetBytes(ascii);
                zs.Write(b, 0, b.Length);
            }
            return ms.ToArray();
        }

        // Word-style PDF stream with separate BT..ET blocks sharing the same y=728.38 baseline
        var content = """
            BT /F1 12 Tf 1 0 0 1 36 750 Tm (Asha Nair) Tj ET
            BT /F1 11 Tf 1 0 0 1 36 728.38 Tm (Lead Backend Engineer) Tj ET
            BT /F1 11 Tf 1 0 0 1 311.64 728.38 Tm (| .NET Core | PostgreSQL) Tj ET
            BT /F1 10 Tf 1 0 0 1 36 710 Tm (asha@example.com) Tj ET
            BT /F1 10 Tf 1 0 0 1 36 690 Tm (PROFESSIONAL SUMMARY) Tj ET
            BT /F1 10 Tf 1 0 0 1 36 676 Tm (Old summary line that should be replaced cleanly.) Tj ET
            BT /F1 10 Tf 1 0 0 1 36 656 Tm (TECHNICAL SKILLS) Tj ET
            BT /F1 10 Tf 1 0 0 1 36 642 Tm (C#, .NET, SQL) Tj ET
            BT /F1 10 Tf 1 0 0 1 36 622 Tm (WORK EXPERIENCE) Tj ET
            BT /F1 10 Tf 1 0 0 1 36 608 Tm (Built distributed APIs at CloudCo for 6 years.) Tj ET
            """;

        var compressed = CompressZlib(content);
        using var pdfStream = new MemoryStream();
        void W(string s) { var b = System.Text.Encoding.Latin1.GetBytes(s); pdfStream.Write(b, 0, b.Length); }
        W("%PDF-1.5\n1 0 obj << /Type /Font >> endobj\n");
        W($"2 0 obj << /Length {compressed.Length} /Filter /FlateDecode >> stream\n");
        pdfStream.Write(compressed, 0, compressed.Length);
        W("\nendstream\nendobj\n%%EOF");
        var pdfBytes = pdfStream.ToArray();

        // 1. Verify PdfTextExtractor keeps same-Y BT/ET blocks on one line
        var parser = new ReferFlow.Infrastructure.Services.ResumeParserService();
        using (var parseMs = new MemoryStream(pdfBytes))
        {
            var parsed = await parser.ParseAsync(parseMs, "Asha_Resume.pdf", "application/pdf");
            Assert.Contains("Lead Backend Engineer | .NET Core | PostgreSQL", parsed.ExtractedText);
        }

        // 2. Verify TailorResumeForJobAsync auto-heals legacy corrupt ExtractedText in DB from storage
        var storage = new InMemoryFileStorageForTest();
        var userId = Guid.NewGuid();
        using var saveMs = new MemoryStream(pdfBytes);
        var storagePath = await storage.SaveFileAsync(userId, "resumes", "Asha_Resume.pdf", saveMs, "application/pdf");

        var (db, conn) = TestHelpers.CreateInMemoryDb();
        await using var _ = conn;
        db.UserProfiles.Add(new UserProfile
        {
            UserId = userId,
            FullName = "Asha Nair",
            CurrentDesignation = "Lead Backend Engineer",
            TotalExperienceYears = 6,
            TechnicalSkills = new List<string> { "C#", "PostgreSQL", "Docker" },
            ContactEmail = "asha@example.com"
        });
        var company = new Company { UserId = userId, Name = "Stripe", NormalizedName = "stripe" };
        var job = new Job { UserId = userId, Company = company, CompanyId = company.Id, CompanyName = "Stripe", Title = "Staff Backend Engineer", RequiredSkills = new List<string> { "PostgreSQL", "C#" }, Description = "Payments platform in C# and PostgreSQL." };
        var resume = new Resume { UserId = userId, Title = "Main PDF", IsDefault = true };
        var corruptGibberish = "Identity Adobe e \u00f4w\u00fb \u00ef\u20ac " + new string('\u00fd', 120) + " endobj \u00beT>m\u00a5\u00f6\u02c6w " + new string('\u00fb', 150);
        var version = new ResumeVersion
        {
            UserId = userId,
            Resume = resume,
            ResumeId = resume.Id,
            VersionNumber = 1,
            FileName = "Asha_Resume.pdf",
            ContentType = "application/pdf",
            FileSizeBytes = pdfBytes.Length,
            StoragePath = storagePath,
            ExtractedText = corruptGibberish,
            ExtractedSkills = new List<string>(),
            ExtractedSummary = string.Empty
        };
        db.AddRange(company, job, resume, version);
        await db.SaveChangesAsync();

        var encryption = new ReferFlow.Infrastructure.Services.TokenEncryptionService(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test"));
        var aiSvc = new AIEmailService(db, new FallbackAiClient(), encryption, storage, parser);

        var tailored = await aiSvc.TailorResumeForJobAsync(userId, new TailorResumeRequest(null, job.Id, version.Id));
        Assert.DoesNotContain("Identity Adobe", tailored.OriginalText);
        Assert.DoesNotContain("Identity Adobe", tailored.TailoredText);
        Assert.Contains("Built distributed APIs at CloudCo for 6 years.", tailored.TailoredText);
        Assert.DoesNotContain("Old summary line that should be replaced cleanly.", tailored.TailoredText);

        // Only 1 PROFESSIONAL SUMMARY heading (replaced in-place, not duplicated)
        var summaryHeadingCount = tailored.TailoredText.Replace("\r\n", "\n").Split('\n').Count(l => l.Trim() == "PROFESSIONAL SUMMARY");
        Assert.Equal(1, summaryHeadingCount);

        // Original stored PDF bytes remain untouched
        await using var readOriginal = await storage.OpenReadAsync(storagePath);
        using var origCopy = new MemoryStream();
        await readOriginal!.CopyToAsync(origCopy);
        Assert.Equal(pdfBytes, origCopy.ToArray());

        // Temporary PDF fits cleanly on 1 page and round-trips without mojibake
        var tempStore = new ReferFlow.Infrastructure.Services.TemporaryResumeStore();
        var tempPdf = tempStore.Create(userId, version.Id, version.FileName, tailored.TailoredText, tailored.TailoredSummary);
        var rawTempPdf = System.Text.Encoding.Latin1.GetString(tempPdf.Content);
        Assert.Contains("/Count 1", rawTempPdf);
    }

    [Fact]
    public async Task GenerateEmail_Omits_Raw_Resume_Header_Synthetic_JobId_And_Noisy_Scrape_Designation()
    {
        var (db, conn) = TestHelpers.CreateInMemoryDb();
        await using var _ = conn;
        var userId = Guid.NewGuid();

        db.UserProfiles.Add(new UserProfile
        {
            UserId = userId,
            FullName = "ANNAMALAI ESWARAN A",
            CurrentDesignation = "Software Engineer I",
            CurrentCompany = "NAF Technologies, Chennai",
            TotalExperienceYears = 2,
            TechnicalSkills = new List<string> { "C#", ".NET", "ASP.NET Core", "Entity Framework" },
            LinkedInUrl = "https://linkedin.com/in/annamalai-eswaran"
        });
        var company = new Company { UserId = userId, Name = "SANeForce — Chennai, Tamil Nadu, India", NormalizedName = "saneforce" };
        var job = new Job
        {
            UserId = userId,
            Company = company,
            CompanyId = company.Id,
            CompanyName = "SANeForce — Chennai, Tamil Nadu, India",
            Title = ".NET Developer",
            ExternalJobId = "cap-552873415",
            RequiredSkills = new List<string> { "C#", ".NET" },
            Description = "Build .NET APIs."
        };
        var contact = new Contact
        {
            UserId = userId,
            CompanyId = company.Id,
            Name = "Samantha",
            Email = "samantha@saneforce.example",
            CompanyName = "SANeForce",
            Designation = "Experience ; Sr. HR Executive. SANeForce - Sales Force Automation | Pharma CRM |...."
        };
        var resume = new Resume { UserId = userId, Title = "Main", IsDefault = true };
        var version = new ResumeVersion
        {
            UserId = userId,
            Resume = resume,
            ResumeId = resume.Id,
            VersionNumber = 1,
            FileName = "Resume.pdf",
            ContentType = "application/pdf",
            StoragePath = "unused.pdf",
            ExtractedText = "ANNAMALAI ESWARAN A\nChennai | +91 9943902834 | a@gmail.com\nPROFESSIONAL SUMMARY\nDelivered 20+ enterprise modules using C# and .NET Core.\nTECHNICAL SKILLS\nC#, .NET Core",
            ExtractedSkills = new List<string> { "C#", ".NET Core" },
            ExtractedSummary = "ANNAMALAI ESWARAN A Chennai | +91 9943902834 | a@gmail.com PROFESSIONAL SUMMARY Delivered 20+ enterprise w..."
        };
        db.AddRange(company, job, contact, resume, version);
        await db.SaveChangesAsync();

        var parser = new ReferFlow.Infrastructure.Services.ResumeParserService();
        using var txtMs = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(version.ExtractedText));
        var parsedClean = await parser.ParseAsync(txtMs, "Resume.txt", "text/plain");
        Assert.Equal("Delivered 20+ enterprise modules using C# and .NET Core.", parsedClean.Summary);

        var aiSvc = new AIEmailService(db, new FallbackAiClient(), new ReferFlow.Infrastructure.Services.TokenEncryptionService(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")));
        var generated = await aiSvc.GenerateEmailAsync(userId, new GenerateEmailRequest(null, job.Id, contact.Id, version.Id, EmailType.ReferralRequest));

        Assert.DoesNotContain("cap-552873415", generated.Subject);
        Assert.DoesNotContain("Chennai, Tamil Nadu, India", generated.Subject);
        Assert.Contains("Referral request for .NET Developer at SANeForce", generated.Subject);
        Assert.DoesNotContain("9943902834", generated.Body);
        Assert.DoesNotContain("PROFESSIONAL SUMMARY", generated.Body);
        Assert.DoesNotContain("Experience ; Sr. HR Executive", generated.Body);
        Assert.Contains("Delivered 20+ enterprise modules using C# and .NET Core.", generated.Body);
        Assert.Contains("Annamalai Eswaran A", generated.Body);
    }

    private sealed class InMemoryFileStorageForTest : IFileStorageService
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
        public async Task<string> SaveFileAsync(Guid userId, string folder, string fileName, Stream content, string contentType, CancellationToken ct = default)
        {
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            var key = $"{userId:N}/{folder}/{fileName}";
            _files[key] = ms.ToArray();
            return key;
        }
        public Task<Stream?> OpenReadAsync(string storagePath, CancellationToken ct = default) =>
            Task.FromResult<Stream?>(_files.TryGetValue(storagePath, out var bytes) ? new MemoryStream(bytes) : null);
        public Task DeleteFileAsync(string storagePath, CancellationToken ct = default)
        {
            _files.Remove(storagePath);
            return Task.CompletedTask;
        }
    }

    private class RecordingGmailForTempAttachment : IGmailIntegrationService
    {
        public IReadOnlyList<EmailAttachmentUpload>? LastAttachments { get; private set; }
        public string BuildAuthorizationUrl(Guid userId, string state) => "";
        public Task<GmailOAuthTokenResult> ExchangeCodeAsync(string code, string redirectUri, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<GmailOAuthTokenResult> RefreshAccessTokenAsync(string refreshToken, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<GmailSendResult> SendEmailAsync(EmailAccount account, GmailSendRequest request, CancellationToken ct = default)
        {
            LastAttachments = request.Attachments;
            return Task.FromResult(new GmailSendResult("msg-temp-1", "thr-temp-1", "<msg@gmail.com>", DateTime.UtcNow));
        }
        public Task<GmailSyncBatchResult> SyncMessagesAsync(EmailAccount account, CancellationToken ct = default) =>
            Task.FromResult(new GmailSyncBatchResult(Array.Empty<GmailSyncedMessage>(), "h1"));
        public Task<GmailWatchResult?> RegisterWatchAsync(EmailAccount account, CancellationToken ct = default) => Task.FromResult<GmailWatchResult?>(null);
        public Task<byte[]?> DownloadAttachmentAsync(EmailAccount account, string messageId, string attachmentId, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);
        public Task<bool> TrashMessageAsync(EmailAccount account, string providerMessageId, CancellationToken ct = default) => Task.FromResult(true);
    }

    private class StubGmailForBounceTest : IGmailIntegrationService
    {
        private readonly List<GmailSyncedMessage> _msgs;
        public List<string> TrashedMessageIds { get; } = new();
        public StubGmailForBounceTest(List<GmailSyncedMessage> msgs) => _msgs = msgs;
        public string BuildAuthorizationUrl(Guid userId, string state) => "";
        public Task<GmailOAuthTokenResult> ExchangeCodeAsync(string code, string redirectUri, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<GmailOAuthTokenResult> RefreshAccessTokenAsync(string refreshToken, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<GmailSendResult> SendEmailAsync(EmailAccount account, GmailSendRequest request, CancellationToken ct = default) =>
            Task.FromResult(new GmailSendResult($"msg-out-{Guid.NewGuid():N}", $"thr-out-{Guid.NewGuid():N}", "<out@gmail.com>", DateTime.UtcNow));
        public Task<GmailSyncBatchResult> SyncMessagesAsync(EmailAccount account, CancellationToken ct = default) =>
            Task.FromResult(new GmailSyncBatchResult(_msgs, "hist-3"));
        public Task<GmailWatchResult?> RegisterWatchAsync(EmailAccount account, CancellationToken ct = default) => Task.FromResult<GmailWatchResult?>(null);
        public Task<byte[]?> DownloadAttachmentAsync(EmailAccount account, string messageId, string attachmentId, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);
        public Task<bool> TrashMessageAsync(EmailAccount account, string providerMessageId, CancellationToken ct = default)
        {
            TrashedMessageIds.Add(providerMessageId);
            return Task.FromResult(true);
        }
    }

    [Fact]
    public async Task MultiPatternProbe_AutoTrashes_Gmail_Bounces_Transfers_FollowUp_And_Hides_Suppressed_Spam()
    {
        var (db, conn) = TestHelpers.CreateInMemoryDb();
        await using var _ = conn;
        var userId = Guid.NewGuid();

        var company = new Company { UserId = userId, Name = "NAF", NormalizedName = "naf", Website = "https://naf.example" };
        var job = new Job { UserId = userId, Company = company, CompanyId = company.Id, CompanyName = "NAF", Title = "SWE 1", Description = "Backend engineering" };
        var app = new Domain.Entities.Application { UserId = userId, Job = job, JobId = job.Id };
        var c1 = new Contact { UserId = userId, CompanyId = company.Id, Name = "Annamalai Eswaran A", Email = "annamalai.a@naf.example", CompanyName = "NAF" };
        var c2 = new Contact { UserId = userId, CompanyId = company.Id, Name = "Annamalai Eswaran A", Email = "annamalai.eswaran@naf.example", CompanyName = "NAF" };
        var account = new EmailAccount
        {
            UserId = userId,
            EmailAddress = "me@gmail.com",
            EncryptedAccessToken = "x",
            EncryptedRefreshToken = "y",
            Scopes = "https://www.googleapis.com/auth/gmail.send https://www.googleapis.com/auth/gmail.modify",
            IsActive = true
        };
        db.AddRange(company, job, app, c1, c2, account);
        await db.SaveChangesAsync();

        var bounceMessages = new List<GmailSyncedMessage>();
        var stubGmail = new StubGmailForBounceTest(bounceMessages);
        var encryption = new ReferFlow.Infrastructure.Services.TokenEncryptionService(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test"));
        var storage = new InMemoryFileStorageForTest();
        var broadcaster = new TestHelpers.FakeBroadcaster();
        var notifications = new NotificationService(db, broadcaster);
        var emailSvc = new EmailService(db, stubGmail, encryption, storage, notifications);

        // Send both pattern candidates under same ProbeGroupId -> creates only 1 FollowUp
        await emailSvc.SendOutreachEmailAsync(userId, new SendEmailRequest(
            account.Id, app.Id, c1.Id, "Referral inquiry", "Hi Annamalai", ProbeGroupId: "probe-naf-1"));
        await emailSvc.SendOutreachEmailAsync(userId, new SendEmailRequest(
            account.Id, app.Id, c2.Id, "Referral inquiry", "Hi Annamalai", ProbeGroupId: "probe-naf-1"));

        var followUps = await db.FollowUps.Where(f => f.ApplicationId == app.Id).ToListAsync();
        var singleFu = Assert.Single(followUps);
        Assert.Equal(c1.Id, singleFu.ContactId);

        // First candidate (c1: annamalai.a@naf.example) bounces while c2 survives
        bounceMessages.Add(new GmailSyncedMessage(
            "msg-bounce-probe-1",
            "thr-dsn-probe-1",
            "<dsn1@googlemail.com>",
            null,
            EmailDirection.Incoming,
            "mailer-daemon@googlemail.com",
            "Mail Delivery Subsystem",
            "me@gmail.com",
            "Me",
            "Delivery Status Notification (Failure)",
            "Address not found\n550 5.1.1 The email account annamalai.a@naf.example does not exist.",
            null,
            DateTime.UtcNow,
            Array.Empty<GmailSyncedAttachment>()));

        var syncSvc = new EmailSynchronizationService(
            db, stubGmail, new EmailThreadMatchingService(db), notifications,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<EmailSynchronizationService>.Instance);
        await syncSvc.SyncAccountAsync(account.Id);

        // Bounce DSN was trashed in Gmail AND follow-up transferred cleanly to surviving candidate c2
        Assert.Contains("msg-bounce-probe-1", stubGmail.TrashedMessageIds);
        var refreshedFu = await db.FollowUps.FindAsync(singleFu.Id);
        Assert.Equal(FollowUpStatus.Pending, refreshedFu!.Status);
        Assert.Equal(c2.Id, refreshedFu.ContactId);

        // Matched, Failed, and All tabs all stay free of the suppressed probe bounce while c2 is alive
        var failedWhileAlive = await emailSvc.GetThreadsAsync(userId, null, null, null, null, bouncedOnly: true);
        Assert.Empty(failedWhileAlive.Items);
        var matchedWhileAlive = await emailSvc.GetThreadsAsync(userId, unmatchedOnly: false, null, null, null);
        Assert.Single(matchedWhileAlive.Items);
        Assert.Equal(c2.Id, matchedWhileAlive.Items[0].ContactId);

        // If surviving c2 ALSO bounces later, its bounce is trashed, follow-up cancels, and 1 failure surfaces in Failed
        bounceMessages.Clear();
        bounceMessages.Add(new GmailSyncedMessage(
            "msg-bounce-probe-2",
            "thr-dsn-probe-2",
            "<dsn2@googlemail.com>",
            null,
            EmailDirection.Incoming,
            "mailer-daemon@googlemail.com",
            "Mail Delivery Subsystem",
            "me@gmail.com",
            "Me",
            "Delivery Status Notification (Failure)",
            "Message blocked\n550 5.4.1 Recipient address rejected for annamalai.eswaran@naf.example",
            null,
            DateTime.UtcNow.AddSeconds(5),
            Array.Empty<GmailSyncedAttachment>()));

        await syncSvc.SyncAccountAsync(account.Id);
        Assert.Contains("msg-bounce-probe-2", stubGmail.TrashedMessageIds);
        var cancelledFu = await db.FollowUps.FindAsync(singleFu.Id);
        Assert.Equal(FollowUpStatus.Cancelled, cancelledFu!.Status);
        var failedAfterAll = await emailSvc.GetThreadsAsync(userId, null, null, null, null, bouncedOnly: true);
        var finalFail = Assert.Single(failedAfterAll.Items);
        Assert.Equal(c2.Id, finalFail.ContactId);
    }
}
