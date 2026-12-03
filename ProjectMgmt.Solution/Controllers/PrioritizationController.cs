using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ProjectMgmt.IdentityAccess.Contracts;
using ProjectMgmt.Solution.Dtos.Ai;
using ProjectMgmt.Solution.Security;
using ProjectMgmt.Solution.Services.Ai;

namespace ProjectMgmt.Solution.Controllers;

[ApiController]
[Authorize]
[Route("api/projects/{projectId:guid}/prioritization")]
public sealed class PrioritizationController(
    IProjectPrioritizationService prioritizationService,
    ProjectAccess access,
    ICurrentUserContext currentUser) : ControllerBase
{
    private ObjectResult Denied() => StatusCode(
        StatusCodes.Status403Forbidden,
        new { code = "PROJECT_PERMISSION_DENIED", message = "Bạn không có quyền thực hiện thao tác xếp hạng ưu tiên trên dự án này." });

    [HttpGet("config")]
    public async Task<IActionResult> GetConfig(Guid projectId, CancellationToken ct)
    {
        if (!await access.AllowsAsync(projectId)) return Denied();
        var config = await prioritizationService.GetBwmConfigAsync(projectId, ct);
        return Ok(config);
    }

    [HttpPost("bwm-preview")]
    public async Task<IActionResult> PreviewBwm(Guid projectId, [FromBody] BwmConfigDto request)
    {
        if (!await access.AllowsAsync(projectId)) return Denied();
        try
        {
            return Ok(prioritizationService.PreviewBwmConfig(projectId, request));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { code = "INVALID_BWM_INPUT", message = ex.Message });
        }
    }

    [HttpPut("config")]
    public async Task<IActionResult> SaveConfig(Guid projectId, [FromBody] BwmConfigDto request, CancellationToken ct)
    {
        var canManage = await access.AllowsAsync(projectId, "backlog.rank")
            || await access.AllowsAsync(projectId, "project.settings.manage")
            || await access.AllowsAsync(projectId, "sprint.create");
        if (!canManage) return Denied();

        var userId = currentUser.UserId ?? Guid.Empty;
        try
        {
            var saved = await prioritizationService.SaveBwmConfigAsync(projectId, userId, request, ct);
            return Ok(saved);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { code = "INVALID_BWM_INPUT", message = ex.Message });
        }
    }

    [HttpGet("tasks")]
    public async Task<IActionResult> GetTasks(
        Guid projectId,
        [FromQuery] Guid? sprintId,
        [FromQuery] bool backlogOnly = false,
        CancellationToken ct = default)
    {
        if (!await access.AllowsAsync(projectId)) return Denied();
        var items = await prioritizationService.GetProjectTasksForPrioritizationAsync(projectId, sprintId, backlogOnly, ct);
        return Ok(items);
    }

    [HttpPost("rank")]
    public async Task<IActionResult> RankTasks(Guid projectId, [FromBody] RankTasksRequestDto request, CancellationToken ct)
    {
        if (!await access.AllowsAsync(projectId)) return Denied();
        try
        {
            var result = await prioritizationService.RankTasksAsync(projectId, request, ct);
            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { code = "INVALID_RANK_INPUT", message = ex.Message });
        }
    }

    [HttpPost("apply")]
    public async Task<IActionResult> ApplyRanking(Guid projectId, [FromBody] ApplyPrioritizationRequestDto request, CancellationToken ct)
    {
        var canApply = await access.AllowsAsync(projectId, "backlog.rank")
            && await access.AllowsAsync(projectId, "issue.update");
        if (!canApply) return Denied();

        var userId = currentUser.UserId ?? Guid.Empty;
        var result = await prioritizationService.ApplyRankingAsync(projectId, userId, request, ct);
        return Ok(result);
    }
}
