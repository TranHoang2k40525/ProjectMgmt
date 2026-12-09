using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Planning.Domain.Estimation;
using ProjectMgmt.Solution.Security;
using ProjectMgmt.Solution.Services.Ai;

namespace ProjectMgmt.Solution.Controllers;

/// <summary>Bài toán Ước lượng Story Point (LightGBM → Weighted KNN → LLM). Chỉ đọc, không ghi DB.</summary>
[ApiController]
[Authorize]
[Route("api/projects/{projectId:guid}/estimation")]
public sealed class StoryPointEstimationController(
    IStoryPointEstimationService estimationService,
    ProjectAccess access) : ControllerBase
{
    private const int MaxTasksPerRequest = 100;

    private ObjectResult Denied() => StatusCode(
        StatusCodes.Status403Forbidden,
        new { code = "PROJECT_PERMISSION_DENIED", message = "Bạn không có quyền ước lượng Story Point trên dự án này." });

    /// <summary>Số task lịch sử của dự án và tầng sẽ được dùng.</summary>
    [HttpGet("status")]
    public async Task<IActionResult> GetStatus(Guid projectId, CancellationToken ct)
    {
        if (!await access.AllowsAsync(projectId)) return Denied();
        var history = await estimationService.LoadHistoryAsync(projectId, ct);
        var options = new StoryPointEstimationOptions();
        var tier = history.Count >= options.MinHistoryForLightGbm ? StoryPointMethods.LightGbm
            : history.Count >= options.MinHistoryForKnn ? StoryPointMethods.WeightedKnn
            : StoryPointMethods.LlmFallback;
        return Ok(new { historyCount = history.Count, defaultTier = tier, options });
    }

    /// <summary>Ước lượng cho danh sách task, trả kèm láng giềng, ŷ trước khi làm tròn và lý do để đối chiếu giải tay.</summary>
    [HttpPost("story-points")]
    public async Task<IActionResult> Estimate(Guid projectId, [FromBody] List<StoryPointQuery> tasks, CancellationToken ct)
    {
        if (!await access.AllowsAsync(projectId)) return Denied();
        if (tasks is not { Count: > 0 } || tasks.Count > MaxTasksPerRequest || tasks.Any(t => string.IsNullOrWhiteSpace(t.TaskId) || string.IsNullOrWhiteSpace(t.Title)))
        {
            return BadRequest(new { code = "INVALID_ESTIMATION_INPUT", message = $"Cần 1–{MaxTasksPerRequest} task, mỗi task có taskId và title." });
        }

        return Ok(await estimationService.EstimateAsync(projectId, tasks, ct));
    }
}
