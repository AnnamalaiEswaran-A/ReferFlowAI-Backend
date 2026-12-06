using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Application.Services;

namespace ReferFlow.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/contacts")]
public class ContactsController : ControllerBase
{
    private readonly IContactService _contacts;
    private readonly IContactDiscoveryService _discovery;
    private readonly IApplicationDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly INotificationBroadcaster _broadcaster;

    public ContactsController(
        IContactService contacts,
        IContactDiscoveryService discovery,
        IApplicationDbContext db,
        ICurrentUserService currentUser,
        INotificationBroadcaster broadcaster)
    {
        _contacts = contacts;
        _discovery = discovery;
        _db = db;
        _currentUser = currentUser;
        _broadcaster = broadcaster;
    }

    [HttpGet]
    public async Task<ActionResult<PagedResult<ContactDto>>> GetContacts([FromQuery] ContactFilterQuery query, CancellationToken ct)
        => Ok(await _contacts.GetContactsAsync(_currentUser.UserId, query, ct));

    [HttpPost]
    public async Task<ActionResult<ContactDto>> CreateContact(
        [FromBody] CreateContactRequest request,
        [FromServices] IValidator<CreateContactRequest> validator,
        CancellationToken ct)
    {
        await validator.ValidateAndThrowAsync(request, ct);
        return Ok(await _contacts.CreateContactAsync(_currentUser.UserId, request, ct));
    }

    [HttpPut("{id:guid}")]
    public async Task<ActionResult<ContactDto>> UpdateContact(Guid id, [FromBody] UpdateContactRequest request, CancellationToken ct)
        => Ok(await _contacts.UpdateContactAsync(_currentUser.UserId, id, request, ct));

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> DeleteContact(Guid id, CancellationToken ct)
    {
        await _contacts.DeleteContactAsync(_currentUser.UserId, id, ct);
        return NoContent();
    }

    [HttpPost("discover")]
    public async Task<ActionResult<DiscoverContactsResponse>> DiscoverContacts([FromBody] DiscoverContactsRequest request, CancellationToken ct)
        => Ok(await _discovery.DiscoverCompanyContactsAsync(_currentUser.UserId, request, ct));

    [HttpPost("resolve-email")]
    public async Task<ActionResult<DiscoveredContactDto>> ResolveEmail([FromBody] ResolveEmailFromNameRequest request, CancellationToken ct)
        => Ok(await _discovery.ResolveEmailFromNameAsync(request, ct));

    [HttpPost("import-captured")]
    public async Task<ActionResult<DiscoverContactsResponse>> ImportCaptured([FromBody] ImportCapturedContactsRequest request, CancellationToken ct)
    {
        var result = await _discovery.ProcessCapturedContactsAsync(_currentUser.UserId, request, ct);
        await _broadcaster.SendCapturedContactsToUserAsync(_currentUser.UserId, result, ct);
        return Ok(result);
    }

    [HttpPost("retry-failed")]
    public async Task<ActionResult<DiscoverContactsResponse>> RetryFailed([FromBody] RetryFailedContactsRequest request, CancellationToken ct)
        => Ok(await _discovery.RetryFailedContactsAsync(_currentUser.UserId, request, ct));

    [HttpPost("import-domain")]
    public async Task<ActionResult<ResolveDomainResponse>> ImportDomain([FromBody] ResolveDomainFromWebsiteRequest request, CancellationToken ct)
    {
        var result = await _discovery.ResolveDomainFromWebsiteAsync(_currentUser.UserId, request, ct);
        await _broadcaster.SendCapturedDomainToUserAsync(_currentUser.UserId, result, ct);
        return Ok(result);
    }

    [HttpPost("ensure-linked")]
    public async Task<ActionResult<List<ContactDto>>> EnsureContactsLinked([FromBody] EnsureContactsLinkedRequest request, CancellationToken ct)
    {
        var userId = _currentUser.UserId;
        var saved = new List<ContactDto>();

        foreach (var item in request.Contacts)
        {
            var emailLower = item.Email.Trim().ToLowerInvariant();
            var existing = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(
                _db.Contacts, c => c.UserId == userId && !c.IsDeleted && c.Email.ToLower() == emailLower, ct);

            ContactDto dto;
            if (existing is not null)
            {
                dto = new ContactDto(existing.Id, existing.Name, existing.Email, existing.CompanyName,
                    existing.Designation, existing.LinkedInUrl, existing.ContactSource,
                    existing.RelationshipType, existing.Notes, 0, existing.CreatedAt);
            }
            else
            {
                dto = await _contacts.CreateContactAsync(userId, new CreateContactRequest(
                    item.Name, item.Email, item.CompanyName, item.Designation,
                    item.LinkedInUrl, item.ContactSource, item.RelationshipType), ct);
            }

            if (request.ApplicationId.HasValue)
            {
                var linked = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AnyAsync(
                    _db.ApplicationContacts, ac => ac.ApplicationId == request.ApplicationId.Value && ac.ContactId == dto.Id, ct);
                if (!linked)
                {
                    await _contacts.AttachToApplicationAsync(userId, request.ApplicationId.Value,
                        new AttachContactToApplicationRequest(dto.Id), ct);
                }
            }
            saved.Add(dto);
        }

        return Ok(saved);
    }
}
