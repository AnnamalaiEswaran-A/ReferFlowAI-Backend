using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Application.Services;

namespace ReferFlow.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/applications")]
public class ApplicationsController : ControllerBase
{
    private readonly IApplicationService _apps;
    private readonly IContactService _contacts;
    private readonly ICurrentUserService _currentUser;

    public ApplicationsController(IApplicationService apps, IContactService contacts, ICurrentUserService currentUser)
    {
        _apps = apps;
        _contacts = contacts;
        _currentUser = currentUser;
    }

    [HttpGet]
    public async Task<ActionResult<PagedResult<ApplicationDto>>> GetApplications([FromQuery] ApplicationFilterQuery query, CancellationToken ct)
        => Ok(await _apps.GetApplicationsAsync(_currentUser.UserId, query, ct));

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<ApplicationDetailDto>> GetDetail(Guid id, CancellationToken ct)
        => Ok(await _apps.GetApplicationDetailAsync(_currentUser.UserId, id, ct));

    [HttpPost]
    public async Task<ActionResult<ApplicationDto>> CreateApplication([FromBody] CreateApplicationRequest request, CancellationToken ct)
    {
        var created = await _apps.CreateApplicationAsync(_currentUser.UserId, request, ct);
        return CreatedAtAction(nameof(GetDetail), new { id = created.Id }, created);
    }

    [HttpPut("{id:guid}/status")]
    public async Task<ActionResult<ApplicationDto>> UpdateStatus(Guid id, [FromBody] UpdateApplicationStatusRequest request, CancellationToken ct)
        => Ok(await _apps.UpdateStatusAsync(_currentUser.UserId, id, request, ct));

    [HttpGet("{id:guid}/timeline")]
    public async Task<ActionResult<List<ApplicationStatusHistoryDto>>> GetTimeline(Guid id, CancellationToken ct)
        => Ok(await _apps.GetTimelineAsync(_currentUser.UserId, id, ct));

    [HttpPost("{id:guid}/contacts")]
    public async Task<ActionResult<ApplicationContactDto>> AttachContact(Guid id, [FromBody] AttachContactToApplicationRequest request, CancellationToken ct)
        => Ok(await _contacts.AttachToApplicationAsync(_currentUser.UserId, id, request, ct));

    [HttpPut("{id:guid}/contacts/{contactId:guid}")]
    public async Task<ActionResult<ApplicationContactDto>> UpdateContactStatus(
        Guid id, Guid contactId, [FromBody] UpdateApplicationContactStatusRequest request, CancellationToken ct)
        => Ok(await _contacts.UpdateApplicationContactStatusAsync(_currentUser.UserId, id, contactId, request, ct));

    [HttpPost("notes")]
    public async Task<ActionResult<NoteDto>> AddNote(
        [FromBody] CreateNoteRequest request,
        [FromServices] IValidator<CreateNoteRequest> validator,
        CancellationToken ct)
    {
        await validator.ValidateAndThrowAsync(request, ct);
        return Ok(await _apps.AddNoteAsync(_currentUser.UserId, request, ct));
    }
}
