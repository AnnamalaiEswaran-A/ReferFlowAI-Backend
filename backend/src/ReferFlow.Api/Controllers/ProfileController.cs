using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Application.Services;

namespace ReferFlow.Api.Controllers;

[ApiController]
[Authorize]
[Route("api")]
public class ProfileController : ControllerBase
{
    private readonly IProfileService _profiles;
    private readonly IResumeService _resumes;
    private readonly ICurrentUserService _currentUser;

    public ProfileController(IProfileService profiles, IResumeService resumes, ICurrentUserService currentUser)
    {
        _profiles = profiles;
        _resumes = resumes;
        _currentUser = currentUser;
    }

    [HttpGet("profile")]
    public async Task<ActionResult<UserProfileDto>> GetProfile(CancellationToken ct)
        => Ok(await _profiles.GetProfileAsync(_currentUser.UserId, ct));

    [HttpPut("profile")]
    public async Task<ActionResult<UserProfileDto>> UpsertProfile(
        [FromBody] UpsertUserProfileRequest request,
        [FromServices] IValidator<UpsertUserProfileRequest> validator,
        CancellationToken ct)
    {
        await validator.ValidateAndThrowAsync(request, ct);
        return Ok(await _profiles.UpsertProfileAsync(_currentUser.UserId, request, ct));
    }

    [HttpGet("resumes")]
    public async Task<ActionResult<List<ResumeDto>>> GetResumes(CancellationToken ct)
        => Ok(await _resumes.GetResumesAsync(_currentUser.UserId, ct));

    [HttpPost("resumes")]
    [RequestSizeLimit(12 * 1024 * 1024)]
    public async Task<ActionResult<ResumeDto>> UploadResume(
        [FromForm] IFormFile file,
        [FromForm] string? title,
        [FromForm] Guid? resumeId,
        [FromForm] bool setAsDefault = false,
        CancellationToken ct = default)
    {
        if (file is null || file.Length == 0)
            return BadRequest(new ApiErrorResponse("EMPTY_FILE", "Please select a resume file to upload."));

        await using var stream = file.OpenReadStream();
        var result = await _resumes.UploadResumeAsync(
            _currentUser.UserId,
            title ?? Path.GetFileNameWithoutExtension(file.FileName),
            resumeId,
            file.FileName,
            file.ContentType,
            stream,
            file.Length,
            setAsDefault,
            ct);

        return Ok(result);
    }

    [HttpPut("resumes/versions/{versionId:guid}")]
    public async Task<ActionResult<ResumeVersionDto>> UpdateResumeVersion(
        Guid versionId,
        [FromBody] UpdateResumeVersionDetailsRequest request,
        CancellationToken ct)
        => Ok(await _resumes.UpdateResumeVersionDetailsAsync(_currentUser.UserId, versionId, request, ct));

    [HttpPost("resumes/{id:guid}/default")]
    public async Task<IActionResult> SetDefault(Guid id, CancellationToken ct)
    {
        await _resumes.SetDefaultResumeAsync(_currentUser.UserId, id, ct);
        return NoContent();
    }

    [HttpDelete("resumes/{id:guid}")]
    public async Task<IActionResult> DeleteResume(Guid id, CancellationToken ct)
    {
        await _resumes.DeleteResumeAsync(_currentUser.UserId, id, ct);
        return NoContent();
    }

    [HttpGet("resumes/versions/{versionId:guid}/download")]
    public async Task<IActionResult> Download(Guid versionId, CancellationToken ct)
    {
        var (stream, fileName, contentType) = await _resumes.DownloadResumeVersionAsync(_currentUser.UserId, versionId, ct);
        return File(stream, contentType, fileName);
    }

    [HttpPost("resumes/versions/{versionId:guid}/extract-profile")]
    public async Task<ActionResult<ParsedProfileSuggestion>> ExtractProfile(Guid versionId, CancellationToken ct)
        => Ok(await _resumes.ExtractProfileFromVersionAsync(_currentUser.UserId, versionId, ct));

    [HttpPost("resumes/temporary")]
    public async Task<ActionResult<TemporaryResumeDto>> CreateTemporaryResume([FromBody] CreateTemporaryResumeRequest request, CancellationToken ct)
        => Ok(await _resumes.CreateTemporaryResumeAsync(_currentUser.UserId, request, ct));
}
