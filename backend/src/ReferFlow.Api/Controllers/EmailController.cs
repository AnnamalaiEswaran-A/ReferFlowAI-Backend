using System.Text;
using System.Text.Json;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Application.Services;

namespace ReferFlow.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/email")]
public class EmailController : ControllerBase
{
    private readonly IEmailService _emails;
    private readonly IEmailSynchronizationService _sync;
    private readonly ICurrentUserService _currentUser;

    public EmailController(IEmailService emails, IEmailSynchronizationService sync, ICurrentUserService currentUser)
    {
        _emails = emails;
        _sync = sync;
        _currentUser = currentUser;
    }

    [HttpGet("accounts")]
    public async Task<ActionResult<List<EmailAccountDto>>> GetAccounts(CancellationToken ct)
        => Ok(await _emails.GetAccountsAsync(_currentUser.UserId, ct));

    [HttpGet("accounts/auth-url")]
    public async Task<ActionResult<ConnectEmailUrlResponse>> GetAuthUrl([FromQuery] string? redirectUri, CancellationToken ct)
        => Ok(await _emails.GetGmailAuthUrlAsync(_currentUser.UserId, redirectUri ?? string.Empty, ct));

    [HttpPost("accounts/connect")]
    public async Task<ActionResult<EmailAccountDto>> ConnectAccount([FromBody] ConnectEmailAccountRequest request, CancellationToken ct)
        => Ok(await _emails.ConnectGmailAccountAsync(_currentUser.UserId, request, ct));

    [HttpDelete("accounts/{id:guid}")]
    public async Task<IActionResult> DisconnectAccount(Guid id, CancellationToken ct)
    {
        await _emails.DisconnectAccountAsync(_currentUser.UserId, id, ct);
        return NoContent();
    }

    [HttpPost("send")]
    public async Task<ActionResult<EmailThreadDetailDto>> SendEmail(
        [FromBody] SendEmailRequest request,
        [FromServices] IValidator<SendEmailRequest> validator,
        CancellationToken ct)
    {
        await validator.ValidateAndThrowAsync(request, ct);
        return Ok(await _emails.SendOutreachEmailAsync(_currentUser.UserId, request, ct));
    }

    [HttpGet("threads")]
    public async Task<ActionResult<PagedResult<EmailThreadSummaryDto>>> GetThreads(
        [FromQuery] bool? unmatchedOnly,
        [FromQuery] bool? importantOnly,
        [FromQuery] bool? bouncedOnly,
        [FromQuery] Guid? applicationId,
        [FromQuery] string? search,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        CancellationToken ct = default)
        => Ok(await _emails.GetThreadsAsync(_currentUser.UserId, unmatchedOnly, importantOnly, applicationId, search, page, pageSize, ct, bouncedOnly));

    [HttpGet("threads/{id:guid}")]
    public async Task<ActionResult<EmailThreadDetailDto>> GetThread(Guid id, CancellationToken ct)
        => Ok(await _emails.GetThreadDetailAsync(_currentUser.UserId, id, ct));

    [HttpPost("threads/{id:guid}/reply")]
    public async Task<ActionResult<EmailThreadDetailDto>> Reply(
        Guid id,
        [FromBody] ReplyEmailThreadRequest request,
        [FromServices] IValidator<ReplyEmailThreadRequest> validator,
        CancellationToken ct)
    {
        await validator.ValidateAndThrowAsync(request, ct);
        return Ok(await _emails.ReplyToThreadAsync(_currentUser.UserId, id, request, ct));
    }

    [HttpPost("threads/{id:guid}/match")]
    public async Task<ActionResult<EmailThreadDetailDto>> MatchThread(Guid id, [FromBody] MatchEmailThreadRequest request, CancellationToken ct)
        => Ok(await _emails.MatchThreadToApplicationAsync(_currentUser.UserId, id, request, ct));

    [HttpPatch("threads/{id:guid}")]
    public async Task<ActionResult<EmailThreadDetailDto>> UpdateThread(Guid id, [FromBody] UpdateThreadNotesRequest request, CancellationToken ct)
        => Ok(await _emails.UpdateThreadMetadataAsync(_currentUser.UserId, id, request, ct));

    [HttpPost("sync")]
    public async Task<ActionResult<EmailSyncResultDto>> SyncNow(CancellationToken ct)
        => Ok(await _sync.SyncUserAccountsAsync(_currentUser.UserId, ct));

    [HttpPost("pubsub/webhook")]
    [AllowAnonymous]
    public async Task<IActionResult> PubSubWebhook(
        [FromBody] JsonElement payload,
        [FromServices] IApplicationDbContext db,
        [FromServices] IBackgroundJobScheduler scheduler,
        [FromServices] IConfiguration config,
        [FromQuery] string? token,
        CancellationToken ct)
    {
        var expectedToken = config["Gmail:PubSubWebhookToken"];
        if (!string.IsNullOrWhiteSpace(expectedToken) && token != expectedToken)
            return Unauthorized();

        if (payload.TryGetProperty("message", out var msgEl) &&
            msgEl.TryGetProperty("data", out var dataEl) &&
            dataEl.GetString() is { } b64)
        {
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("emailAddress", out var emailEl) &&
                emailEl.GetString() is { } emailAddress)
            {
                var accountIds = await db.EmailAccounts
                    .AsNoTracking()
                    .Where(a => a.IsActive && a.EmailAddress.ToLower() == emailAddress.ToLower())
                    .Select(a => a.Id)
                    .ToListAsync(ct);

                foreach (var id in accountIds)
                    scheduler.EnqueueEmailSync(id);
            }
        }

        return Accepted();
    }
}
