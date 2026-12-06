using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Application.Services;
using ReferFlow.Domain.Enums;

namespace ReferFlow.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/followups")]
public class FollowUpsController : ControllerBase
{
    private readonly IFollowUpService _followUps;
    private readonly ICurrentUserService _currentUser;

    public FollowUpsController(IFollowUpService followUps, ICurrentUserService currentUser)
    {
        _followUps = followUps;
        _currentUser = currentUser;
    }

    [HttpGet]
    public async Task<ActionResult<List<FollowUpDto>>> GetFollowUps(
        [FromQuery] FollowUpStatus? status = null,
        [FromQuery] bool overdueOnly = false,
        CancellationToken ct = default)
        => Ok(await _followUps.GetFollowUpsAsync(_currentUser.UserId, status, overdueOnly, ct));

    [HttpPost]
    public async Task<ActionResult<FollowUpDto>> CreateFollowUp(
        [FromBody] CreateFollowUpRequest request,
        [FromServices] IValidator<CreateFollowUpRequest> validator,
        CancellationToken ct)
    {
        await validator.ValidateAndThrowAsync(request, ct);
        return Ok(await _followUps.CreateFollowUpAsync(_currentUser.UserId, request, ct));
    }

    [HttpPut("{id:guid}")]
    public async Task<ActionResult<FollowUpDto>> UpdateFollowUp(Guid id, [FromBody] UpdateFollowUpRequest request, CancellationToken ct)
        => Ok(await _followUps.UpdateFollowUpAsync(_currentUser.UserId, id, request, ct));

    [HttpPost("{id:guid}/snooze")]
    public async Task<ActionResult<FollowUpDto>> Snooze(Guid id, [FromBody] SnoozeFollowUpRequest request, CancellationToken ct)
        => Ok(await _followUps.SnoozeFollowUpAsync(_currentUser.UserId, id, request, ct));

    [HttpPost("{id:guid}/complete")]
    public async Task<ActionResult<FollowUpDto>> Complete(Guid id, CancellationToken ct)
        => Ok(await _followUps.CompleteFollowUpAsync(_currentUser.UserId, id, ct));
}
