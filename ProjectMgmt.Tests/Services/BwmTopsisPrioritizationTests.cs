namespace ProjectMgmt.Tests.Services;

using System.Text.Json;
using DeliveryIntelligence.Infrastructure;
using IdentityExperience.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Planning.Application.Estimation;
using Planning.Application.Prioritization;
using Planning.Domain.Entities;
using Planning.Domain.Estimation;
using Planning.Domain.Prioritization;
using Planning.Infrastructure;
using Planning.Infrastructure.Services;
using ProjectMgmt.Core.Ai;
using ProjectMgmt.Core.Security;
using ProjectMgmt.Core.Tracing;
using ProjectMgmt.Core.VectorSearch;
using ProjectMgmt.Solution.Dtos.Ai;
using ProjectMgmt.Solution.McpServers;
using ProjectMgmt.Solution.Services.Ai;
using Xunit;
using Issue = DeliveryIntelligence.Domain.Entities.Issue;

public class BwmTopsisPrioritizationTests
{
    private readonly IBwmWeightSolver _bwmSolver = new BwmWeightSolver();
    private readonly ITopsisTaskRanker _topsisRanker;

    public BwmTopsisPrioritizationTests()
    {
        _topsisRanker = new TopsisTaskRanker(_bwmSolver);
    }

    [Fact]
    public void BwmAndTopsis_HandCalculationGoldenBenchmark_MatchesWhiteboardExactValues()
    {
        // Bài giải tay chuẩn: B = BusinessValue, W = StoryPoints
        // A_B = (1, 2, 3, 6), A_W = (6, 4, 2, 1)
        var bwmRequest = _bwmSolver.GetDefaultSprintRequest();
        var weights = _bwmSolver.Solve(bwmRequest);

        Assert.Equal(0.0375, weights.XiStar, precision: 6);
        Assert.Equal(2.0 / 30.0, weights.InputConsistencyRatio, precision: 6);
        Assert.True(weights.IsConsistent);
        Assert.Equal(0.4875, weights.Weights[DefaultScrumCriteria.BusinessValue], precision: 6);
        Assert.Equal(0.2625, weights.Weights[DefaultScrumCriteria.TimeCriticality], precision: 6);
        Assert.Equal(0.1750, weights.Weights[DefaultScrumCriteria.RiskReduction], precision: 6);
        Assert.Equal(0.0750, weights.Weights[DefaultScrumCriteria.StoryPoints], precision: 6);
        Assert.Equal(1.0, weights.Weights.Values.Sum(), precision: 6);

        var tasks = new List<TopsisTaskInput>
        {
            new("T1", "PM-1", "Đăng nhập & JWT Rotation", 8, 8, 5, 3),
            new("T2", "PM-2", "Cổng thanh toán VNPay", 13, 5, 8, 8),
            new("T3", "PM-3", "Xuất báo cáo PDF/Excel", 5, 3, 2, 2),
            new("T4", "PM-4", "Refactor log hệ thống cũ", 3, 2, 3, 5)
        };

        var result = _topsisRanker.Rank(tasks, weights);

        Assert.Equal(4, result.RankedTasks.Count);
        Assert.Equal(Math.Sqrt(267), result.ColumnNorms[DefaultScrumCriteria.BusinessValue], precision: 4);
        Assert.Equal(Math.Sqrt(102), result.ColumnNorms[DefaultScrumCriteria.TimeCriticality], precision: 4);
        Assert.Equal(Math.Sqrt(102), result.ColumnNorms[DefaultScrumCriteria.RiskReduction], precision: 4);
        Assert.Equal(Math.Sqrt(102), result.ColumnNorms[DefaultScrumCriteria.StoryPoints], precision: 4);

        // Thứ hạng khớp tuyệt đối bài giải tay: T2 (#1) > T1 (#2) > T3 (#3) > T4 (#4)
        Assert.Equal("T2", result.RankedTasks[0].TaskId);
        Assert.Equal(1, result.RankedTasks[0].Rank);
        Assert.InRange(result.RankedTasks[0].TopsisScore, 0.7835, 0.7840);
        Assert.Equal("Highest", result.RankedTasks[0].MappedPriorityLabel);

        Assert.Equal("T1", result.RankedTasks[1].TaskId);
        Assert.Equal(2, result.RankedTasks[1].Rank);
        Assert.InRange(result.RankedTasks[1].TopsisScore, 0.5870, 0.5875);
        Assert.Equal("High", result.RankedTasks[1].MappedPriorityLabel);

        Assert.Equal("T3", result.RankedTasks[2].TaskId);
        Assert.Equal(3, result.RankedTasks[2].Rank);
        Assert.InRange(result.RankedTasks[2].TopsisScore, 0.2130, 0.2136);
        Assert.Equal("Low", result.RankedTasks[2].MappedPriorityLabel);

        Assert.Equal("T4", result.RankedTasks[3].TaskId);
        Assert.Equal(4, result.RankedTasks[3].Rank);
        Assert.InRange(result.RankedTasks[3].TopsisScore, 0.0748, 0.0752);
        Assert.Equal("Low", result.RankedTasks[3].MappedPriorityLabel);
    }

    [Fact]
    public void BwmSolver_FullyConsistentInputs_ReturnsZeroXiAndExactRationalWeights()
    {
        var req = new BwmCriteriaWeightsRequest(
            BestCriterion: DefaultScrumCriteria.BusinessValue,
            WorstCriterion: DefaultScrumCriteria.StoryPoints,
            BestToOthers: new Dictionary<string, double>
            {
                [DefaultScrumCriteria.BusinessValue] = 1,
                [DefaultScrumCriteria.TimeCriticality] = 2,
                [DefaultScrumCriteria.RiskReduction] = 4,
                [DefaultScrumCriteria.StoryPoints] = 8
            },
            OthersToWorst: new Dictionary<string, double>
            {
                [DefaultScrumCriteria.BusinessValue] = 8,
                [DefaultScrumCriteria.TimeCriticality] = 4,
                [DefaultScrumCriteria.RiskReduction] = 2,
                [DefaultScrumCriteria.StoryPoints] = 1
            });

        var result = _bwmSolver.Solve(req);

        Assert.Equal(0.0, result.XiStar, precision: 6);
        Assert.Equal(0.0, result.InputConsistencyRatio, precision: 6);
        Assert.True(result.IsConsistent);
        Assert.Equal(8.0 / 15.0, result.Weights[DefaultScrumCriteria.BusinessValue], precision: 6);
        Assert.Equal(4.0 / 15.0, result.Weights[DefaultScrumCriteria.TimeCriticality], precision: 6);
        Assert.Equal(2.0 / 15.0, result.Weights[DefaultScrumCriteria.RiskReduction], precision: 6);
        Assert.Equal(1.0 / 15.0, result.Weights[DefaultScrumCriteria.StoryPoints], precision: 6);
    }

    [Fact]
    public void BwmSolver_InconsistentComparisons_FlagsConsistencyFailure()
    {
        var req = new BwmCriteriaWeightsRequest(
            BestCriterion: DefaultScrumCriteria.BusinessValue,
            WorstCriterion: DefaultScrumCriteria.StoryPoints,
            BestToOthers: new Dictionary<string, double>
            {
                [DefaultScrumCriteria.BusinessValue] = 1,
                [DefaultScrumCriteria.TimeCriticality] = 8,
                [DefaultScrumCriteria.RiskReduction] = 8,
                [DefaultScrumCriteria.StoryPoints] = 9
            },
            OthersToWorst: new Dictionary<string, double>
            {
                [DefaultScrumCriteria.BusinessValue] = 9,
                [DefaultScrumCriteria.TimeCriticality] = 8,
                [DefaultScrumCriteria.RiskReduction] = 8,
                [DefaultScrumCriteria.StoryPoints] = 1
            });

        var result = _bwmSolver.Solve(req);

        Assert.True(result.InputConsistencyRatio > BwmWeightSolver.ConsistencyThreshold);
        Assert.False(result.IsConsistent);
        Assert.Equal(1.0, result.Weights.Values.Sum(), precision: 6);
    }

    [Fact]
    public void BwmSolver_EqualImportanceAllOne_ReturnsUniformWeights()
    {
        var req = new BwmCriteriaWeightsRequest(
            BestCriterion: DefaultScrumCriteria.BusinessValue,
            WorstCriterion: DefaultScrumCriteria.StoryPoints,
            BestToOthers: new Dictionary<string, double>
            {
                [DefaultScrumCriteria.BusinessValue] = 1,
                [DefaultScrumCriteria.TimeCriticality] = 1,
                [DefaultScrumCriteria.RiskReduction] = 1,
                [DefaultScrumCriteria.StoryPoints] = 1
            },
            OthersToWorst: new Dictionary<string, double>
            {
                [DefaultScrumCriteria.BusinessValue] = 1,
                [DefaultScrumCriteria.TimeCriticality] = 1,
                [DefaultScrumCriteria.RiskReduction] = 1,
                [DefaultScrumCriteria.StoryPoints] = 1
            });

        var result = _bwmSolver.Solve(req);

        Assert.Equal(0.0, result.XiStar, precision: 6);
        Assert.True(result.IsConsistent);
        Assert.All(result.Weights.Values, w => Assert.Equal(0.25, w, precision: 6));
    }

    [Fact]
    public void BwmSolver_SixCriteriaGeneralizedLp_SatisfiesAllMinimaxConstraints()
    {
        var criteria = new List<PrioritizationCriterionDefinition>
        {
            new("C1", "C1", CriterionDirection.Benefit),
            new("C2", "C2", CriterionDirection.Benefit),
            new("C3", "C3", CriterionDirection.Benefit),
            new("C4", "C4", CriterionDirection.Benefit),
            new("C5", "C5", CriterionDirection.Cost),
            new("C6", "C6", CriterionDirection.Cost)
        };

        var b2o = new Dictionary<string, double> { ["C1"] = 1, ["C2"] = 2, ["C3"] = 3, ["C4"] = 4, ["C5"] = 6, ["C6"] = 8 };
        var o2w = new Dictionary<string, double> { ["C1"] = 8, ["C2"] = 5, ["C3"] = 3, ["C4"] = 2, ["C5"] = 2, ["C6"] = 1 };

        var res = _bwmSolver.Solve(new BwmCriteriaWeightsRequest("C1", "C6", b2o, o2w, criteria));

        Assert.Equal(1.0, res.Weights.Values.Sum(), precision: 6);
        Assert.All(res.Weights.Values, w => Assert.True(w >= 0));
        double wBest = res.Weights["C1"];
        double wWorst = res.Weights["C6"];
        foreach (var c in criteria)
        {
            Assert.True(Math.Abs(wBest - b2o[c.Code] * res.Weights[c.Code]) <= res.XiStar + 1e-6);
            Assert.True(Math.Abs(res.Weights[c.Code] - o2w[c.Code] * wWorst) <= res.XiStar + 1e-6);
        }
    }

    [Fact]
    public void Topsis_StoryPointPerturbation_PreservesPerfectKendallsTauWhileWsjfReversesRank()
    {
        var weights = _bwmSolver.Solve(_bwmSolver.GetDefaultSprintRequest());

        var original = new List<TopsisTaskInput>
        {
            new("T1", "PM-1", "Đăng nhập & JWT Rotation", 8, 8, 5, 3),
            new("T2", "PM-2", "Cổng thanh toán VNPay", 13, 5, 8, 8),
            new("T3", "PM-3", "Xuất báo cáo PDF/Excel", 5, 3, 2, 2),
            new("T4", "PM-4", "Refactor log hệ thống cũ", 3, 2, 3, 5)
        };

        var perturbed = new List<TopsisTaskInput>
        {
            new("T1", "PM-1", "Đăng nhập & JWT Rotation", 8, 8, 5, 5), // SP 3 -> 5
            new("T2", "PM-2", "Cổng thanh toán VNPay", 13, 5, 8, 8),
            new("T3", "PM-3", "Xuất báo cáo PDF/Excel", 5, 3, 2, 2),
            new("T4", "PM-4", "Refactor log hệ thống cũ", 3, 2, 3, 5)
        };

        var topsisOrig = _topsisRanker.Rank(original, weights);
        var topsisPert = _topsisRanker.Rank(perturbed, weights);

        double topsisTau = _topsisRanker.ComputeKendallsTau(
            topsisOrig.RankedTasks.Select(t => t.TaskId).ToList(),
            topsisPert.RankedTasks.Select(t => t.TaskId).ToList());

        var wsjfOrig = _topsisRanker.ComputeWsjfBaseline(original, weights.Weights);
        var wsjfPert = _topsisRanker.ComputeWsjfBaseline(perturbed, weights.Weights);

        double wsjfTau = _topsisRanker.ComputeKendallsTau(
            wsjfOrig.Select(t => t.TaskId).ToList(),
            wsjfPert.Select(t => t.TaskId).ToList());

        Assert.Equal(1.0, topsisTau, precision: 6);
        Assert.True(wsjfTau < 1.0);
        Assert.Equal(2.0 / 3.0, wsjfTau, precision: 4);
    }

    [Fact]
    public void Topsis_EdgeCases_HandlesEmptySingleZeroColumnAndIdenticalTasksWithoutNaN()
    {
        var weights = _bwmSolver.Solve(_bwmSolver.GetDefaultSprintRequest());

        var emptyResult = _topsisRanker.Rank([], weights);
        Assert.Empty(emptyResult.RankedTasks);

        var singleResult = _topsisRanker.Rank(
            [new TopsisTaskInput("T1", "PM-1", "Task đơn lẻ", 5, 5, 3, 3)],
            weights);
        Assert.Single(singleResult.RankedTasks);
        Assert.Equal(1.0, singleResult.RankedTasks[0].TopsisScore, precision: 6);

        var identicalWithZeroCol = _topsisRanker.Rank(
            [
                new TopsisTaskInput("A", "PM-1", "Task A", 5, 0, 3, 3),
                new TopsisTaskInput("B", "PM-2", "Task B", 5, 0, 3, 3)
            ],
            weights);
        Assert.Equal(2, identicalWithZeroCol.RankedTasks.Count);
        Assert.All(identicalWithZeroCol.RankedTasks, item =>
        {
            Assert.False(double.IsNaN(item.TopsisScore));
            Assert.Equal(0.5, item.TopsisScore, precision: 6);
        });
    }

    [Fact]
    public void BwmSolver_InvalidInputs_ThrowsArgumentException()
    {
        var sameBestWorst = new BwmCriteriaWeightsRequest(
            BestCriterion: DefaultScrumCriteria.BusinessValue,
            WorstCriterion: DefaultScrumCriteria.BusinessValue,
            BestToOthers: new Dictionary<string, double>(),
            OthersToWorst: new Dictionary<string, double>());

        Assert.Throws<ArgumentException>(() => _bwmSolver.Solve(sameBestWorst));

        var outOfRange = new BwmCriteriaWeightsRequest(
            BestCriterion: DefaultScrumCriteria.BusinessValue,
            WorstCriterion: DefaultScrumCriteria.StoryPoints,
            BestToOthers: new Dictionary<string, double>
            {
                [DefaultScrumCriteria.BusinessValue] = 1,
                [DefaultScrumCriteria.TimeCriticality] = 12,
                [DefaultScrumCriteria.RiskReduction] = 3,
                [DefaultScrumCriteria.StoryPoints] = 6
            },
            OthersToWorst: new Dictionary<string, double>
            {
                [DefaultScrumCriteria.BusinessValue] = 6,
                [DefaultScrumCriteria.TimeCriticality] = 4,
                [DefaultScrumCriteria.RiskReduction] = 2,
                [DefaultScrumCriteria.StoryPoints] = 1
            });

        Assert.Throws<ArgumentException>(() => _bwmSolver.Solve(outOfRange));
    }

    [Fact]
    public async Task AiSprintDecompositionPipeline_ParsesRawCriteriaAndAppliesBwmTopsisRanking()
    {
        var suffix = Guid.NewGuid().ToString("N");
        await using var planningDb = new PipelinePlanningDbContext(
            new DbContextOptionsBuilder<PlanningDbContext>().UseInMemoryDatabase($"BwmPipe_P_{suffix}").Options);
        await using var deliveryDb = new PipelineDeliveryDbContext(
            new DbContextOptionsBuilder<DeliveryIntelligenceDbContext>().UseInMemoryDatabase($"BwmPipe_D_{suffix}").Options);
        await using var identityDb = new PipelineIdentityDbContext(
            new DbContextOptionsBuilder<IdentityExperienceDbContext>().UseInMemoryDatabase($"BwmPipe_I_{suffix}").Options);

        var orgId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var actorId = Guid.NewGuid();

        planningDb.Projects.Add(new Project { Id = projectId, OrgId = orgId, Name = "Dự án TOPSIS", ProjectKey = "PM", LeadUserId = actorId });
        planningDb.IssueTypes.Add(new IssueType { Id = Guid.NewGuid(), ProjectId = projectId, Name = "Task", OrderIndex = 1 });
        planningDb.WorkflowStatuses.Add(new WorkflowStatus { Id = Guid.NewGuid(), ProjectId = projectId, Name = "To Do", Category = "ToDo", IsInitial = true, OrderIndex = 1 });
        planningDb.Priorities.AddRange(
            new Priority { Id = Guid.NewGuid(), ProjectId = projectId, Name = "Highest", Level = 1, ColorHex = "#DC2626" },
            new Priority { Id = Guid.NewGuid(), ProjectId = projectId, Name = "High", Level = 2, ColorHex = "#F59E0B" },
            new Priority { Id = Guid.NewGuid(), ProjectId = projectId, Name = "Medium", Level = 3, ColorHex = "#3B82F6" },
            new Priority { Id = Guid.NewGuid(), ProjectId = projectId, Name = "Low", Level = 4, ColorHex = "#64748B" }
        );
        await planningDb.SaveChangesAsync();

        var aiClient = new StubAiClient(JsonSerializer.Serialize(new
        {
            assistantReply = "Đã phân rã 4 công việc kèm chỉ số đa tiêu chí BWM + TOPSIS.",
            recommendedTarget = "sprint",
            sprintGoal = "Hoàn thiện 4 hạng mục cốt lõi theo xếp hạng TOPSIS",
            tasks = new[]
            {
                new { id = "t1", title = "Đăng nhập & JWT Rotation", description = "Auth", type = "Task", priority = "Medium", storyPoints = 3, estimatedHours = 6, rawBusinessValue = 8, rawTimeCriticality = 8, rawRiskReduction = 5 },
                new { id = "t2", title = "Cổng thanh toán VNPay", description = "Payment", type = "Task", priority = "Medium", storyPoints = 8, estimatedHours = 16, rawBusinessValue = 13, rawTimeCriticality = 5, rawRiskReduction = 8 },
                new { id = "t3", title = "Xuất báo cáo PDF/Excel", description = "Export", type = "Task", priority = "High", storyPoints = 2, estimatedHours = 4, rawBusinessValue = 5, rawTimeCriticality = 3, rawRiskReduction = 2 },
                new { id = "t4", title = "Refactor log hệ thống cũ", description = "Tech debt", type = "Task", priority = "Low", storyPoints = 5, estimatedHours = 10, rawBusinessValue = 3, rawTimeCriticality = 2, rawRiskReduction = 3 }
            }
        }));

        var service = new AiSprintDecompositionService(
            aiClient,
            new StubVectorSearch(),
            new StubTraceService(),
            planningDb,
            new SpecHubTools(planningDb, new StubSpecStorage(), NullLogger<SpecHubTools>.Instance),
            new BacklogTools(deliveryDb, planningDb),
            new SprintTools(planningDb, deliveryDb),
            new TeamTools(planningDb, identityDb),
            new PromptTemplateService(NullLogger<PromptTemplateService>.Instance),
            NullLogger<AiSprintDecompositionService>.Instance,
            _bwmSolver,
            _topsisRanker,
            prioritizationService: null);

        AiSprintProposalDto? proposal = null;
        await service.ExecutePipelineAsync(
            sessionId: "sprint_ai_bwm_topsis_test",
            scope: new ProjectScopeContext(orgId, projectId, actorId),
            targetSprintId: null,
            extractedDocumentContent: string.Empty,
            userPrompt: "Hãy lập kế hoạch Sprint 1 cho các tính năng đăng nhập JWT, thanh toán VNPay, xuất báo cáo PDF và refactor log.",
            onStepProgress: (_, _, _, _, _) => Task.CompletedTask,
            onToolCall: (_, _, _, _) => Task.CompletedTask,
            onThoughtDelta: _ => Task.CompletedTask,
            onProposalReady: p => { proposal = p; return Task.CompletedTask; });

        Assert.NotNull(proposal);
        Assert.NotNull(proposal.AppliedBwmWeights);
        Assert.Equal(0.4875, proposal.AppliedBwmWeights[DefaultScrumCriteria.BusinessValue], precision: 6);
        Assert.Equal(2.0 / 30.0, proposal.BwmConsistencyRatio ?? -1, precision: 6);
        Assert.Equal(4, proposal.Tasks.Count);

        // Thứ tự sau TOPSIS: T2 (#1) -> T1 (#2) -> T3 (#3) -> T4 (#4)
        Assert.Equal("Cổng thanh toán VNPay", proposal.Tasks[0].Title);
        Assert.Equal(1, proposal.Tasks[0].TopsisRank);
        Assert.InRange(proposal.Tasks[0].TopsisPriorityScore ?? 0, 0.7835, 0.7840);
        Assert.Equal("Highest", proposal.Tasks[0].Priority);

        Assert.Equal("Đăng nhập & JWT Rotation", proposal.Tasks[1].Title);
        Assert.Equal(2, proposal.Tasks[1].TopsisRank);
        Assert.InRange(proposal.Tasks[1].TopsisPriorityScore ?? 0, 0.5870, 0.5875);
        Assert.Equal("High", proposal.Tasks[1].Priority);

        Assert.Equal("Xuất báo cáo PDF/Excel", proposal.Tasks[2].Title);
        Assert.Equal(3, proposal.Tasks[2].TopsisRank);
        Assert.Equal("Low", proposal.Tasks[2].Priority);

        Assert.Equal("Refactor log hệ thống cũ", proposal.Tasks[3].Title);
        Assert.Equal(4, proposal.Tasks[3].TopsisRank);
    }

    [Fact]
    public async Task AiSprintDecompositionPipeline_RanksSubtasksWithBwmTopsisAndSyncsStoryPointHours()
    {
        var suffix = Guid.NewGuid().ToString("N");
        await using var planningDb = new PipelinePlanningDbContext(
            new DbContextOptionsBuilder<PlanningDbContext>().UseInMemoryDatabase($"BwmSub_P_{suffix}").Options);
        await using var deliveryDb = new PipelineDeliveryDbContext(
            new DbContextOptionsBuilder<DeliveryIntelligenceDbContext>().UseInMemoryDatabase($"BwmSub_D_{suffix}").Options);
        await using var identityDb = new PipelineIdentityDbContext(
            new DbContextOptionsBuilder<IdentityExperienceDbContext>().UseInMemoryDatabase($"BwmSub_I_{suffix}").Options);

        var orgId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var doneId = Guid.NewGuid();
        var todoId = Guid.NewGuid();
        var storyTypeId = Guid.NewGuid();
        var subTypeId = Guid.NewGuid();

        planningDb.Projects.Add(new Project { Id = projectId, OrgId = orgId, Name = "Dự án Subtask TOPSIS", ProjectKey = "SUB", LeadUserId = actorId });
        planningDb.IssueTypes.AddRange(
            new IssueType { Id = storyTypeId, ProjectId = projectId, Name = "Story", OrderIndex = 1 },
            new IssueType { Id = subTypeId, ProjectId = projectId, Name = "Sub-task", IsSubtask = true, OrderIndex = 2 });
        planningDb.WorkflowStatuses.AddRange(
            new WorkflowStatus { Id = todoId, ProjectId = projectId, Name = "To Do", Category = "ToDo", IsInitial = true, OrderIndex = 1 },
            new WorkflowStatus { Id = doneId, ProjectId = projectId, Name = "Done", Category = "Done", IsDone = true, OrderIndex = 2 });
        planningDb.Priorities.AddRange(
            new Priority { Id = Guid.NewGuid(), ProjectId = projectId, Name = "Highest", Level = 1, ColorHex = "#DC2626" },
            new Priority { Id = Guid.NewGuid(), ProjectId = projectId, Name = "High", Level = 2, ColorHex = "#F59E0B" },
            new Priority { Id = Guid.NewGuid(), ProjectId = projectId, Name = "Medium", Level = 3, ColorHex = "#3B82F6" },
            new Priority { Id = Guid.NewGuid(), ProjectId = projectId, Name = "Low", Level = 4, ColorHex = "#64748B" });
        await planningDb.SaveChangesAsync();

        // 20 Story hoàn thành (5 SP) và 20 Subtask hoàn thành (3 SP) để kích hoạt WeightedKNN thật cho cả cha lẫn con
        int num = 0;
        for (int i = 1; i <= 20; i++)
        {
            deliveryDb.Issues.Add(new Issue
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                IssueNumber = ++num,
                StatusId = doneId,
                IssueTypeId = storyTypeId,
                ReporterId = actorId,
                Title = $"Xây dựng phân hệ xác thực JWT lần {i}",
                Description = "Xác thực bảo mật",
                StoryPoints = 5,
                IsDeleted = false,
                CreatedAt = DateTime.UtcNow
            });
            deliveryDb.Issues.Add(new Issue
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                IssueNumber = ++num,
                StatusId = doneId,
                IssueTypeId = subTypeId,
                ReporterId = actorId,
                Title = $"Xây dựng API xác thực JWT phần {i}",
                Description = "API JWT",
                StoryPoints = 3,
                IsDeleted = false,
                CreatedAt = DateTime.UtcNow
            });
        }
        await deliveryDb.SaveChangesAsync();

        var aiClient = new StubAiClient(JsonSerializer.Serialize(new
        {
            assistantReply = "Đã phân rã Story kèm 3 việc con kỹ thuật.",
            recommendedTarget = "sprint",
            sprintGoal = "Triển khai xác thực JWT",
            tasks = new[]
            {
                new
                {
                    id = "story_auth",
                    title = "Xây dựng phân hệ xác thực JWT",
                    description = "Xác thực bảo mật",
                    type = "Story",
                    priority = "High",
                    storyPoints = 13,
                    estimatedHours = 12,
                    subtasks = new[]
                    {
                        new { id = "sub_be", title = "Xây dựng API xác thực JWT", role = "Backend", estimatedHours = 4, storyPoints = 1, priority = "Highest", rawBusinessValue = 13, rawTimeCriticality = 13, rawRiskReduction = 8, description = "API JWT" },
                        new { id = "sub_fe", title = "Thiết kế giao diện đăng nhập", role = "Frontend", estimatedHours = 4, storyPoints = 2, priority = "Medium", rawBusinessValue = 5, rawTimeCriticality = 5, rawRiskReduction = 3, description = "Form UI" },
                        new { id = "sub_qa", title = "Viết test case kiểm thử cơ bản", role = "QA", estimatedHours = 4, storyPoints = 2, priority = "Low", rawBusinessValue = 3, rawTimeCriticality = 2, rawRiskReduction = 3, description = "QA Smoke" }
                    }
                }
            }
        }));

        var spService = new StoryPointEstimationService(deliveryDb, planningDb, new HybridStoryPointEstimator());
        var service = new AiSprintDecompositionService(
            aiClient,
            new StubVectorSearch(),
            new StubTraceService(),
            planningDb,
            new SpecHubTools(planningDb, new StubSpecStorage(), NullLogger<SpecHubTools>.Instance),
            new BacklogTools(deliveryDb, planningDb),
            new SprintTools(planningDb, deliveryDb),
            new TeamTools(planningDb, identityDb),
            new PromptTemplateService(NullLogger<PromptTemplateService>.Instance),
            NullLogger<AiSprintDecompositionService>.Instance,
            _bwmSolver,
            _topsisRanker,
            prioritizationService: null,
            cpSatSolver: null,
            storyPointEstimation: spService);

        AiSprintProposalDto? proposal = null;
        await service.ExecutePipelineAsync(
            sessionId: $"bwm_sub_{suffix}",
            scope: new ProjectScopeContext(orgId, projectId, actorId),
            targetSprintId: null,
            extractedDocumentContent: "Đặc tả JWT",
            userPrompt: "Lập kế hoạch xác thực JWT",
            onStepProgress: (_, _, _, _, _) => Task.CompletedTask,
            onToolCall: (_, _, _, _) => Task.CompletedTask,
            onThoughtDelta: _ => Task.CompletedTask,
            onProposalReady: p => { proposal = p; return Task.CompletedTask; });

        Assert.NotNull(proposal);
        var story = Assert.Single(proposal!.Tasks);
        // 1. Story Point cha & việc con được hiệu chỉnh bằng WeightedKNN và đồng bộ giờ ước tính
        Assert.Equal((5m, StoryPointMethods.WeightedKnn), (story.StoryPoints, story.StoryPointMethod));
        var be = Assert.Single(story.Subtasks, s => s.Id == "sub_be");
        var fe = Assert.Single(story.Subtasks, s => s.Id == "sub_fe");
        var qa = Assert.Single(story.Subtasks, s => s.Id == "sub_qa");
        Assert.Equal((3, StoryPointMethods.WeightedKnn), (be.StoryPoints, be.StoryPointMethod));
        Assert.True(be.EstimatedHours > 4m); // Tăng tương ứng từ 1 SP -> 3 SP
        Assert.Equal(story.Subtasks.Sum(s => s.EstimatedHours), story.EstimatedHours);

        // 2. BWM-TOPSIS tính cho cả việc con và tổng hợp tiêu chí lên Story cha
        Assert.NotNull(be.TopsisPriorityScore);
        Assert.NotNull(fe.TopsisPriorityScore);
        Assert.NotNull(qa.TopsisPriorityScore);
        Assert.Equal(1, be.TopsisRank);
        Assert.True(be.TopsisPriorityScore > fe.TopsisPriorityScore);
        Assert.True(fe.TopsisPriorityScore > qa.TopsisPriorityScore);
        Assert.Equal(13m, story.RawTimeCriticality); // Tổng hợp Max từ việc con sub_be
        Assert.Contains("BWM-TOPSIS", be.AiRationale);
        Assert.Contains("Ước lượng SP", be.AiRationale);
    }

    private sealed class PipelinePlanningDbContext(DbContextOptions<PlanningDbContext> options) : PlanningDbContext(options) { }
    private sealed class PipelineDeliveryDbContext(DbContextOptions<DeliveryIntelligenceDbContext> options) : DeliveryIntelligenceDbContext(options) { }
    private sealed class PipelineIdentityDbContext(DbContextOptions<IdentityExperienceDbContext> options) : IdentityExperienceDbContext(options) { }

    private sealed class StubAiClient(string responseJson) : IAiModelClient
    {
        public string ProviderName => "StubBwmAi";
        public Task<AiCompletionResult> GenerateAsync(AiPrompt prompt, IProjectScopeContext scope, CancellationToken cancellationToken = default)
            => Task.FromResult(AiCompletionResult.Success(responseJson));
        public async Task StreamGenerateAsync(AiPrompt prompt, IProjectScopeContext scope, Func<AiStreamChunk, Task> onChunk, CancellationToken cancellationToken = default)
        {
            await onChunk(new AiStreamChunk { ChunkType = AiStreamChunkType.Content, DeltaContent = responseJson });
            await onChunk(new AiStreamChunk { ChunkType = AiStreamChunkType.Done, FinishReason = "stop" });
        }
    }

    private sealed class StubSpecStorage : ISpecHubStorageService
    {
        public string GetProjectRootPath(string organizationName, string projectName) => string.Empty;
        public Task<string> EnsureProjectFolderAsync(string organizationName, string projectName, CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
        public Task<string> CreateFolderAsync(string organizationName, string projectName, string relativePath, CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
        public Task<string> WriteTextFileAsync(string organizationName, string projectName, string relativePath, string content, CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
        public Task<(string RelativePath, long FileSize)> SaveUploadedFileAsync(string organizationName, string projectName, string relativePath, Stream stream, CancellationToken cancellationToken = default) => Task.FromResult((relativePath, 0L));
        public Task<string> ReadTextFileAsync(string organizationName, string projectName, string relativePath, CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
        public Task<(Stream Stream, string ContentType, string FileName)> GetFileStreamAsync(string organizationName, string projectName, string relativePath, CancellationToken cancellationToken = default) => Task.FromResult<(Stream, string, string)>((new MemoryStream(), "text/plain", "spec.md"));
        public Task<DocxPreviewDto> ExtractDocxPreviewAsync(string organizationName, string projectName, string relativePath, CancellationToken cancellationToken = default) => Task.FromResult(new DocxPreviewDto("spec.docx", "<p>Spec</p>", "Spec"));
        public Task<XlsxPreviewDto> ExtractXlsxPreviewAsync(string organizationName, string projectName, string relativePath, CancellationToken cancellationToken = default) => Task.FromResult(new XlsxPreviewDto("spec.xlsx", []));
        public Task DeleteAsync(string organizationName, string projectName, string relativePath, bool isDirectory, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RenameAsync(string organizationName, string projectName, string oldRelativePath, string newRelativePath, bool isDirectory, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubVectorSearch : IVectorSearchService
    {
        public Task<IReadOnlyList<VectorSearchResult>> SearchRelevantSpecsAsync(Guid projectId, string query, int topK = 5, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<VectorSearchResult>>(Array.Empty<VectorSearchResult>());
        public Task<bool> UpsertSpecChunkAsync(Guid projectId, string chunkId, string title, string content, string sourcePath, IReadOnlyDictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult(true);
    }

    private sealed class StubTraceService : IAiTraceService
    {
        public Task<string> StartTraceAsync(string traceId, Guid projectId, Guid userId, string sessionName, IReadOnlyDictionary<string, string>? tags = null, CancellationToken ct = default) => Task.FromResult(traceId);
        public Task RecordSpanAsync(AiTraceSpan span, CancellationToken ct = default) => Task.CompletedTask;
        public Task RecordGenerationAsync(string traceId, string modelName, string prompt, string completion, int promptTokens, int completionTokens, long durationMs, IReadOnlyDictionary<string, object?>? metadata = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task RecordToolCallAsync(string traceId, string toolName, string inputJson, string outputJson, long durationMs, bool success, string? errorMessage = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task RecordFeedbackAsync(string traceId, string feedbackType, decimal score, string? comment = null, CancellationToken ct = default) => Task.CompletedTask;
    }
}
