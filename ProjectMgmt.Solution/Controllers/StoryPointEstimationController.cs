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
        var history = await estimationService.LoadHistoryAsync(projectId, subtasks: false, ct);
        var subtaskHistory = await estimationService.LoadHistoryAsync(projectId, subtasks: true, ct);
        var options = new StoryPointEstimationOptions();
        var tier = history.Count >= options.MinHistoryForLightGbm ? StoryPointMethods.LightGbm
            : history.Count >= options.MinHistoryForKnn ? StoryPointMethods.WeightedKnn
            : StoryPointMethods.LlmFallback;
        return Ok(new { historyCount = history.Count, subtaskHistoryCount = subtaskHistory.Count, defaultTier = tier, options });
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

        return Ok(await estimationService.EstimateAsync(projectId, tasks, subtasks: false, ct));
    }

    /// <summary>
    /// Chạy thuật toán trên bộ lịch sử tự nhập (không đọc DB) để đối chiếu với bài giải tay.
    /// </summary>
    [HttpPost("sandbox")]
    public async Task<IActionResult> Sandbox(Guid projectId, [FromBody] StoryPointSandboxRequest request, [FromServices] Planning.Application.Estimation.IHybridStoryPointEstimator estimator)
    {
        if (!await access.AllowsAsync(projectId)) return Denied();
        if (request.Tasks is not { Count: > 0 } || request.Tasks.Count > MaxTasksPerRequest
            || request.History is null || request.History.Count > MaxSandboxHistory
            || request.Options is { K: < 1 } or { MinHistoryForKnn: < 0 } or { MinHistoryForLightGbm: < 0 })
        {
            return BadRequest(new { code = "INVALID_ESTIMATION_INPUT", message = $"Cần 1–{MaxTasksPerRequest} task, tối đa {MaxSandboxHistory} task lịch sử, K ≥ 1." });
        }

        return Ok(estimator.EstimateBatch(request.Tasks, request.History, request.Options));
    }

    private const int MaxSandboxHistory = 500;
}

public sealed record StoryPointSandboxRequest(
    List<StoryPointHistoryItem> History,
    List<StoryPointQuery> Tasks,
    StoryPointEstimationOptions? Options);
