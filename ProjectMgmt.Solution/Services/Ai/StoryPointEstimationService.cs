using DeliveryIntelligence.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Planning.Application.Estimation;
using Planning.Domain.Estimation;
using Planning.Infrastructure;
using ProjectMgmt.Solution.Dtos.Ai;

namespace ProjectMgmt.Solution.Services.Ai;

public interface IStoryPointEstimationService
{
    Task<IReadOnlyList<StoryPointHistoryItem>> LoadHistoryAsync(Guid projectId, CancellationToken ct = default);
    Task<IReadOnlyList<StoryPointEstimate>> EstimateAsync(Guid projectId, IReadOnlyList<StoryPointQuery> queries, CancellationToken ct = default);
    /// <param name="keepTaskIds">Task đã có từ lượt trước (người dùng có thể đã chỉnh SP): giữ nguyên, không ước lượng lại.</param>
    Task ApplyToProposalAsync(AiSprintProposalDto proposal, Guid projectId, IReadOnlySet<string>? keepTaskIds = null, CancellationToken ct = default);
}

/// <summary>
/// Nạp task đã hoàn thành có Story Point của dự án (dữ liệu học) rồi gọi bộ ước lượng lai LightGBM → Weighted KNN → LLM.
/// </summary>
public sealed class StoryPointEstimationService(
    DeliveryIntelligenceDbContext deliveryDb,
    PlanningDbContext planningDb,
    IHybridStoryPointEstimator estimator) : IStoryPointEstimationService
{
    // shortcut: chỉ lấy 2000 task gần nhất và train lại mỗi lần gọi; 2.000 task mất ~2,4s; dự án lớn hơn thì cache mô hình theo dự án.
    private const int MaxHistory = 2000;

    public async Task<IReadOnlyList<StoryPointHistoryItem>> LoadHistoryAsync(Guid projectId, CancellationToken ct = default)
    {
        var doneStatusIds = await planningDb.WorkflowStatuses.AsNoTracking()
            .Where(s => s.ProjectId == projectId && (s.IsDone || s.Category == "Done"))
            .Select(s => s.Id)
            .ToListAsync(ct);
        if (doneStatusIds.Count == 0) return [];

        var types = await planningDb.IssueTypes.AsNoTracking()
            .Where(t => t.ProjectId == projectId)
            .ToDictionaryAsync(t => t.Id, t => new { t.Name, t.IsSubtask }, ct);
        var projectKey = await planningDb.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => p.ProjectKey)
            .FirstOrDefaultAsync(ct);

        var issues = await deliveryDb.Issues.AsNoTracking()
            .Where(i => i.ProjectId == projectId && !i.IsDeleted && doneStatusIds.Contains(i.StatusId)
                && i.StoryPoints > 0 && i.StoryPoints <= 21)
            .OrderByDescending(i => i.ResolvedAt ?? i.UpdatedAt ?? i.CreatedAt)
            .Take(MaxHistory)
            .Select(i => new { i.Id, i.IssueNumber, i.Title, i.Description, i.IssueTypeId, i.StoryPoints })
            .ToListAsync(ct);

        // Epic và việc con có thang điểm khác task chính nên không dùng làm dữ liệu học.
        issues = issues.Where(i => types.TryGetValue(i.IssueTypeId, out var t) && !t.IsSubtask && !IsEpicOrSubtask(t.Name)).ToList();
        var ids = issues.Select(i => i.Id).ToList();

        var acCounts = await deliveryDb.AcceptanceCriteria.AsNoTracking()
            .Where(a => ids.Contains(a.IssueId))
            .GroupBy(a => a.IssueId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var subtaskCounts = await deliveryDb.Issues.AsNoTracking()
            .Where(i => i.ParentId != null && ids.Contains(i.ParentId.Value) && !i.IsDeleted)
            .GroupBy(i => i.ParentId!.Value)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);

        return issues.Select(i => new StoryPointHistoryItem(
                i.Id.ToString(),
                projectKey == null ? null : $"{projectKey}-{i.IssueNumber}",
                i.Title,
                i.Description,
                types[i.IssueTypeId].Name,
                acCounts.GetValueOrDefault(i.Id),
                subtaskCounts.GetValueOrDefault(i.Id),
                (double)i.StoryPoints!.Value))
            .ToList();
    }

    public async Task<IReadOnlyList<StoryPointEstimate>> EstimateAsync(
        Guid projectId,
        IReadOnlyList<StoryPointQuery> queries,
        CancellationToken ct = default)
    {
        var history = await LoadHistoryAsync(projectId, ct);
        return estimator.EstimateBatch(queries, history);
    }

    public async Task ApplyToProposalAsync(AiSprintProposalDto proposal, Guid projectId, IReadOnlySet<string>? keepTaskIds = null, CancellationToken ct = default)
    {
        var targets = proposal.Tasks.Where(t => keepTaskIds?.Contains(t.Id) != true).ToList();
        if (targets.Count == 0) return;

        var queries = targets.Select(t => new StoryPointQuery(
                t.Id,
                t.Title,
                t.Description,
                t.Type,
                t.AcceptanceCriteria.Count,
                t.Subtasks.Count,
                t.StoryPoints > 0 ? (double)t.StoryPoints : null))
            .ToList();
        var byId = (await EstimateAsync(projectId, queries, ct)).ToDictionary(e => e.TaskId, StringComparer.Ordinal);

        foreach (var task in targets)
        {
            if (!byId.TryGetValue(task.Id, out var estimate)) continue;
            task.StoryPoints = estimate.StoryPoints;
            task.StoryPointMethod = estimate.Method;
            task.StoryPointReason = estimate.Reason;
        }

        proposal.TotalStoryPoints = proposal.Tasks.Sum(t => t.StoryPoints);
    }

    private static bool IsEpicOrSubtask(string? typeName)
    {
        var name = (typeName ?? string.Empty).Replace("-", string.Empty).Replace(" ", string.Empty);
        return name.Equals("Epic", StringComparison.OrdinalIgnoreCase) || name.Contains("Subtask", StringComparison.OrdinalIgnoreCase);
    }
}
