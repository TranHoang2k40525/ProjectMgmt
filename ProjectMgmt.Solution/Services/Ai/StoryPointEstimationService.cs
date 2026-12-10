using DeliveryIntelligence.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Planning.Application.Estimation;
using Planning.Domain.Estimation;
using Planning.Infrastructure;
using ProjectMgmt.Solution.Dtos.Ai;

namespace ProjectMgmt.Solution.Services.Ai;

public interface IStoryPointEstimationService
{
    /// <param name="subtasks">true: lịch sử việc con (thang điểm riêng); false: task chính (bỏ Epic và việc con).</param>
    Task<IReadOnlyList<StoryPointHistoryItem>> LoadHistoryAsync(Guid projectId, bool subtasks = false, CancellationToken ct = default);
    Task<IReadOnlyList<StoryPointEstimate>> EstimateAsync(Guid projectId, IReadOnlyList<StoryPointQuery> queries, bool subtasks = false, CancellationToken ct = default);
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
    // shortcut: train lại mỗi lần gọi trên 1.000 task gần nhất (KnnPrior O(N²): 2.000 task Jira thật mất ~4,9s); cần nhiều hơn thì cache mô hình theo dự án.
    private const int MaxHistory = 1000;

    public async Task<IReadOnlyList<StoryPointHistoryItem>> LoadHistoryAsync(Guid projectId, bool subtasks = false, CancellationToken ct = default)
    {
        var doneStatusIds = await planningDb.WorkflowStatuses.AsNoTracking()
            .Where(s => s.ProjectId == projectId && (s.IsDone || s.Category == "Done"))
            .Select(s => s.Id)
            .ToListAsync(ct);
        if (doneStatusIds.Count == 0) return [];

        // Epic và việc con có thang điểm khác task chính nên học riêng; Epic không bao giờ dùng.
        var types = (await planningDb.IssueTypes.AsNoTracking()
                .Where(t => t.ProjectId == projectId)
                .Select(t => new { t.Id, t.Name, t.IsSubtask })
                .ToListAsync(ct))
            .Where(t => !IsEpic(t.Name) && (t.IsSubtask || IsSubtaskName(t.Name)) == subtasks)
            .ToDictionary(t => t.Id, t => t.Name);
        if (types.Count == 0) return [];
        var typeIds = types.Keys.ToList();
        var projectKey = await planningDb.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => p.ProjectKey)
            .FirstOrDefaultAsync(ct);

        var issues = await deliveryDb.Issues.AsNoTracking()
            .Where(i => i.ProjectId == projectId && !i.IsDeleted && doneStatusIds.Contains(i.StatusId) && typeIds.Contains(i.IssueTypeId)
                && i.StoryPoints > 0 && i.StoryPoints <= 21)
            .OrderByDescending(i => i.ResolvedAt ?? i.UpdatedAt ?? i.CreatedAt)
            .Take(MaxHistory)
            .Select(i => new { i.Id, i.IssueNumber, i.Title, i.Description, i.IssueTypeId, i.StoryPoints })
            .ToListAsync(ct);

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
                types[i.IssueTypeId],
                acCounts.GetValueOrDefault(i.Id),
                subtaskCounts.GetValueOrDefault(i.Id),
                (double)i.StoryPoints!.Value))
            .ToList();
    }

    public async Task<IReadOnlyList<StoryPointEstimate>> EstimateAsync(
        Guid projectId,
        IReadOnlyList<StoryPointQuery> queries,
        bool subtasks = false,
        CancellationToken ct = default)
    {
        var history = await LoadHistoryAsync(projectId, subtasks, ct);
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
        var byId = (await EstimateAsync(projectId, queries, subtasks: false, ct)).ToDictionary(e => e.TaskId, StringComparer.Ordinal);

        foreach (var task in targets)
        {
            if (!byId.TryGetValue(task.Id, out var estimate)) continue;
            task.StoryPoints = estimate.StoryPoints;
            task.StoryPointMethod = estimate.Method;
            task.StoryPointReason = estimate.Reason;
        }

        // Việc con của task mới ước lượng theo lịch sử việc con (không lọc loại việc vì cả kho đã là việc con).
        var subtasks = targets.SelectMany(t => t.Subtasks).ToList();
        if (subtasks.Count > 0)
        {
            var subQueries = subtasks.Select(s => new StoryPointQuery(
                    s.Id, s.Title, s.Description, null, s.AcceptanceCriteria.Count, 0, s.StoryPoints > 0 ? s.StoryPoints : null))
                .ToList();
            var subById = (await EstimateAsync(projectId, subQueries, subtasks: true, ct)).ToDictionary(e => e.TaskId, StringComparer.Ordinal);
            foreach (var sub in subtasks)
            {
                if (!subById.TryGetValue(sub.Id, out var estimate)) continue;
                sub.StoryPoints = estimate.StoryPoints;
                sub.StoryPointMethod = estimate.Method;
                sub.StoryPointReason = estimate.Reason;
            }
        }

        proposal.TotalStoryPoints = proposal.Tasks.Sum(t => t.StoryPoints);
    }

    private static bool IsEpic(string name) => name.Trim().Equals("Epic", StringComparison.OrdinalIgnoreCase);

    private static bool IsSubtaskName(string name) =>
        name.Replace("-", string.Empty).Replace(" ", string.Empty).Contains("Subtask", StringComparison.OrdinalIgnoreCase);
}
