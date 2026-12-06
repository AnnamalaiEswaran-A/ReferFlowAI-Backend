using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ReferFlow.Api.Hubs;
using ReferFlow.Api.Middleware;
using ReferFlow.Api.Services;
using ReferFlow.Application;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Domain.Entities;
using ReferFlow.Domain.Enums;
using ReferFlow.Infrastructure;
using ReferFlow.Infrastructure.Persistence;
using Xunit;

namespace ReferFlow.IntegrationTests;

public class TestGmailIntegrationService : IGmailIntegrationService
{
    public string BuildAuthorizationUrl(Guid userId, string state) => "https://accounts.google.com/o/oauth2/v2/auth";
    public Task<GmailOAuthTokenResult> ExchangeCodeAsync(string code, string redirectUri, CancellationToken ct = default) =>
        Task.FromResult(new GmailOAuthTokenResult("usera@gmail.com", "User Alpha", "test-access", "test-refresh", DateTime.UtcNow.AddHours(1), "gmail.send gmail.readonly"));
    public Task<GmailOAuthTokenResult> RefreshAccessTokenAsync(string refreshToken, CancellationToken ct = default) =>
        Task.FromResult(new GmailOAuthTokenResult("usera@gmail.com", "User Alpha", "test-access-2", refreshToken, DateTime.UtcNow.AddHours(1), "gmail.send gmail.readonly"));
    public Task<GmailSendResult> SendEmailAsync(EmailAccount account, GmailSendRequest request, CancellationToken ct = default)
    {
        var msgId = $"msg-{Guid.NewGuid():N}";
        var thrId = request.ProviderThreadId ?? $"thr-{Guid.NewGuid():N}";
        return Task.FromResult(new GmailSendResult(msgId, thrId, $"<{msgId}@mail.gmail.com>", DateTime.UtcNow));
    }
    public Task<GmailSyncBatchResult> SyncMessagesAsync(EmailAccount account, CancellationToken ct = default) =>
        Task.FromResult(new GmailSyncBatchResult(Array.Empty<GmailSyncedMessage>(), account.LastHistoryId));
    public Task<GmailWatchResult?> RegisterWatchAsync(EmailAccount account, CancellationToken ct = default) =>
        Task.FromResult<GmailWatchResult?>(null);
    public Task<byte[]?> DownloadAttachmentAsync(EmailAccount account, string messageId, string attachmentId, CancellationToken ct = default) =>
        Task.FromResult<byte[]?>(null);
    public Task<bool> TrashMessageAsync(EmailAccount account, string providerMessageId, CancellationToken ct = default) =>
        Task.FromResult(true);
}

public class ReferFlowApiIntegrationTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task InitializeAsync()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"referflow_int_{Guid.NewGuid():N}.db");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing"
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Provider"] = "Sqlite",
            ["ConnectionStrings:DefaultConnection"] = $"Data Source={_dbPath}",
            ["Jwt:SecretKey"] = "Integration_Test_Secret_Key_Must_Be_At_Least_32_Chars!",
            ["SeedData:Enabled"] = "false"
        });

        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentUserService, CurrentUserService>();
        builder.Services.AddScoped<INotificationBroadcaster, SignalRNotificationBroadcaster>();
        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration);
        builder.Services.AddSingleton<IGmailIntegrationService, TestGmailIntegrationService>();
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(ReferFlow.Api.Controllers.AuthController).Assembly)
            .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddSignalR();

        _app = builder.Build();
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReferFlowDbContext>();
            await db.Database.EnsureCreatedAsync();
        }
        _app.UseMiddleware<GlobalExceptionMiddleware>();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapControllers();
        _app.MapHub<NotificationHub>("/hubs/notifications");

        await _app.StartAsync();
        var server = _app.Services.GetRequiredService<IServer>();
        var address = server.Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _client = new HttpClient { BaseAddress = new Uri(address) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        if (File.Exists(_dbPath))
        {
            try { File.Delete(_dbPath); } catch { /* ignore file lock */ }
        }
    }

    [Fact]
    public async Task Full_EndToEnd_Outreach_Workflow_And_User_Isolation()
    {
        // 1. Register User A and User B
        var regA = await _client.PostAsJsonAsync("/api/auth/register", new RegisterRequest("usera@example.com", "StrongPass1!", "User Alpha"));
        regA.EnsureSuccessStatusCode();
        var authA = (await regA.Content.ReadFromJsonAsync<AuthResponse>(JsonOpts))!;

        var regB = await _client.PostAsJsonAsync("/api/auth/register", new RegisterRequest("userb@example.com", "StrongPass1!", "User Beta"));
        regB.EnsureSuccessStatusCode();
        var authB = (await regB.Content.ReadFromJsonAsync<AuthResponse>(JsonOpts))!;

        var clientA = new HttpClient { BaseAddress = _client.BaseAddress };
        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authA.AccessToken);

        var clientB = new HttpClient { BaseAddress = _client.BaseAddress };
        clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authB.AccessToken);

        // 2. User A creates a job (which auto-creates an application)
        var jobResp = await clientA.PostAsJsonAsync("/api/jobs", new CreateJobRequest(
            "Stripe", "Senior Backend Engineer", "STR-777", "Greenhouse",
            "https://stripe.com/jobs/777", null, "Build distributed ledger APIs.",
            new List<string> { "C#", "PostgreSQL" }, null, null));
        Assert.Equal(HttpStatusCode.Created, jobResp.StatusCode);
        var job = (await jobResp.Content.ReadFromJsonAsync<JobDto>(JsonOpts))!;

        // 3. Get User A's auto-created application
        var appsResp = await clientA.GetFromJsonAsync<PagedResult<ApplicationDto>>("/api/applications", JsonOpts);
        Assert.NotNull(appsResp);
        var app = Assert.Single(appsResp!.Items);

        // 4. User A creates a referral contact & links to application
        var contactResp = await clientA.PostAsJsonAsync("/api/contacts", new CreateContactRequest(
            "Maya Chen", "maya@stripe.example.com", "Stripe", "Staff Engineer", null, "LinkedIn", ContactRelationshipType.Employee));
        contactResp.EnsureSuccessStatusCode();
        var contact = (await contactResp.Content.ReadFromJsonAsync<ContactDto>(JsonOpts))!;

        var attachResp = await clientA.PostAsJsonAsync($"/api/applications/{app.Id}/contacts", new AttachContactToApplicationRequest(contact.Id));
        attachResp.EnsureSuccessStatusCode();

        // 5. Connect Gmail account via OAuth code & generate AI email
        var acctResp = await clientA.PostAsJsonAsync("/api/email/accounts/connect", new ConnectEmailAccountRequest("test-oauth-code", "http://localhost:5173/settings?gmail_callback=1"));
        acctResp.EnsureSuccessStatusCode();
        var account = (await acctResp.Content.ReadFromJsonAsync<EmailAccountDto>(JsonOpts))!;

        var aiResp = await clientA.PostAsJsonAsync("/api/ai/generate-email", new GenerateEmailRequest(
            app.Id, job.Id, contact.Id, null, EmailType.ReferralRequest, EmailTone.Professional));
        aiResp.EnsureSuccessStatusCode();
        var generated = (await aiResp.Content.ReadFromJsonAsync<GenerateEmailResponse>(JsonOpts))!;
        Assert.False(string.IsNullOrWhiteSpace(generated.Subject));
        Assert.False(string.IsNullOrWhiteSpace(generated.Body));

        // 6. Send email explicitly & verify thread + follow-up + dashboard stats
        var sendResp = await clientA.PostAsJsonAsync("/api/email/send", new SendEmailRequest(
            account.Id, app.Id, contact.Id, generated.Subject, generated.Body));
        sendResp.EnsureSuccessStatusCode();
        var threadDetail = (await sendResp.Content.ReadFromJsonAsync<EmailThreadDetailDto>(JsonOpts))!;
        Assert.False(string.IsNullOrWhiteSpace(threadDetail.Summary.ProviderThreadId));
        Assert.Single(threadDetail.Messages);

        // Duplicate initial outreach to same contact for same application is blocked (409 Conflict)
        var dupSendResp = await clientA.PostAsJsonAsync("/api/email/send", new SendEmailRequest(
            account.Id, app.Id, contact.Id, "Duplicate", "Should fail"));
        Assert.Equal(HttpStatusCode.Conflict, dupSendResp.StatusCode);

        // Dashboard metrics reflect actual records
        var dash = await clientA.GetFromJsonAsync<DashboardSummaryDto>("/api/analytics/dashboard", JsonOpts);
        Assert.NotNull(dash);
        Assert.Equal(1, dash!.TotalTrackedJobs);
        Assert.Equal(1, dash.TotalApplications);
        Assert.Equal(1, dash.ReferralEmailsSent);

        // 7. Strict Cross-User Isolation: User B cannot access User A's job, application, or thread
        var bJobResp = await clientB.GetAsync($"/api/jobs/{job.Id}");
        Assert.Equal(HttpStatusCode.NotFound, bJobResp.StatusCode);

        var bAppResp = await clientB.GetAsync($"/api/applications/{app.Id}");
        Assert.Equal(HttpStatusCode.NotFound, bAppResp.StatusCode);

        var bThreadResp = await clientB.GetAsync($"/api/email/threads/{threadDetail.Summary.Id}");
        Assert.Equal(HttpStatusCode.NotFound, bThreadResp.StatusCode);
    }
}
