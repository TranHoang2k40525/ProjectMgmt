using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Planning.Infrastructure;
using ProjectMgmt.Core.Security;
using ProjectMgmt.IdentityAccess.Contracts;
using ProjectMgmt.Solution.Dtos.Ai;
using ProjectMgmt.Solution.Security;
using ProjectMgmt.Solution.Services.Ai;

namespace ProjectMgmt.Solution.Controllers;

[ApiController]
[Authorize]
[Route("api/projects/{projectId:guid}/allocation")]
public sealed class SprintAllocationController(
    ISprintAllocationService allocationService,
    PlanningDbContext planningDb,
    ProjectAccess access,
    ICurrentUserContext currentUser) : ControllerBase
{
    private ObjectResult Denied() => StatusCode(
        StatusCodes.Status403Forbidden,
        new { code = "PROJECT_PERMISSION_DENIED", message = "Bạn không có quyền điều phối nhân sự trên dự án này." });

    [HttpGet("tasks")]
    public async Task<IActionResult> GetTasks(
        Guid projectId,
        [FromQuery] Guid? sprintId,
        [FromQuery] bool backlogOnly = false,
        [FromQuery] bool unassignedOnly = false,
        CancellationToken ct = default)
    {
        if (!await access.AllowsAsync(projectId)) return Denied();
        var items = await allocationService.GetTasksForAllocationAsync(projectId, sprintId, backlogOnly, unassignedOnly, ct);
        return Ok(items);
    }

    [HttpGet("members")]
    public async Task<IActionResult> GetMembers(
        Guid projectId,
        [FromQuery] Guid? sprintId,
        CancellationToken ct = default)
    {
        if (!await access.AllowsAsync(projectId)) return Denied();
        var members = await allocationService.GetMemberSnapshotsAsync(projectId, sprintId, ct);
        return Ok(members);
    }

    [HttpPost("solve")]
    public async Task<IActionResult> Solve(
        Guid projectId,
        [FromBody] SolveAllocationRequestDto request,
        CancellationToken ct = default)
    {
        if (!await access.AllowsAsync(projectId)) return Denied();
        var userId = currentUser.UserId ?? Guid.Empty;
        if (userId == Guid.Empty) return Unauthorized();

        var project = await planningDb.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId && !p.IsDeleted, ct);
        if (project == null)
        {
            return NotFound(new { code = "PROJECT_NOT_FOUND", message = "Dự án không tồn tại." });
        }

        if (request.UseLlmContextScoring && !request.IsHandCalcDemo)
        {
            var canUseAi = await access.AllowsAsync(projectId, "issue.assign")
                || await access.AllowsAsync(projectId, "sprint.create")
                || await access.AllowsAsync(projectId, "issue.update")
                || project.LeadUserId == userId;
            if (!canUseAi) return Denied();
        }

        var scope = ProjectScopeContext.Create(project.OrgId, projectId, userId);
        try
        {
            var result = await allocationService.SolveAllocationAsync(projectId, scope, request, ct);
            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { code = "INVALID_ALLOCATION_INPUT", message = ex.Message });
        }
    }

    [HttpPost("apply")]
    public async Task<IActionResult> Apply(
        Guid projectId,
        [FromBody] ApplyAllocationRequestDto request,
        CancellationToken ct = default)
    {
        var canApply = await access.AllowsAsync(projectId, "issue.assign")
            && await access.AllowsAsync(projectId, "issue.update");
        if (!canApply) return Denied();

        var userId = currentUser.UserId ?? Guid.Empty;
        if (userId == Guid.Empty) return Unauthorized();

        var project = await planningDb.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId && !p.IsDeleted, ct);
        if (project == null)
        {
            return NotFound(new { code = "PROJECT_NOT_FOUND", message = "Dự án không tồn tại." });
        }

        var scope = ProjectScopeContext.Create(project.OrgId, projectId, userId);
        var result = await allocationService.ApplyAllocationAsync(projectId, scope, request, ct);
        if (!result.Success)
        {
            return result.ErrorCode == "PLAN_ALREADY_PROCESSED"
                ? Conflict(result)
                : BadRequest(result);
        }

        return Ok(result);
    }
}

