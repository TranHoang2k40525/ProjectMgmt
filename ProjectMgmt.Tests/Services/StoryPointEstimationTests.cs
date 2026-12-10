namespace ProjectMgmt.Tests.Services;

using DeliveryIntelligence.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Planning.Application.Estimation;
using Planning.Domain.Entities;
using Planning.Domain.Estimation;
using Planning.Infrastructure;
using ProjectMgmt.Solution.Dtos.Ai;
using ProjectMgmt.Solution.Services.Ai;
using Xunit;
using Issue = DeliveryIntelligence.Domain.Entities.Issue;
using AcceptanceCriteria = DeliveryIntelligence.Domain.Entities.AcceptanceCriteria;

public class StoryPointEstimationTests
{
    private readonly HybridStoryPointEstimator _estimator = new();

    // Bộ số giải tay trong docs/ai/09-uoc-luong-story-point-lightgbm-knn.md (mục 5).
    private static readonly StoryPointHistoryItem[] HandHistory =
    [
        History("H1", "Đăng nhập bằng email", 3),
        History("H2", "Đăng nhập bằng Google", 5),
        History("H3", "Xuất báo cáo Excel", 8),
        History("H4", "Quên mật khẩu qua email", 3),
        History("H5", "Thanh toán VNPay", 13)
    ];

    private static readonly StoryPointQuery HandQuery =
        new("Q", "Đăng nhập bằng Google và email", null, "Story", 0, 0, LlmStoryPoints: 8);

    [Fact]
    public void WeightedKnnMatchesHandCalculation()
    {
        var result = Assert.Single(_estimator.EstimateBatch([HandQuery], HandHistory, new StoryPointEstimationOptions(MinHistoryForKnn: 5)));

        Assert.Equal(StoryPointMethods.WeightedKnn, result.Method);
        Assert.Equal(["H2", "H1", "H4"], result.Neighbors.Select(n => n.TaskId));
        Assert.Equal([0.7413, 0.6961, 0.1302], result.Neighbors.Select(n => Math.Round(n.Similarity, 4)));
        Assert.Equal([0.5495, 0.4846, 0.0170], result.Neighbors.Select(n => Math.Round(n.Weight, 4)));
        Assert.Equal(4.0457, Math.Round(result.RawValue, 4));
        Assert.Equal(5, result.StoryPoints); // 4.0457 gần 5 (0.95) hơn 3 (1.05)
    }

    [Fact]
    public void SandboxSampleInDocsReproducesHandCalculation()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "story-point-sandbox-giai-tay.json");
        var request = System.Text.Json.JsonSerializer.Deserialize<ProjectMgmt.Solution.Controllers.StoryPointSandboxRequest>(
            File.ReadAllText(path), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;

        var result = Assert.Single(_estimator.EstimateBatch(request.Tasks, request.History, request.Options));

        Assert.Equal((StoryPointMethods.WeightedKnn, 5, 4.0457), (result.Method, result.StoryPoints, Math.Round(result.RawValue, 4)));
    }

    [Fact]
    public void TfIdfIdfValuesMatchHandCalculation()
    {
        var index = new TfIdfIndex(HandHistory.Select(h => h.Title));

        Assert.Equal(1.6931, Math.Round(index.Idf("đăng"), 4)); // df = 2: ln(6/3) + 1
        Assert.Equal(2.0986, Math.Round(index.Idf("google"), 4)); // df = 1: ln(6/2) + 1
        Assert.Equal(2.7918, Math.Round(index.Idf("và"), 4)); // df = 0: ln(6/1) + 1
    }

    [Fact]
    public void FallsBackToLlmWhenHistoryIsTooSmall()
    {
        var withLlm = Assert.Single(_estimator.EstimateBatch([HandQuery], HandHistory));
        var withoutLlm = Assert.Single(_estimator.EstimateBatch([HandQuery with { LlmStoryPoints = null }], HandHistory));

        Assert.Equal((StoryPointMethods.LlmFallback, 8), (withLlm.Method, withLlm.StoryPoints));
        Assert.Equal((StoryPointMethods.LlmFallback, 3), (withoutLlm.Method, withoutLlm.StoryPoints));
    }

    [Fact]
    public void FallsBackToLlmWhenNoHistoryTaskIsSimilarEnough()
    {
        var history = Enumerable.Range(1, 25).Select(i => History($"T{i}", $"Thanh toán hóa đơn {i}", 5)).ToArray();
        var query = new StoryPointQuery("Q", "Đăng nhập bằng Google", null, "Story", 0, 0, LlmStoryPoints: 2);

        var result = Assert.Single(_estimator.EstimateBatch([query], history));

        Assert.Equal((StoryPointMethods.LlmFallback, 2), (result.Method, result.StoryPoints));
        Assert.Empty(result.Neighbors);
    }

    [Fact]
    public void KnnPrefersNeighborsOfTheSameIssueType()
    {
        StoryPointHistoryItem[] history =
        [
            History("S1", "Lỗi đăng nhập Google", 8, "Story"),
            History("B1", "Lỗi đăng nhập Google", 2, "Bug")
        ];
        var query = new StoryPointQuery("Q", "Lỗi đăng nhập Google", null, "Bug", 0, 0, null);

        var result = Assert.Single(_estimator.EstimateBatch([query], history, new StoryPointEstimationOptions(MinHistoryForKnn: 1)));

        Assert.Equal(["B1"], result.Neighbors.Select(n => n.TaskId));
        Assert.Equal(2, result.StoryPoints);
    }

    [Theory]
    [InlineData(0.2, 1)]
    [InlineData(1.5, 2)] // cách đều 1 và 2 → lấy số lớn
    [InlineData(4.0, 5)]
    [InlineData(6.5, 8)]
    [InlineData(10.5, 13)]
    [InlineData(40, 13)]
    public void SnapsToNearestFibonacciRoundingTiesUp(double value, int expected) =>
        Assert.Equal(expected, HybridStoryPointEstimator.SnapToFibonacci(value));

    [Fact]
    public void UsesLightgbmWithEnoughHistoryAndIsDeterministic()
    {
        // SP thật phụ thuộc số tiêu chí nghiệm thu: 1→1, 2→2, 3→3, 4→5, 5→8.
        int[] spByAc = [0, 1, 2, 3, 5, 8];
        var history = Enumerable.Range(0, 240)
            .Select(i => new StoryPointHistoryItem($"T{i}", null, $"Chức năng số {i}", null, "Story", 1 + i % 5, 0, spByAc[1 + i % 5]))
            .ToArray();
        StoryPointQuery[] queries =
        [
            new("small", "Chức năng mới", null, "Story", 1, 0, null),
            new("large", "Chức năng mới", null, "Story", 5, 0, null)
        ];

        var first = _estimator.EstimateBatch(queries, history);
        var second = _estimator.EstimateBatch(queries, history);

        Assert.All(first, r => Assert.Equal(StoryPointMethods.LightGbm, r.Method));
        Assert.Equal(1, first[0].StoryPoints);
        Assert.Equal(8, first[1].StoryPoints);
        Assert.Equal(first.Select(r => r.RawValue), second.Select(r => r.RawValue));
    }

    [Fact]
    public void EmptyQueriesReturnEmpty()
    {
        Assert.Empty(_estimator.EstimateBatch([], HandHistory));
    }

    [Fact]
    public async Task ServiceLearnsOnlyFromDoneTasksAndKeepsTasksFromPreviousTurn()
    {
        var suffix = Guid.NewGuid().ToString("N");
        await using var planningDb = new TestPlanningDbContext(new DbContextOptionsBuilder<PlanningDbContext>().UseInMemoryDatabase($"Sp_P_{suffix}").Options);
        await using var deliveryDb = new TestDeliveryDbContext(new DbContextOptionsBuilder<DeliveryIntelligenceDbContext>().UseInMemoryDatabase($"Sp_D_{suffix}").Options);

        var projectId = Guid.NewGuid();
        Guid done = Guid.NewGuid(), todo = Guid.NewGuid(), story = Guid.NewGuid(), epic = Guid.NewGuid(), sub = Guid.NewGuid();
        planningDb.Projects.Add(new Project { Id = projectId, OrgId = Guid.NewGuid(), Name = "SP", ProjectKey = "SP", LeadUserId = Guid.NewGuid() });
        planningDb.WorkflowStatuses.AddRange(
            new WorkflowStatus { Id = done, ProjectId = projectId, Name = "Done", Category = "Done", IsDone = true },
            new WorkflowStatus { Id = todo, ProjectId = projectId, Name = "To Do", Category = "ToDo", IsInitial = true });
        planningDb.IssueTypes.AddRange(
            new IssueType { Id = story, ProjectId = projectId, Name = "Story" },
            new IssueType { Id = epic, ProjectId = projectId, Name = "Epic" },
            new IssueType { Id = sub, ProjectId = projectId, Name = "Sub-task", IsSubtask = true });
        await planningDb.SaveChangesAsync();

        // 20 task đã xong về đăng nhập (5 SP) → đủ ngưỡng KNN; task chưa xong, Epic, việc con và task bị xóa không được dùng.
        int number = 0;
        Issue NewIssue(string title, Guid status, Guid type, decimal sp, bool deleted = false) => new()
        {
            Id = Guid.NewGuid(), ProjectId = projectId, IssueNumber = ++number, StatusId = status, IssueTypeId = type,
            ReporterId = Guid.NewGuid(), Title = title, StoryPoints = sp, IsDeleted = deleted, CreatedAt = DateTime.UtcNow
        };
        var historyIssues = Enumerable.Range(1, 20).Select(i => NewIssue($"Đăng nhập bằng Google lần {i}", done, story, 5)).ToList();
        deliveryDb.Issues.AddRange(historyIssues);
        deliveryDb.Issues.AddRange(
            NewIssue("Đăng nhập bằng Google chưa xong", todo, story, 13),
            NewIssue("Đăng nhập bằng Google epic", done, epic, 13),
            NewIssue("Đăng nhập bằng Google việc con", done, sub, 1),
            NewIssue("Đăng nhập bằng Google đã xóa", done, story, 13, deleted: true));
        deliveryDb.Issues.AddRange(Enumerable.Range(1, 20).Select(i => NewIssue($"Viết API đăng nhập phần {i}", done, sub, 2)));
        deliveryDb.AcceptanceCriteria.Add(new AcceptanceCriteria { Id = Guid.NewGuid(), IssueId = historyIssues[0].Id, Content = "AC", CreatedAt = DateTime.UtcNow });
        await deliveryDb.SaveChangesAsync();

        var service = new StoryPointEstimationService(deliveryDb, planningDb, new HybridStoryPointEstimator());
        var history = await service.LoadHistoryAsync(projectId);
        Assert.Equal(20, history.Count);
        Assert.Equal(21, (await service.LoadHistoryAsync(projectId, subtasks: true)).Count); // 20 việc con + "việc con" đăng nhập
        Assert.All(history, h => Assert.Equal(5, h.StoryPoints));
        Assert.Equal(1, history.Single(h => h.TaskId == historyIssues[0].Id.ToString()).AcceptanceCriteriaCount);

        var proposal = new AiSprintProposalDto
        {
            Tasks =
            [
                new ProposedTaskDto
                {
                    Id = "new", Title = "Đăng nhập bằng Google", Type = "Story", StoryPoints = 13,
                    Subtasks = [new ProposedSubTaskDto { Id = "new_1", Title = "Viết API đăng nhập", StoryPoints = 8 }]
                },
                new ProposedTaskDto
                {
                    Id = "kept", Title = "Đăng nhập bằng Google", Type = "Story", StoryPoints = 13,
                    Subtasks = [new ProposedSubTaskDto { Id = "kept_1", Title = "Viết API đăng nhập", StoryPoints = 8 }]
                }
            ]
        };
        await service.ApplyToProposalAsync(proposal, projectId, new HashSet<string> { "kept" });

        Assert.Equal((5m, StoryPointMethods.WeightedKnn), (proposal.Tasks[0].StoryPoints, proposal.Tasks[0].StoryPointMethod));
        Assert.Equal((13m, (string?)null), (proposal.Tasks[1].StoryPoints, proposal.Tasks[1].StoryPointMethod));
        Assert.Equal(18m, proposal.TotalStoryPoints);
        // Việc con học riêng từ lịch sử việc con (2 SP), việc con của task giữ nguyên thì không đổi.
        Assert.Equal((2, StoryPointMethods.WeightedKnn), (proposal.Tasks[0].Subtasks[0].StoryPoints, proposal.Tasks[0].Subtasks[0].StoryPointMethod));
        Assert.Equal(8, proposal.Tasks[1].Subtasks[0].StoryPoints);
    }

    private sealed class TestPlanningDbContext(DbContextOptions<PlanningDbContext> options) : PlanningDbContext(options) { }
    private sealed class TestDeliveryDbContext(DbContextOptions<DeliveryIntelligenceDbContext> options) : DeliveryIntelligenceDbContext(options) { }

    private static StoryPointHistoryItem History(string id, string title, double sp, string type = "Story") =>
        new(id, id, title, null, type, 0, 0, sp);
}
