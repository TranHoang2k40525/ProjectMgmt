using System.Data;
using System.Text.Json;
using DeliveryIntelligence.Domain.Entities;
using DeliveryIntelligence.Infrastructure;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using Planning.Application.Prioritization;
using Planning.Domain.Prioritization;
using Planning.Infrastructure;
using ProjectMgmt.Solution.Dtos.Ai;

namespace ProjectMgmt.Solution.Services.Ai;

public interface IProjectPrioritizationService
{
    Task<BwmConfigResponseDto> GetBwmConfigAsync(Guid projectId, CancellationToken ct = default);
    Task<BwmWeightsResult> GetEffectiveBwmWeightsAsync(Guid projectId, CancellationToken ct = default);
    Task<BwmConfigResponseDto> SaveBwmConfigAsync(Guid projectId, Guid userId, BwmConfigDto request, CancellationToken ct = default);
    BwmConfigResponseDto PreviewBwmConfig(Guid projectId, BwmConfigDto request);
    Task<List<PrioritizationTaskItemInputDto>> GetProjectTasksForPrioritizationAsync(Guid projectId, Guid? sprintId, bool backlogOnly, CancellationToken ct = default);
    Task<RankTasksResponseDto> RankTasksAsync(Guid projectId, RankTasksRequestDto request, CancellationToken ct = default);
    Task<ApplyPrioritizationResponseDto> ApplyRankingAsync(Guid projectId, Guid actorUserId, ApplyPrioritizationRequestDto request, CancellationToken ct = default);
}

public sealed class ProjectPrioritizationService(
    DeliveryIntelligenceDbContext deliveryDb,
    PlanningDbContext planningDb,
    IBwmWeightSolver bwmSolver,
    ITopsisTaskRanker topsisRanker) : IProjectPrioritizationService
{
    private static volatile bool _schemaEnsured;
    private static readonly SemaphoreSlim SchemaLock = new(1, 1);

    private async Task EnsureSchemaAsync(CancellationToken ct)
    {
        if (_schemaEnsured) return;
        await SchemaLock.WaitAsync(ct);
        try
        {
            if (_schemaEnsured) return;
            await planningDb.Database.ExecuteSqlRawAsync(@"
CREATE TABLE IF NOT EXISTS `ProjectBwmConfig` (
  `ProjectId` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `BestCriterion` varchar(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `WorstCriterion` varchar(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `BestToOthersJson` text CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `OthersToWorstJson` text CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `UpdatedByUserId` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NULL,
  `UpdatedAtUtc` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6) ON UPDATE CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`ProjectId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;

CREATE TABLE IF NOT EXISTS `IssuePriorityCriteria` (
  `IssueId` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `ProjectId` char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci NOT NULL,
  `BusinessValue` decimal(6,2) NOT NULL DEFAULT 5.00,
  `TimeCriticality` decimal(6,2) NOT NULL DEFAULT 5.00,
  `RiskReduction` decimal(6,2) NOT NULL DEFAULT 3.00,
  `LastTopsisScore` decimal(8,6) NULL,
  `UpdatedAtUtc` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6) ON UPDATE CURRENT_TIMESTAMP(6),
  PRIMARY KEY (`IssueId`),
  KEY `IX_IssuePriorityCriteria_Project` (`ProjectId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;", ct);
            _schemaEnsured = true;
        }
        finally
        {
            SchemaLock.Release();
        }
    }

    public BwmConfigResponseDto PreviewBwmConfig(Guid projectId, BwmConfigDto request)
    {
        var domainReq = ToDomainBwmRequest(request);
        var solved = bwmSolver.Solve(domainReq);
        return BuildBwmResponse(projectId, isSavedCustom: false, domainReq, solved);
    }

    public async Task<BwmConfigResponseDto> GetBwmConfigAsync(Guid projectId, CancellationToken ct = default)
    {
        var (domainReq, isSaved) = await LoadBwmRequestAsync(projectId, ct);
        var solved = bwmSolver.Solve(domainReq);
        return BuildBwmResponse(projectId, isSaved, domainReq, solved);
    }

    public async Task<BwmWeightsResult> GetEffectiveBwmWeightsAsync(Guid projectId, CancellationToken ct = default)
    {
        var (domainReq, _) = await LoadBwmRequestAsync(projectId, ct);
        return bwmSolver.Solve(domainReq);
    }

    public async Task<BwmConfigResponseDto> SaveBwmConfigAsync(
        Guid projectId,
        Guid userId,
        BwmConfigDto request,
        CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);
        var domainReq = ToDomainBwmRequest(request);
        var solved = bwmSolver.Solve(domainReq);

        var conn = planningDb.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
INSERT INTO `ProjectBwmConfig` (`ProjectId`, `BestCriterion`, `WorstCriterion`, `BestToOthersJson`, `OthersToWorstJson`, `UpdatedByUserId`, `UpdatedAtUtc`)
VALUES (@projectId, @best, @worst, @b2o, @o2w, @userId, UTC_TIMESTAMP(6))
ON DUPLICATE KEY UPDATE
  `BestCriterion` = VALUES(`BestCriterion`),
  `WorstCriterion` = VALUES(`WorstCriterion`),
  `BestToOthersJson` = VALUES(`BestToOthersJson`),
  `OthersToWorstJson` = VALUES(`OthersToWorstJson`),
  `UpdatedByUserId` = VALUES(`UpdatedByUserId`),
  `UpdatedAtUtc` = UTC_TIMESTAMP(6);";
        AddParam(cmd, "@projectId", projectId.ToString());
        AddParam(cmd, "@best", domainReq.BestCriterion);
        AddParam(cmd, "@worst", domainReq.WorstCriterion);
        AddParam(cmd, "@b2o", JsonSerializer.Serialize(domainReq.BestToOthers));
        AddParam(cmd, "@o2w", JsonSerializer.Serialize(domainReq.OthersToWorst));
        AddParam(cmd, "@userId", userId.ToString());
        await cmd.ExecuteNonQueryAsync(ct);

        return BuildBwmResponse(projectId, isSavedCustom: true, domainReq, solved);
    }

    public async Task<List<PrioritizationTaskItemInputDto>> GetProjectTasksForPrioritizationAsync(
        Guid projectId,
        Guid? sprintId,
        bool backlogOnly,
        CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);
        var activeConfig = await ProjectActiveConfigResolver.ResolveAsync(planningDb, deliveryDb, projectId, ct);

        var query = deliveryDb.Issues.AsNoTracking()
            .Where(i => i.ProjectId == projectId && !i.IsDeleted && i.ParentId == null);

        if (sprintId.HasValue)
        {
            query = query.Where(i => i.SprintId == sprintId.Value);
        }
        else if (backlogOnly)
        {
            query = query.Where(i => i.SprintId == null);
        }

        var issues = await query
            .Where(i => !activeConfig.DoneStatusIds.Contains(i.StatusId))
            .OrderBy(i => i.RankOrder)
            .ThenBy(i => i.IssueNumber)
            .Take(200)
            .ToListAsync(ct);

        if (issues.Count == 0) return [];

        var statusById = activeConfig.Statuses.ToDictionary(s => s.Id, s => s.Name);
        var prioById = activeConfig.Priorities.ToDictionary(p => p.Id);
        var savedCriteria = await LoadSavedIssueCriteriaAsync(projectId, ct);

        var list = new List<PrioritizationTaskItemInputDto>(issues.Count);
        foreach (var issue in issues)
        {
            var prio = issue.PriorityId.HasValue && prioById.TryGetValue(issue.PriorityId.Value, out var pInfo) ? pInfo : null;
            string issueKey = $"{activeConfig.ProjectKey}-{issue.IssueNumber}";
            bool hasSaved = savedCriteria.TryGetValue(issue.Id, out var saved);

            double defaultBv = prio?.Level switch { 1 => 13, 2 => 8, 3 => 5, 4 => 3, _ => 5 };
            double defaultTc = issue.DueDate.HasValue && issue.DueDate.Value <= DateOnly.FromDateTime(DateTime.UtcNow.AddDays(5))
                ? 8
                : prio?.Level switch { 1 => 13, 2 => 8, _ => 3 };
            double defaultRr = issue.IsBlocked ? 8 : (prio?.Level == 1 ? 8 : 3);
            double sp = (double)(issue.StoryPoints ?? 3m);
            if (sp <= 0) sp = 3;

            list.Add(new PrioritizationTaskItemInputDto
            {
                TaskId = issue.Id.ToString(),
                IssueKey = issueKey,
                Title = issue.Title,
                BusinessValue = hasSaved ? saved.BusinessValue : defaultBv,
                TimeCriticality = hasSaved ? saved.TimeCriticality : defaultTc,
                RiskReduction = hasSaved ? saved.RiskReduction : defaultRr,
                StoryPoints = sp,
                CurrentPriority = prio?.Name ?? activeConfig.GetDefaultPriorityName(),
                StatusName = statusById.TryGetValue(issue.StatusId, out var sName) ? sName : activeConfig.InitialStatusName,
                SprintId = issue.SprintId
            });
        }

        return list;
    }

    public async Task<RankTasksResponseDto> RankTasksAsync(
        Guid projectId,
        RankTasksRequestDto request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await EnsureSchemaAsync(ct);

        var activeConfig = await ProjectActiveConfigResolver.ResolveAsync(planningDb, deliveryDb, projectId, ct);
        BwmCriteriaWeightsRequest bwmRequest;
        bool isCustomBwm;

        if (request.BwmOverride != null)
        {
            bwmRequest = ToDomainBwmRequest(request.BwmOverride);
            isCustomBwm = true;
        }
        else
        {
            (bwmRequest, isCustomBwm) = await LoadBwmRequestAsync(projectId, ct);
        }

        var bwmResult = bwmSolver.Solve(bwmRequest);
        var inputTasks = request.Tasks is { Count: > 0 }
            ? request.Tasks
            : await GetProjectTasksForPrioritizationAsync(projectId, request.SprintId, request.IncludeBacklogOnly, ct);

        var topsisInputs = inputTasks
            .Select(t => new TopsisTaskInput(
                TaskId: t.TaskId,
                IssueKey: t.IssueKey,
                Title: t.Title,
                BusinessValue: t.BusinessValue,
                TimeCriticality: t.TimeCriticality,
                RiskReduction: t.RiskReduction,
                StoryPoints: t.StoryPoints,
                CurrentPriority: t.CurrentPriority))
            .ToList();

        var topsisResult = topsisRanker.Rank(topsisInputs, bwmResult);

        if (request.PersistCriteria && inputTasks.Count > 0)
        {
            await SaveIssueCriteriaAsync(projectId, inputTasks, topsisResult.RankedTasks, ct);
        }

        var wsjfList = topsisRanker.ComputeWsjfBaseline(topsisInputs, bwmResult.Weights)
            .ToDictionary(x => x.TaskId, x => (x.WsjfScore, x.Rank), StringComparer.OrdinalIgnoreCase);

        var currentPrioMap = inputTasks.ToDictionary(t => t.TaskId, t => t.CurrentPriority, StringComparer.OrdinalIgnoreCase);
        var rankedDtos = topsisResult.RankedTasks.Select(rt =>
        {
            var resolvedPrio = activeConfig.Priorities.Count > 0
                ? activeConfig.ResolvePriorityName(rt.MappedPriorityLabel)
                : rt.MappedPriorityLabel;

            wsjfList.TryGetValue(rt.TaskId, out var wsjfInfo);
            currentPrioMap.TryGetValue(rt.TaskId, out var curPrio);

            return new TopsisRankedTaskItemDto
            {
                TaskId = rt.TaskId,
                IssueKey = rt.IssueKey,
                Title = rt.Title,
                Rank = rt.Rank,
                TopsisScore = rt.TopsisScore,
                DistanceToIdealBest = rt.DistanceToIdealBest,
                DistanceToIdealWorst = rt.DistanceToIdealWorst,
                MappedPriorityLabel = resolvedPrio,
                CurrentPriority = curPrio,
                WsjfScore = wsjfInfo.WsjfScore,
                WsjfRank = wsjfInfo.Rank,
                Breakdown = rt.Breakdown.ToDictionary(
                    kv => kv.Key,
                    kv => new TopsisCriterionBreakdownDto
                    {
                        CriterionCode = kv.Value.CriterionCode,
                        RawValue = kv.Value.RawValue,
                        NormalizedR = kv.Value.NormalizedR,
                        Weight = kv.Value.Weight,
                        WeightedV = kv.Value.WeightedV,
                        IdealBestV = kv.Value.IdealBestV,
                        IdealWorstV = kv.Value.IdealWorstV
                    },
                    StringComparer.OrdinalIgnoreCase)
            };
        }).ToList();

        var stability = ComputeStabilityCheck(topsisInputs, bwmResult, topsisResult);

        return new RankTasksResponseDto
        {
            ProjectId = projectId,
            Bwm = BuildBwmResponse(projectId, isCustomBwm, bwmRequest, bwmResult),
            ColumnNorms = new Dictionary<string, double>(topsisResult.ColumnNorms, StringComparer.OrdinalIgnoreCase),
            IdealBest = new Dictionary<string, double>(topsisResult.IdealBest, StringComparer.OrdinalIgnoreCase),
            IdealWorst = new Dictionary<string, double>(topsisResult.IdealWorst, StringComparer.OrdinalIgnoreCase),
            RankedTasks = rankedDtos,
            StabilityCheck = stability,
            SolveDurationMs = topsisResult.SolveDurationMs
        };
    }

    public async Task<ApplyPrioritizationResponseDto> ApplyRankingAsync(
        Guid projectId,
        Guid actorUserId,
        ApplyPrioritizationRequestDto request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await EnsureSchemaAsync(ct);

        var activeConfig = await ProjectActiveConfigResolver.ResolveAsync(planningDb, deliveryDb, projectId, ct);
        var requestedIds = request.Items.Select(x => x.IssueId).Distinct().ToList();
        var issues = await deliveryDb.Issues
            .Where(i => i.ProjectId == projectId && !i.IsDeleted && requestedIds.Contains(i.Id))
            .ToDictionaryAsync(i => i.Id, ct);

        if (issues.Count == 0)
        {
            return new ApplyPrioritizationResponseDto { UpdatedCount = 0, Message = "Không tìm thấy công việc hợp lệ trong dự án." };
        }

        var orderedItems = request.Items
            .Where(i => issues.ContainsKey(i.IssueId))
            .OrderBy(i => i.Rank > 0 ? i.Rank : int.MaxValue)
            .ThenByDescending(i => i.TopsisScore)
            .ToList();

        var now = DateTime.UtcNow;
        var criteriaInputs = new List<PrioritizationTaskItemInputDto>(orderedItems.Count);
        var topsisMock = new List<TopsisRankedTaskResult>(orderedItems.Count);

        for (int idx = 0; idx < orderedItems.Count; idx++)
        {
            var item = orderedItems[idx];
            var issue = issues[item.IssueId];
            if (request.ReorderBacklogRank)
            {
                issue.RankOrder = (idx + 1) * 100m;
            }

            if (request.UpdatePriorityLabels)
            {
                var prioEntity = activeConfig.ResolvePriorityEntity(item.MappedPriorityLabel);
                if (prioEntity != null)
                {
                    issue.PriorityId = prioEntity.Id;
                }
            }

            issue.UpdatedAt = now;

            criteriaInputs.Add(new PrioritizationTaskItemInputDto
            {
                TaskId = item.IssueId.ToString(),
                Title = issue.Title,
                BusinessValue = item.BusinessValue,
                TimeCriticality = item.TimeCriticality,
                RiskReduction = item.RiskReduction,
                StoryPoints = item.StoryPoints
            });
            topsisMock.Add(new TopsisRankedTaskResult(
                TaskId: item.IssueId.ToString(),
                IssueKey: null,
                Title: issue.Title,
                Rank: idx + 1,
                TopsisScore: item.TopsisScore,
                DistanceToIdealBest: 0,
                DistanceToIdealWorst: 0,
                MappedPriorityLabel: item.MappedPriorityLabel,
                Breakdown: new Dictionary<string, TopsisCriterionBreakdown>()));
        }

        await deliveryDb.SaveChangesAsync(ct);
        await SaveIssueCriteriaAsync(projectId, criteriaInputs, topsisMock, ct);

        return new ApplyPrioritizationResponseDto
        {
            UpdatedCount = orderedItems.Count,
            Message = $"Đã cập nhật thứ hạng TOPSIS và mức độ ưu tiên cho {orderedItems.Count} công việc."
        };
    }

    private StabilityComparisonDto? ComputeStabilityCheck(
        IReadOnlyList<TopsisTaskInput> inputs,
        BwmWeightsResult weights,
        TopsisRankingResult originalTopsis)
    {
        if (inputs.Count < 2) return null;

        // Chọn task đứng thứ 2 (hoặc task đầu nếu có >=2) để thử nghiệm tăng StoryPoints lên 1 bậc Fibonacci
        string targetId = originalTopsis.RankedTasks.Count >= 2
            ? originalTopsis.RankedTasks[1].TaskId
            : originalTopsis.RankedTasks[0].TaskId;

        var target = inputs.First(t => t.TaskId.Equals(targetId, StringComparison.OrdinalIgnoreCase));
        double nextFib = NextFibonacci(target.StoryPoints);

        var perturbed = inputs.Select(t =>
            t.TaskId.Equals(targetId, StringComparison.OrdinalIgnoreCase)
                ? t with { StoryPoints = nextFib }
                : t).ToList();

        var perturbedTopsis = topsisRanker.Rank(perturbed, weights);
        double topsisTau = topsisRanker.ComputeKendallsTau(
            originalTopsis.RankedTasks.Select(x => x.TaskId).ToList(),
            perturbedTopsis.RankedTasks.Select(x => x.TaskId).ToList());

        var origWsjf = topsisRanker.ComputeWsjfBaseline(inputs, weights.Weights).Select(x => x.TaskId).ToList();
        var pertWsjf = topsisRanker.ComputeWsjfBaseline(perturbed, weights.Weights).Select(x => x.TaskId).ToList();
        double wsjfTau = topsisRanker.ComputeKendallsTau(origWsjf, pertWsjf);

        return new StabilityComparisonDto
        {
            PerturbedTaskId = target.TaskId,
            PerturbedTaskTitle = target.Title,
            OriginalStoryPoints = target.StoryPoints,
            PerturbedStoryPoints = nextFib,
            TopsisKendallsTau = topsisTau,
            WsjfKendallsTau = wsjfTau,
            SummaryVi = $"Khi nhiễu Story Point của \"{target.Title}\" ({target.StoryPoints} -> {nextFib} SP): TOPSIS đạt Kendall's tau = {topsisTau:F4}, WSJF đạt {wsjfTau:F4}."
        };
    }

    private static double NextFibonacci(double sp) => sp switch
    {
        <= 1 => 2,
        <= 2 => 3,
        <= 3 => 5,
        <= 5 => 8,
        <= 8 => 13,
        _ => 21
    };

    private async Task<(BwmCriteriaWeightsRequest Request, bool IsSavedCustom)> LoadBwmRequestAsync(Guid projectId, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct);
        var conn = planningDb.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT `BestCriterion`, `WorstCriterion`, `BestToOthersJson`, `OthersToWorstJson`
FROM `ProjectBwmConfig`
WHERE `ProjectId` = @projectId
LIMIT 1;";
        AddParam(cmd, "@projectId", projectId.ToString());

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            var best = reader.GetString(0);
            var worst = reader.GetString(1);
            var b2o = JsonSerializer.Deserialize<Dictionary<string, double>>(reader.GetString(2))
                ?? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var o2w = JsonSerializer.Deserialize<Dictionary<string, double>>(reader.GetString(3))
                ?? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

            return (new BwmCriteriaWeightsRequest(best, worst, b2o, o2w, DefaultScrumCriteria.All), true);
        }

        return (bwmSolver.GetDefaultSprintRequest(), false);
    }

    private async Task<Dictionary<Guid, (double BusinessValue, double TimeCriticality, double RiskReduction)>> LoadSavedIssueCriteriaAsync(
        Guid projectId,
        CancellationToken ct)
    {
        var map = new Dictionary<Guid, (double, double, double)>();
        var conn = planningDb.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT `IssueId`, `BusinessValue`, `TimeCriticality`, `RiskReduction`
FROM `IssuePriorityCriteria`
WHERE `ProjectId` = @projectId;";
        AddParam(cmd, "@projectId", projectId.ToString());

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (Guid.TryParse(reader.GetValue(0)?.ToString(), out var id))
            {
                map[id] = (
                    Convert.ToDouble(reader.GetValue(1)),
                    Convert.ToDouble(reader.GetValue(2)),
                    Convert.ToDouble(reader.GetValue(3)));
            }
        }
        return map;
    }

    private async Task SaveIssueCriteriaAsync(
        Guid projectId,
        IReadOnlyList<PrioritizationTaskItemInputDto> inputs,
        IReadOnlyList<TopsisRankedTaskResult> ranked,
        CancellationToken ct)
    {
        var scoreById = ranked.ToDictionary(r => r.TaskId, r => r.TopsisScore, StringComparer.OrdinalIgnoreCase);
        var conn = planningDb.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);

        foreach (var item in inputs)
        {
            if (!Guid.TryParse(item.TaskId, out var issueGuid)) continue;
            double? score = scoreById.TryGetValue(item.TaskId, out var s) ? s : null;

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
INSERT INTO `IssuePriorityCriteria` (`IssueId`, `ProjectId`, `BusinessValue`, `TimeCriticality`, `RiskReduction`, `LastTopsisScore`, `UpdatedAtUtc`)
VALUES (@issueId, @projectId, @bv, @tc, @rr, @score, UTC_TIMESTAMP(6))
ON DUPLICATE KEY UPDATE
  `BusinessValue` = VALUES(`BusinessValue`),
  `TimeCriticality` = VALUES(`TimeCriticality`),
  `RiskReduction` = VALUES(`RiskReduction`),
  `LastTopsisScore` = VALUES(`LastTopsisScore`),
  `UpdatedAtUtc` = UTC_TIMESTAMP(6);";
            AddParam(cmd, "@issueId", issueGuid.ToString());
            AddParam(cmd, "@projectId", projectId.ToString());
            AddParam(cmd, "@bv", Math.Round((decimal)item.BusinessValue, 2));
            AddParam(cmd, "@tc", Math.Round((decimal)item.TimeCriticality, 2));
            AddParam(cmd, "@rr", Math.Round((decimal)item.RiskReduction, 2));
            AddParam(cmd, "@score", score.HasValue ? Math.Round((decimal)score.Value, 6) : DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    private static BwmCriteriaWeightsRequest ToDomainBwmRequest(BwmConfigDto dto) => new(
        BestCriterion: dto.BestCriterion,
        WorstCriterion: dto.WorstCriterion,
        BestToOthers: dto.BestToOthers ?? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
        OthersToWorst: dto.OthersToWorst ?? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
        Criteria: DefaultScrumCriteria.All);

    private static BwmConfigResponseDto BuildBwmResponse(
        Guid projectId,
        bool isSavedCustom,
        BwmCriteriaWeightsRequest req,
        BwmWeightsResult solved) => new()
        {
            ProjectId = projectId,
            IsSavedCustom = isSavedCustom,
            Input = new BwmConfigDto
            {
                BestCriterion = req.BestCriterion,
                WorstCriterion = req.WorstCriterion,
                BestToOthers = new Dictionary<string, double>(req.BestToOthers, StringComparer.OrdinalIgnoreCase),
                OthersToWorst = new Dictionary<string, double>(req.OthersToWorst, StringComparer.OrdinalIgnoreCase)
            },
            Weights = new Dictionary<string, double>(solved.Weights, StringComparer.OrdinalIgnoreCase),
            XiStar = solved.XiStar,
            InputConsistencyRatio = solved.InputConsistencyRatio,
            RatioConsistencyIndex = solved.RatioConsistencyIndex,
            IsConsistent = solved.IsConsistent,
            ConsistencyNoteVi = solved.ConsistencyNoteVi,
            SolveDurationMs = solved.SolveDurationMs,
            Criteria = DefaultScrumCriteria.All.Select(c => new CriterionDefinitionDto
            {
                Code = c.Code,
                NameVi = c.NameVi,
                Direction = c.Direction.ToString()
            }).ToList()
        };

    private static void AddParam(System.Data.Common.DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }
}
