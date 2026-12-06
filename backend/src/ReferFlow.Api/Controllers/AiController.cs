using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Application.Services;

namespace ReferFlow.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/ai")]
public class AiController : ControllerBase
{
    private readonly IAIEmailService _ai;
    private readonly ICurrentUserService _currentUser;

    public AiController(IAIEmailService ai, ICurrentUserService currentUser)
    {
        _ai = ai;
        _currentUser = currentUser;
    }

    [HttpPost("generate-email")]
    public async Task<ActionResult<GenerateEmailResponse>> GenerateEmail([FromBody] GenerateEmailRequest request, CancellationToken ct)
        => Ok(await _ai.GenerateEmailAsync(_currentUser.UserId, request, ct));

    [HttpPost("generate-reply")]
    public async Task<ActionResult<GenerateEmailResponse>> GenerateReply([FromBody] GenerateReplyRequest request, CancellationToken ct)
        => Ok(await _ai.GenerateReplyAsync(_currentUser.UserId, request, ct));

    [HttpPost("analyze-job")]
    public async Task<ActionResult<AnalyzeJobResponse>> AnalyzeJob([FromBody] AnalyzeJobRequest request, CancellationToken ct)
        => Ok(await _ai.AnalyzeJobAsync(_currentUser.UserId, request, ct));

    [HttpPost("tailor-resume")]
    public async Task<ActionResult<TailorResumeResponse>> TailorResume([FromBody] TailorResumeRequest request, CancellationToken ct)
        => Ok(await _ai.TailorResumeForJobAsync(_currentUser.UserId, request, ct));

    [HttpPost("drafts")]
    public async Task<IActionResult> SaveDraft([FromBody] SaveAiDraftRequest request, CancellationToken ct)
    {
        await _ai.SaveDraftAsync(_currentUser.UserId, request, ct);
        return NoContent();
    }

    [HttpGet("config")]
    public async Task<ActionResult<AiConfigDto>> GetConfig(CancellationToken ct)
        => Ok(await _ai.GetAiConfigAsync(_currentUser.UserId, ct));

    [HttpPut("config")]
    public async Task<ActionResult<AiConfigDto>> UpdateConfig([FromBody] UpdateAiConfigRequest request, CancellationToken ct)
        => Ok(await _ai.UpdateAiConfigAsync(_currentUser.UserId, request, ct));
}
