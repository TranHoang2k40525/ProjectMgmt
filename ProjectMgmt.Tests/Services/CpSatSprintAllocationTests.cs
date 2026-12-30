namespace ProjectMgmt.Tests.Services;

using System.Security.Claims;
using System.Text.Json;
using DeliveryIntelligence.Domain.Entities;
using DeliveryIntelligence.Infrastructure;
using IdentityExperience.Domain.Entities;
using IdentityExperience.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Planning.Application.Allocation;
using Planning.Domain.Allocation;
using Planning.Domain.Entities;
using Planning.Infrastructure;
using ProjectMgmt.Core.Security;
using ProjectMgmt.Core.Staging;
using ProjectMgmt.IdentityAccess.Contracts;
using ProjectMgmt.Solution.Controllers;
using ProjectMgmt.Solution.Dtos.Ai;
using ProjectMgmt.Solution.Security;
using ProjectMgmt.Solution.Services.Ai;
using Xunit;

public class CpSatSprintAllocationTests
{
    private readonly IGroundedSuitabilityScorer _scorer = new GroundedSuitabilityScorer();
    private readonly ICpSatSprintAllocationSolver _solver;

    public CpSatSprintAllocationTests()
    {
        _solver = new CpSatSprintAllocationSolver(_scorer);
    }

    [Fact]
    public void CpSat_HandCalculationGoldenBenchmark_MatchesWhiteboardExactValues()
    {
        // Bộ mẫu giải tay chuẩn: 5 tasks x 3 devs (D1=An cap 20h active 4h -> avail 16h; D2=Bình avail 20h; D3=Chi cap 16h active 4h -> avail 12h)
        var (tasks, members, matrix, parameters) = _solver.GetGoldenHandCalcBenchmark();

        var result = _solver.Solve(tasks, members, matrix, parameters);

        Assert.True(result.IsSuccess);
        Assert.Equal("Optimal", result.SolverStatus);

        // Kiểm chứng từng con số giải tay trên ma trận W_{i,j}
        var wT1D1 = Assert.Single(result.MatrixCells, c => c.TaskId == "T1" && c.UserId == "D1");
        Assert.Equal(40.50, wT1D1.PriorityComponent, precision: 2);
        Assert.Equal(31.50, wT1D1.SkillComponent, precision: 2);
        Assert.Equal(20.00, wT1D1.ContextComponent, precision: 2);
        Assert.Equal(92.00, wT1D1.FinalSuitabilityScore, precision: 2);
        Assert.Equal(10, wT1D1.EstimatedHours);

        var wT3D3 = Assert.Single(result.MatrixCells, c => c.TaskId == "T3" && c.UserId == "D3");
        Assert.Equal(62.00, wT3D3.FinalSuitabilityScore, precision: 2);

        // CP-SAT giải được TRỌN VẸN 5/5 công việc bằng cách hoán đổi T3 sang D3 để D2 nhận cả T2 & T5
        Assert.Equal(5, result.Assignments.Count);
        Assert.Empty(result.UnassignedBacklog);

        var assignByTask = result.Assignments.ToDictionary(a => a.TaskId, a => a);
        Assert.Equal("D1", assignByTask["T1"].AssignedUserId);
        Assert.Equal("D2", assignByTask["T2"].AssignedUserId);
        Assert.Equal("D3", assignByTask["T3"].AssignedUserId);
        Assert.Equal("D3", assignByTask["T4"].AssignedUserId);
        Assert.Equal("D2", assignByTask["T5"].AssignedUserId);

        // Kiểm chứng tải từng người sau phân bổ: D1 = 14/20h (70%), D2 = 20/20h (100%), D3 = 16/16h (100%)
        var loadByUser = result.MemberLoads.ToDictionary(m => m.UserId, m => m);
        Assert.Equal(14, loadByUser["D1"].HoursAfter);
        Assert.Equal(70.0, loadByUser["D1"].UtilizationPercent, precision: 2);
        Assert.Equal(20, loadByUser["D2"].HoursAfter);
        Assert.Equal(100.0, loadByUser["D2"].UtilizationPercent, precision: 2);
        Assert.Equal(16, loadByUser["D3"].HoursAfter);
        Assert.Equal(100.0, loadByUser["D3"].UtilizationPercent, precision: 2);

        // Giá trị mục tiêu khớp tuyệt đối công thức giải tay: 343.25 * 100 - 50 * 100 = 29325
        Assert.Equal(100, result.MaxMemberLoadPercent);
        Assert.Equal(343.25, result.TotalSuitabilityValue, precision: 2);
        Assert.Equal(29325, result.ObjectiveValueZ);

        // Kiểm chứng Counterfactual cho T3: giải thích vì sao không chọn D2 dù W(T3,D2)=77 > W(T3,D3)=62
        var d2RunnerUpForT3 = Assert.Single(assignByTask["T3"].RunnerUps, r => r.UserId == "D2");
        Assert.Equal(77.00, d2RunnerUpForT3.SuitabilityScore, precision: 2);
        Assert.Contains("Vượt quỹ giờ tối đa", d2RunnerUpForT3.RejectionReason);

        // Kiểm chứng bảng đối chứng: CP-SAT (5/5, 343.25, 0% vi phạm) vượt trội Greedy Có Ràng buộc (4/5, 309.75) và Greedy Naive (>100% tải)
        var cpMetrics = result.BaselineComparisons[0];
        var greedyConstrained = result.BaselineComparisons[1];
        var greedyNaive = result.BaselineComparisons[2];

        Assert.Equal(5, cpMetrics.AssignedTasksCount);
        Assert.Equal(0.0, cpMetrics.ConstraintViolationRatePercent);
        Assert.Equal(4, greedyConstrained.AssignedTasksCount);
        Assert.Equal(309.75, greedyConstrained.TotalSuitabilityValue, precision: 2);
        Assert.True(greedyNaive.ConstraintViolationRatePercent > 0);
        Assert.True(greedyNaive.CapacityViolationCount >= 1);
    }

    [Fact]
    public void CpSat_MinMaxLoadBalancing_EqualizesWorkloadOverGreedy()
    {
        // 2 Dev cùng kỹ năng Backend & năng lực tương đương (20h/người), Dev A đang gánh 5h (25%), Dev B trống 0h (0%)
        // Với 3 task mới mỗi task 5h: Greedy dồn cả 3 cho Dev A (100% vs 0%), CP-SAT Min-Max chia 1 cho A + 2 cho B để kéo L_max xuống 50% (StdDev = 0%)
        var members = new List<AllocationMemberInput>
        {
            new("A", "Dev A", "Backend", "Senior", ["Developer"], new HashSet<string>(["Backend"]), 20, 5, 1, 2.0, []),
            new("B", "Dev B", "Backend", "Senior", ["Developer"], new HashSet<string>(["Backend"]), 20, 0, 0, 2.0, [])
        };

        var tasks = new List<AllocationTaskInput>
        {
            new("T1", "BL-1", "Task 1", null, "Task", "Core", ["Backend"], 2.5, 0.8),
            new("T2", "BL-2", "Task 2", null, "Task", "Core", ["Backend"], 2.5, 0.8),
            new("T3", "BL-3", "Task 3", null, "Task", "Core", ["Backend"], 2.5, 0.8)
        };

        TaskMemberCellBreakdown MakeCell(string tid, string uid, double score) =>
            new(tid, uid, true, 5, 36, score, score * 0.35, 0, 0, score, (long)Math.Round(score * 100), null, "Match");

        var matrix = new List<TaskMemberCellBreakdown>
        {
            MakeCell("T1", "A", 80.5),
            MakeCell("T1", "B", 80.0),
            MakeCell("T2", "A", 80.5),
            MakeCell("T2", "B", 80.0),
            MakeCell("T3", "A", 80.5),
            MakeCell("T3", "B", 80.0)
        };

        var parameters = new AllocationParameters(LoadBalancePenalty: 100);
        var result = _solver.Solve(tasks, members, matrix, parameters);

        Assert.True(result.IsSuccess);
        Assert.Equal(3, result.Assignments.Count);

        var loadA = Assert.Single(result.MemberLoads, m => m.UserId == "A");
        var loadB = Assert.Single(result.MemberLoads, m => m.UserId == "B");

        // A: sẵn 5h + 5h = 10/20h (50%); B: 0h + 10h = 10/20h (50%) -> L_max = 50%, StdDev = 0%
        Assert.Equal(10, loadA.HoursAfter);
        Assert.Equal(10, loadB.HoursAfter);
        Assert.Equal(50, result.MaxMemberLoadPercent);
        Assert.Equal(0.0, result.TeamLoadStdDevPercent, precision: 2);

        // Greedy chọn toàn bộ cho A (80.5 > 80.0) -> tải A = 100%, B = 0%, StdDev = 50%
        var greedy = result.BaselineComparisons[1];
        Assert.True(result.TeamLoadStdDevPercent < greedy.TeamLoadStdDevPercent);
    }

    [Fact]
    public void CpSat_OverSubscribedHours_DefersLowestValueTasksToUnassignedBacklogNeverInfeasible()
    {
        var members = new List<AllocationMemberInput>
        {
            new("D1", "Backend Dev", "Backend", "Senior", ["Developer"], new HashSet<string>(["Backend"]), 12, 0, 0, 2.0, [])
        };

        var tasks = new List<AllocationTaskInput>
        {
            new("T_HIGH", "PRJ-1", "API Thanh toán Cốt lõi", null, "Task", "Pay", ["Backend"], 5, 0.95), // 10h
            new("T_LOW", "PRJ-2", "Dọn log cũ cuối tuần", null, "Task", "Log", ["Backend"], 3, 0.25)   // 6h (10+6=16h > 12h)
        };

        var result = _solver.SolveWithScorer(tasks, members);

        Assert.True(result.IsSuccess);
        Assert.Single(result.Assignments);
        Assert.Equal("T_HIGH", result.Assignments[0].TaskId);

        var deferred = Assert.Single(result.UnassignedBacklog);
        Assert.Equal("T_LOW", deferred.TaskId);
        Assert.Contains("AvailableHours", deferred.Reason);
    }

    [Fact]
    public void CpSat_MissingRequiredSkillAndViewerRole_BlocksAssignmentStrictly()
    {
        var members = new List<AllocationMemberInput>
        {
            new("VIEWER", "Khách hàng Xem", "Khách hàng", "Senior", ["Viewer"], new HashSet<string>(["QA", "Frontend"]), 40, 0, 0, 2.0, []),
            new("DEV_BE", "Dev Backend", "Backend Developer", "Senior", ["Developer"], new HashSet<string>(["Backend"]), 40, 0, 0, 2.0, [])
        };

        var tasks = new List<AllocationTaskInput>
        {
            new("T_QA", "PRJ-10", "Viết bộ kiểm thử Playwright E2E", null, "Task", "QA", ["QA"], 3, 0.80)
        };

        var result = _solver.SolveWithScorer(tasks, members);

        Assert.True(result.IsSuccess);
        Assert.Empty(result.Assignments);
        var deferred = Assert.Single(result.UnassignedBacklog);
        Assert.Equal("T_QA", deferred.TaskId);
        Assert.Contains("kỹ năng bắt buộc", deferred.Reason);
    }

    [Fact]
    public void CpSat_AlreadyOverloadedMember_HandlesZeroAvailableCapacityWithoutInfeasible()
    {
        var members = new List<AllocationMemberInput>
        {
            new("OVERLOADED", "Quá tải Sẵn", "Backend", "Senior", ["Developer"], new HashSet<string>(["Backend"]), 20, 26, 7, 2.0, []),
            new("FREE", "Còn Rảnh", "Backend", "Senior", ["Developer"], new HashSet<string>(["Backend"]), 20, 0, 0, 2.0, [])
        };

        var tasks = new List<AllocationTaskInput>
        {
            new("T1", "PRJ-20", "Xây dựng API Đơn hàng", null, "Task", "Order", ["Backend"], 3, 0.70)
        };

        var result = _solver.SolveWithScorer(tasks, members);

        Assert.True(result.IsSuccess);
        var assigned = Assert.Single(result.Assignments);
        Assert.Equal("FREE", assigned.AssignedUserId);
    }

    [Fact]
    public void GroundedSuitabilityScorer_AntiHallucinationRubric_RejectsFakeMatchedTaskId()
    {
        var history = new List<AllocationMemberActiveTask>
        {
            new("REAL-ID-1", "QLDA-5", "Xây dựng Auth JWT", "Auth", "InProgress", 4)
        };

        // Trường hợp 1: ID giả mạo không có trong lịch sử -> tự động ép về 0 điểm
        var hallucinated = _scorer.VerifyAndNormalizeRubric("T1", "U1", 3, "FAKE-ID-999", "Cùng bảng Auth", history);
        Assert.Equal(0, hallucinated.RubricLevel);
        Assert.Equal(0, hallucinated.RubricScore);
        Assert.Null(hallucinated.MatchedTaskId);
        Assert.False(hallucinated.WasVerifiedAgainstMemberHistory);

        // Trường hợp 2: ID có thật (khớp IssueKey hoặc TaskId) -> giữ nguyên 100 điểm mức 3
        var verified = _scorer.VerifyAndNormalizeRubric("T1", "U1", 3, "QLDA-5", "Cùng luồng Auth JWT", history);
        Assert.Equal(3, verified.RubricLevel);
        Assert.Equal(100, verified.RubricScore);
        Assert.Equal("REAL-ID-1", verified.MatchedTaskId);
        Assert.True(verified.WasVerifiedAgainstMemberHistory);
    }

    [Fact]
    public async Task SprintAllocationService_StagesInRedisBeforeCommit_PersistsMySqlRunCandidatesDecisionAndBlocksDuplicateApply()
    {
        var suffix = Guid.NewGuid().ToString("N");
        await using var planningDb = new AllocPlanningDbContext(
            new DbContextOptionsBuilder<PlanningDbContext>().UseInMemoryDatabase($"Alloc_P_{suffix}").Options);
        await using var deliveryDb = new AllocDeliveryDbContext(
            new DbContextOptionsBuilder<DeliveryIntelligenceDbContext>().UseInMemoryDatabase($"Alloc_D_{suffix}").Options);
        await using var identityDb = new AllocIdentityDbContext(
            new DbContextOptionsBuilder<IdentityExperienceDbContext>().UseInMemoryDatabase($"Alloc_I_{suffix}").Options);

        var orgId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var sprintId = Guid.NewGuid();
        var leadUserId = Guid.NewGuid();
        var devBackendId = Guid.NewGuid();
        var devFrontendId = Guid.NewGuid();

        var roleDevId = Guid.NewGuid();
        var skillBackendId = Guid.NewGuid();
        var skillFrontendId = Guid.NewGuid();
        var taskTypeId = Guid.NewGuid();
        var todoStatusId = Guid.NewGuid();

        var issueBeId = Guid.NewGuid();
        var issueFeId = Guid.NewGuid();

        planningDb.Projects.Add(new Project { Id = projectId, OrgId = orgId, Name = "Dự án CP-SAT", ProjectKey = "OPS", LeadUserId = leadUserId });
        planningDb.Sprints.Add(new Sprint { Id = sprintId, ProjectId = projectId, Name = "Sprint 1", Status = "Active", OrderIndex = 1 });
        planningDb.IssueTypes.Add(new IssueType { Id = taskTypeId, ProjectId = projectId, Name = "Task", OrderIndex = 1 });
        planningDb.WorkflowStatuses.Add(new WorkflowStatus { Id = todoStatusId, ProjectId = projectId, Name = "To Do", Category = "ToDo", IsInitial = true, OrderIndex = 1 });
        planningDb.Priorities.Add(new Priority { Id = Guid.NewGuid(), ProjectId = projectId, Name = "High", Level = 2, ColorHex = "#F59E0B" });
        planningDb.SprintMemberCapacities.AddRange(
            new SprintMemberCapacity { Id = Guid.NewGuid(), SprintId = sprintId, UserId = devBackendId, AvailableHours = 40 },
            new SprintMemberCapacity { Id = Guid.NewGuid(), SprintId = sprintId, UserId = devFrontendId, AvailableHours = 40 });

        identityDb.Users.AddRange(
            new User { Id = leadUserId, Email = "lead@local", PasswordHash = "h", IsActive = true },
            new User { Id = devBackendId, Email = "be@local", PasswordHash = "h", IsActive = true },
            new User { Id = devFrontendId, Email = "fe@local", PasswordHash = "h", IsActive = true });
        identityDb.UserProfiles.AddRange(
            new UserProfile { Id = Guid.NewGuid(), UserId = leadUserId, DisplayName = "Lead PM", JobTitle = "PM", SeniorityLevel = "Lead" },
            new UserProfile { Id = Guid.NewGuid(), UserId = devBackendId, DisplayName = "Kỹ sư Backend", JobTitle = "Backend Engineer", SeniorityLevel = "Senior" },
            new UserProfile { Id = Guid.NewGuid(), UserId = devFrontendId, DisplayName = "Kỹ sư Frontend", JobTitle = "Frontend Engineer", SeniorityLevel = "Senior" });
        identityDb.Roles.Add(new Role { Id = roleDevId, Name = "Developer", Scope = "Project" });
        identityDb.UserRoles.AddRange(
            new UserRole { Id = Guid.NewGuid(), UserId = devBackendId, RoleId = roleDevId, ScopeType = "Project", ScopeId = projectId },
            new UserRole { Id = Guid.NewGuid(), UserId = devFrontendId, RoleId = roleDevId, ScopeType = "Project", ScopeId = projectId });
        identityDb.SkillCatalogs.AddRange(
            new SkillCatalog { Id = skillBackendId, Code = "BACKEND", Name = "Backend", Category = "Technical", IsActive = true },
            new SkillCatalog { Id = skillFrontendId, Code = "FRONTEND", Name = "Frontend", Category = "Technical", IsActive = true });
        identityDb.UserSkills.AddRange(
            new UserSkill { Id = Guid.NewGuid(), UserId = devBackendId, SkillId = skillBackendId, ProficiencyLevel = 5 },
            new UserSkill { Id = Guid.NewGuid(), UserId = devFrontendId, SkillId = skillFrontendId, ProficiencyLevel = 5 });

        deliveryDb.Issues.AddRange(
            new Issue { Id = issueBeId, ProjectId = projectId, SprintId = sprintId, IssueNumber = 1, IssueTypeId = taskTypeId, StatusId = todoStatusId, ReporterId = leadUserId, Title = "Xây API Thanh toán VNPay", StoryPoints = 5, RankOrder = 100 },
            new Issue { Id = issueFeId, ProjectId = projectId, SprintId = sprintId, IssueNumber = 2, IssueTypeId = taskTypeId, StatusId = todoStatusId, ReporterId = leadUserId, Title = "Thiết kế giao diện Bảng Backlog", StoryPoints = 3, RankOrder = 200 });
        deliveryDb.IssueRequiredSkills.AddRange(
            new IssueRequiredSkill { Id = Guid.NewGuid(), IssueId = issueBeId, SkillId = skillBackendId, MinLevel = 3, Weight = 1m, Source = "Manual" },
            new IssueRequiredSkill { Id = Guid.NewGuid(), IssueId = issueFeId, SkillId = skillFrontendId, MinLevel = 3, Weight = 1m, Source = "Manual" });

        await planningDb.SaveChangesAsync();
        await identityDb.SaveChangesAsync();
        await deliveryDb.SaveChangesAsync();

        var staging = new MemoryStateStagingService();
        var service = new SprintAllocationService(
            planningDb,
            deliveryDb,
            identityDb,
            _solver,
            _scorer,
            staging);

        var scope = ProjectScopeContext.Create(orgId, projectId, leadUserId);
        var solved = await service.SolveAllocationAsync(projectId, scope, new SolveAllocationRequestDto
        {
            SprintId = sprintId,
            UnassignedOnly = true,
            UseLlmContextScoring = false
        });

        Assert.True(solved.IsSuccess);
        Assert.True(solved.StagedInRedis);
        Assert.Equal(2, solved.Assignments.Count);

        var beAssign = Assert.Single(solved.Assignments, a => a.TaskId == issueBeId.ToString());
        var feAssign = Assert.Single(solved.Assignments, a => a.TaskId == issueFeId.ToString());
        Assert.Equal(devBackendId.ToString(), beAssign.AssignedUserId);
        Assert.Equal(devFrontendId.ToString(), feAssign.AssignedUserId);

        // QUAN TRỌNG: Trước khi bấm Áp dụng, DB tuyệt đối chưa đổi Assignee hay tạo AiAssignmentRun
        Assert.Null((await deliveryDb.Issues.AsNoTracking().SingleAsync(i => i.Id == issueBeId)).AssigneeId);
        Assert.Empty(await planningDb.AiAssignmentRuns.ToListAsync());

        // Áp dụng: giữ đề xuất cho issueBeId (Accepted), chỉnh tay issueFeId sang leadUserId (Overridden)
        var applied = await service.ApplyAllocationAsync(projectId, scope, new ApplyAllocationRequestDto
        {
            PlanId = solved.PlanId,
            Selections =
            [
                new ApplyAllocationSelectionItemDto { IssueId = issueBeId, AssigneeUserId = devBackendId },
                new ApplyAllocationSelectionItemDto { IssueId = issueFeId, AssigneeUserId = leadUserId, OverrideReason = "Lead trực tiếp review UI" }
            ]
        });

        Assert.True(applied.Success);
        Assert.Equal(2, applied.AppliedCount);
        Assert.Equal(1, applied.AcceptedAiCount);
        Assert.Equal(1, applied.OverriddenCount);

        var dbBe = await deliveryDb.Issues.AsNoTracking().SingleAsync(i => i.Id == issueBeId);
        var dbFe = await deliveryDb.Issues.AsNoTracking().SingleAsync(i => i.Id == issueFeId);
        Assert.Equal(devBackendId, dbBe.AssigneeId);
        Assert.Equal(leadUserId, dbFe.AssigneeId);
        Assert.True(dbBe.IsAiAssigned);

        var run = Assert.Single(await planningDb.AiAssignmentRuns.ToListAsync());
        Assert.Equal("Hybrid", run.Strategy);
        var decisions = await planningDb.AiAssignmentDecisions.ToListAsync();
        Assert.Equal(2, decisions.Count);
        Assert.Contains(decisions, d => d.IssueId == issueBeId && d.Outcome == "Accepted");
        Assert.Contains(decisions, d => d.IssueId == issueFeId && d.Outcome == "Overridden" && d.OverrideReason == "Lead trực tiếp review UI");
        Assert.Equal(2, await deliveryDb.IssueAssignmentHistories.CountAsync());

        // Chống áp dụng trùng lặp lần 2
        var duplicate = await service.ApplyAllocationAsync(projectId, scope, new ApplyAllocationRequestDto
        {
            PlanId = solved.PlanId,
            Selections = [new ApplyAllocationSelectionItemDto { IssueId = issueBeId, AssigneeUserId = devBackendId }]
        });
        Assert.False(duplicate.Success);
        Assert.Equal("PLAN_ALREADY_PROCESSED", duplicate.ErrorCode);
    }

    [Fact]
    public async Task SprintAllocationService_HandCalcDemo_CannotBeAppliedToDatabase()
    {
        var suffix = Guid.NewGuid().ToString("N");
        await using var planningDb = new AllocPlanningDbContext(
            new DbContextOptionsBuilder<PlanningDbContext>().UseInMemoryDatabase($"AllocDemo_P_{suffix}").Options);
        await using var deliveryDb = new AllocDeliveryDbContext(
            new DbContextOptionsBuilder<DeliveryIntelligenceDbContext>().UseInMemoryDatabase($"AllocDemo_D_{suffix}").Options);
        await using var identityDb = new AllocIdentityDbContext(
            new DbContextOptionsBuilder<IdentityExperienceDbContext>().UseInMemoryDatabase($"AllocDemo_I_{suffix}").Options);

        var orgId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var staging = new MemoryStateStagingService();

        var service = new SprintAllocationService(planningDb, deliveryDb, identityDb, _solver, _scorer, staging);
        var scope = ProjectScopeContext.Create(orgId, projectId, userId);

        var demoPlan = await service.SolveAllocationAsync(projectId, scope, new SolveAllocationRequestDto { IsHandCalcDemo = true });
        Assert.True(demoPlan.IsDemoPreset);
        Assert.Equal(5, demoPlan.Assignments.Count);

        var applyRes = await service.ApplyAllocationAsync(projectId, scope, new ApplyAllocationRequestDto
        {
            PlanId = demoPlan.PlanId,
            Selections = [new ApplyAllocationSelectionItemDto { IssueId = Guid.NewGuid(), AssigneeUserId = Guid.NewGuid() }]
        });
        Assert.False(applyRes.Success);
        Assert.Equal("DEMO_PRESET_READONLY", applyRes.ErrorCode);
    }

    [Fact]
    public async Task SprintAllocationController_Rbac_BlocksUserWithoutIssueAssignOnApply()
    {
        var suffix = Guid.NewGuid().ToString("N");
        await using var planningDb = new AllocPlanningDbContext(
            new DbContextOptionsBuilder<PlanningDbContext>().UseInMemoryDatabase($"AllocRbac_P_{suffix}").Options);
        await using var deliveryDb = new AllocDeliveryDbContext(
            new DbContextOptionsBuilder<DeliveryIntelligenceDbContext>().UseInMemoryDatabase($"AllocRbac_D_{suffix}").Options);
        await using var identityDb = new AllocIdentityDbContext(
            new DbContextOptionsBuilder<IdentityExperienceDbContext>().UseInMemoryDatabase($"AllocRbac_I_{suffix}").Options);

        var orgId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var viewerId = Guid.NewGuid();
        var leadId = Guid.NewGuid();

        planningDb.Projects.Add(new Project { Id = projectId, OrgId = orgId, Name = "RBAC Proj", ProjectKey = "RBAC", LeadUserId = leadId });
        await planningDb.SaveChangesAsync();

        var permEval = new StubPermissionEvaluator(viewerId, ["project.read"]);
        var currentUser = new StubCurrentUser(viewerId);
        var access = new ProjectAccess(planningDb, permEval, currentUser);

        var service = new SprintAllocationService(
            planningDb, deliveryDb, identityDb, _solver, _scorer, new MemoryStateStagingService());
        var controller = new SprintAllocationController(service, planningDb, access, currentUser);

        var res = await controller.Apply(projectId, new ApplyAllocationRequestDto
        {
            PlanId = "alloc_test",
            Selections = [new ApplyAllocationSelectionItemDto { IssueId = Guid.NewGuid(), AssigneeUserId = viewerId }]
        });

        var obj = Assert.IsType<ObjectResult>(res);
        Assert.Equal(403, obj.StatusCode);
    }

    private sealed class AllocPlanningDbContext(DbContextOptions<PlanningDbContext> options) : PlanningDbContext(options) { }
    private sealed class AllocDeliveryDbContext(DbContextOptions<DeliveryIntelligenceDbContext> options) : DeliveryIntelligenceDbContext(options) { }
    private sealed class AllocIdentityDbContext(DbContextOptions<IdentityExperienceDbContext> options) : IdentityExperienceDbContext(options) { }

    private sealed class StubCurrentUser(Guid uid) : ICurrentUserContext
    {
        public Guid? UserId => uid;
        public string? Email => "viewer@local";
        public bool IsAuthenticated => true;
    }

    private sealed class StubPermissionEvaluator(Guid allowedUserId, IReadOnlyList<string> perms) : IPermissionEvaluator
    {
        public Task<bool> HasPermissionAsync(Guid userId, string permissionCode, string scopeType, Guid? scopeId, Guid? organizationId = null)
            => Task.FromResult(userId == allowedUserId && perms.Contains(permissionCode));

        public Task<bool> IsProjectMemberAsync(Guid userId, Guid projectId)
            => Task.FromResult(userId == allowedUserId);
    }
}

