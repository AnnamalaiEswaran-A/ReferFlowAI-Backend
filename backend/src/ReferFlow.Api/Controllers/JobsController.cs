using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Application.Services;

namespace ReferFlow.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/jobs")]
public class JobsController : ControllerBase
{
    private readonly IJobService _jobs;
    private readonly ICurrentUserService _currentUser;

    public JobsController(IJobService jobs, ICurrentUserService currentUser)
    {
        _jobs = jobs;
        _currentUser = currentUser;
    }

    [HttpGet]
    public async Task<ActionResult<PagedResult<JobDto>>> GetJobs([FromQuery] JobFilterQuery query, CancellationToken ct)
        => Ok(await _jobs.GetJobsAsync(_currentUser.UserId, query, ct));

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<JobDto>> GetJob(Guid id, CancellationToken ct)
        => Ok(await _jobs.GetJobByIdAsync(_currentUser.UserId, id, ct));

    [HttpPost]
    public async Task<ActionResult<JobDto>> CreateJob(
        [FromBody] CreateJobRequest request,
        [FromServices] IValidator<CreateJobRequest> validator,
        CancellationToken ct)
    {
        await validator.ValidateAndThrowAsync(request, ct);
        var created = await _jobs.CreateJobAsync(_currentUser.UserId, request, ct);
        return CreatedAtAction(nameof(GetJob), new { id = created.Id }, created);
    }

    [HttpPut("{id:guid}")]
    public async Task<ActionResult<JobDto>> UpdateJob(
        Guid id,
        [FromBody] UpdateJobRequest request,
        [FromServices] IValidator<UpdateJobRequest> validator,
        CancellationToken ct)
    {
        await validator.ValidateAndThrowAsync(request, ct);
        return Ok(await _jobs.UpdateJobAsync(_currentUser.UserId, id, request, ct));
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> DeleteJob(Guid id, CancellationToken ct)
    {
        await _jobs.DeleteJobAsync(_currentUser.UserId, id, ct);
        return NoContent();
    }

    [HttpPost("import")]
    public async Task<ActionResult<ImportJobResponse>> ImportJob([FromBody] ImportJobRequest request, CancellationToken ct)
        => Ok(await _jobs.ImportJobAsync(_currentUser.UserId, request, ct));

    [HttpGet("discover")]
    public async Task<ActionResult<DiscoverJobsResponse>> DiscoverWebJobs(
        [FromQuery] string query = "",
        [FromQuery] string? location = null,
        [FromQuery] string? portal = null,
        [FromQuery] bool remoteOnly = false,
        [FromQuery] int limit = 40,
        CancellationToken ct = default)
        => Ok(await _jobs.DiscoverWebJobsAsync(_currentUser.UserId, new DiscoverJobsQuery(query, location, portal, remoteOnly, limit), ct));

    [HttpPost("google-query")]
    public async Task<ActionResult<BuildGoogleJobQueryResponse>> BuildGoogleQuery(
        [FromBody] BuildGoogleJobQueryRequest request,
        CancellationToken ct)
        => Ok(await _jobs.BuildGoogleJobQueryAsync(_currentUser.UserId, request.Query, ct, request.Portals));

    [HttpPost("import-captured")]
    public async Task<ActionResult<List<DiscoveredJobDto>>> ImportCapturedJobs(
        [FromBody] ImportCapturedJobsRequest request,
        [FromServices] INotificationBroadcaster broadcaster,
        CancellationToken ct)
    {
        var jobs = await _jobs.ImportCapturedJobsAsync(_currentUser.UserId, request, ct);
        await broadcaster.SendCapturedJobsToUserAsync(_currentUser.UserId, jobs, ct);
        return Ok(jobs);
    }
}
