using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeliveryIntelligence.Domain.Entities;
using DeliveryIntelligence.Infrastructure;
using IdentityExperience.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Planning.Application.Allocation;
using Planning.Domain.Allocation;
using Planning.Domain.Entities;
using Planning.Infrastructure;
using ProjectMgmt.Core.Ai;
using ProjectMgmt.Core.Security;
using ProjectMgmt.Core.Staging;
using ProjectMgmt.Solution.Dtos.Ai;

namespace ProjectMgmt.Solution.Services.Ai;

public interface ISprintAllocationService
{
    Task<List<AllocationTaskPreviewDto>> GetTasksForAllocationAsync(
        Guid projectId,
        Guid? sprintId,
        bool backlogOnly,
        bool unassignedOnly,
        CancellationToken ct = default);

    Task<List<AllocationMemberSnapshotDto>> GetMemberSnapshotsAsync(
        Guid projectId,
        Guid? sprintId,
        CancellationToken ct = default);

    Task<SolveAllocationResponseDto> SolveAllocationAsync(
        Guid projectId,
        IProjectScopeContext scope,
        SolveAllocationRequestDto request,
        CancellationToken ct = default);

    Task<ApplyAllocationResponseDto> ApplyAllocationAsync(
        Guid projectId,
        IProjectScopeContext scope,
        ApplyAllocationRequestDto request,
        CancellationToken ct = default);
}

/// <summary>
/// Dịch vụ điều phối nhân sự tối ưu cấp Sprint/Backlog bằng CP-SAT (Google OR-Tools):
/// nạp năng lực/kỹ năng thật từ DB, lấy điểm ưu tiên TOPSIS (Task 1), lưu bản nháp vào Redis (TTL 2h)
/// và chỉ ghi Issue.AssigneeId + telemetry AiAssignmentRun/Candidate/Decision vào MySQL khi người dùng xác nhận.
/// </summary>
public sealed class SprintAllocationService(
    PlanningDbContext planningDb,
    DeliveryIntelligenceDbContext deliveryDb,
    IdentityExperienceDbContext identityDb,
    ICpSatSprintAllocationSolver cpSatSolver,
    IGroundedSuitabilityScorer suitabilityScorer,
    IStateStagingService stagingService,
    IAiModelClient? aiClient = null,
    IAiTokenUsageTracker? tokenTracker = null,
    ILogger<SprintAllocationService>? logger = null) : ISprintAllocationService
{
    private const string PlanKeyPrefix = "alloc_";

    public async Task<List<AllocationTaskPreviewDto>> GetTasksForAllocationAsync(
        Guid projectId,
        Guid? sprintId,
        bool backlogOnly,
        bool unassignedOnly,
        CancellationToken ct = default)
    {
        var (tasks, _) = await LoadRealTasksAsync(projectId, sprintId, backlogOnly, unassignedOnly, null, ct);
        return tasks;
    }

    public async Task<List<AllocationMemberSnapshotDto>> GetMemberSnapshotsAsync(
        Guid projectId,
        Guid? sprintId,
        CancellationToken ct = default)
    {
        var (members, _) = await LoadRealMembersAsync(projectId, sprintId, ct);
        return members;
    }

    public async Task<SolveAllocationResponseDto> SolveAllocationAsync(
        Guid projectId,
        IProjectScopeContext scope,
        SolveAllocationRequestDto request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ProjectScopeGuard.EnsureValidScope(scope);
        ProjectScopeGuard.ValidateProject(scope, projectId);

        var parameters = MapToDomainParameters(request.Parameters);
        var planId = $"{PlanKeyPrefix}{Guid.NewGuid():N}";
        var warnings = new List<string>();

        if (request.IsHandCalcDemo)
        {
            var (demoTasks, demoMembers, demoMatrix, defaultParams) = cpSatSolver.GetGoldenHandCalcBenchmark();
            var effectiveParams = request.Parameters != null ? parameters : defaultParams;
            var effectiveMatrix = BuildDemoMatrixWithParameters(demoMatrix, effectiveParams);
            var demoSolved = cpSatSolver.Solve(demoTasks, demoMembers, effectiveMatrix, effectiveParams);

            var demoResponse = BuildSolveResponse(
                planId,
                scope,
                isDemoPreset: true,
                usedLlmContext: false,
                demoSolved,
                demoTasks.Select(t => new AllocationTaskPreviewDto
                {
                    TaskId = t.TaskId,
                    IssueKey = t.IssueKey,
                    Title = t.Title,
                    IssueType = t.IssueType ?? "Task",
                    ModuleName = t.ModuleName,
                    RequiredSkills = t.RequiredSkills.ToList(),
                    StoryPoints = t.StoryPoints,
                    TopsisPriorityScore = t.TopsisPriorityScore,
                    PriorityLabel = t.TopsisPriorityScore >= 0.70 ? "Highest" : (t.TopsisPriorityScore >= 0.50 ? "High" : "Medium"),
                    StatusName = "To Do"
                }).ToList(),
                demoMembers.Select(m => new AllocationMemberSnapshotDto
                {
                    UserId = m.UserId,
                    FullName = m.FullName,
                    JobTitle = m.JobTitle,
                    SeniorityLevel = m.SeniorityLevel,
                    Roles = m.Roles.ToList(),
                    Skills = m.Skills.ToList(),
                    SprintCapacityHours = m.SprintCapacityHours,
                    CurrentActiveHours = m.CurrentActiveHours,
                    AvailableHours = m.AvailableHours,
                    CurrentActiveTaskCount = m.CurrentActiveTaskCount,
                    HoursPerPointVelocity = m.HoursPerPointVelocity,
                    RecentHistoryCount = m.ActiveAndRecentTasks.Count
                }).ToList(),
                warnings);

            await stagingService.SaveProposalAsync(planId, demoResponse, TimeSpan.FromHours(2), ct);
            return demoResponse;
        }

        var project = await planningDb.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId && !p.IsDeleted && !p.IsArchived, ct)
            ?? throw new InvalidOperationException("Dự án không tồn tại hoặc đã bị lưu trữ/xóa.");

        ProjectScopeGuard.Validate(scope, project.OrgId, project.Id);

        var (previewTasks, domainTasks) = await LoadRealTasksAsync(
            projectId,
            request.SprintId,
            request.IncludeBacklogOnly,
            request.UnassignedOnly,
            request.TaskIds,
            ct);

        var (previewMembers, domainMembers) = await LoadRealMembersAsync(projectId, request.SprintId, ct);

        if (domainTasks.Count == 0)
        {
            warnings.Add("Không có công việc chưa hoàn thành nào trong phạm vi được chọn.");
        }

        if (domainMembers.Count == 0)
        {
            warnings.Add("Không có kỹ sư/thành viên thực thi khả dụng trong dự án.");
        }

        Dictionary<(string TaskId, string UserId), ContextContinuityScoreInput>? llmContextMap = null;
        var usedLlm = false;
        if (request.UseLlmContextScoring && aiClient != null && domainTasks.Count > 0 && domainMembers.Count > 0)
        {
            (llmContextMap, usedLlm) = await TryScoreContextWithLlmAsync(
                planId,
                scope,
                domainTasks,
                domainMembers,
                warnings,
                ct);
        }

        var solved = cpSatSolver.SolveWithScorer(domainTasks, domainMembers, llmContextMap, parameters);

        var response = BuildSolveResponse(
            planId,
            scope,
            isDemoPreset: false,
            usedLlmContext: usedLlm,
            solved,
            previewTasks,
            previewMembers,
            warnings);

        await stagingService.SaveProposalAsync(planId, response, TimeSpan.FromHours(2), ct);
        return response;
    }

    public async Task<ApplyAllocationResponseDto> ApplyAllocationAsync(
        Guid projectId,
        IProjectScopeContext scope,
        ApplyAllocationRequestDto request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ProjectScopeGuard.EnsureValidScope(scope);
        ProjectScopeGuard.ValidateProject(scope, projectId);

        var plan = await stagingService.GetProposalAsync<SolveAllocationResponseDto>(request.PlanId, ct);
        if (plan == null)
        {
            return Failure("PLAN_NOT_FOUND", "Kế hoạch điều phối CP-SAT không tồn tại hoặc đã hết hạn trên Redis (TTL 2 giờ). Vui lòng chạy giải lại.", request.PlanId);
        }

        if (plan.ProjectId != projectId || plan.OrganizationId != scope.OrganizationId)
        {
            return Failure("FORBIDDEN_PLAN_SCOPE", "Kế hoạch điều phối không thuộc phạm vi dự án hoặc tổ chức hiện tại.", request.PlanId);
        }

        if (plan.IsDemoPreset)
        {
            return Failure("DEMO_PRESET_READONLY", "Bộ mẫu Giải tay Đối chứng chỉ dùng để kiểm tra thuật toán, không ghi vào cơ sở dữ liệu dự án.", request.PlanId);
        }

        if (!string.Equals(plan.Status, "pending", StringComparison.OrdinalIgnoreCase))
        {
            return Failure("PLAN_ALREADY_PROCESSED", "Kế hoạch điều phối này đã được áp dụng hoặc hủy trước đó.", request.PlanId);
        }

        var project = await planningDb.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId && !p.IsDeleted && !p.IsArchived, ct);
        if (project == null)
        {
            return Failure("PROJECT_NOT_FOUND", "Dự án không tồn tại hoặc đã bị vô hiệu hóa.", request.PlanId);
        }

        ProjectScopeGuard.Validate(scope, project.OrgId, project.Id);

        var selectionIds = request.Selections.Select(s => s.IssueId).Distinct().ToList();
        var issues = await deliveryDb.Issues
            .Where(i => i.ProjectId == projectId && !i.IsDeleted && selectionIds.Contains(i.Id))
            .ToDictionaryAsync(i => i.Id, ct);

        if (issues.Count == 0)
        {
            return Failure("NO_VALID_ISSUES", "Không tìm thấy công việc hợp lệ nào thuộc dự án để áp dụng.", request.PlanId);
        }

        var eligibleMemberIds = await LoadEligibleAssigneeIdsAsync(project, ct);
        foreach (var sel in request.Selections)
        {
            if (!eligibleMemberIds.Contains(sel.AssigneeUserId))
            {
                return Failure("ASSIGNEE_NOT_ELIGIBLE", "Thành viên được chọn không còn hoạt động hoặc không có quyền thực thi trong dự án.", request.PlanId);
            }
        }

        var now = DateTime.UtcNow;
        var runId = Guid.NewGuid();
        var recommendedByIssue = plan.Assignments.ToDictionary(
            a => a.TaskId,
            a => a,
            StringComparer.OrdinalIgnoreCase);

        var run = new AiAssignmentRun
        {
            Id = runId,
            ProjectId = projectId,
            SprintId = issues.Values.Select(i => i.SprintId).FirstOrDefault(s => s.HasValue),
            RequestedBy = scope.UserId,
            TriggerSource = "SprintPlanning",
            Strategy = "Hybrid",
            Weights = JsonSerializer.Serialize(new
            {
                solver = "Google.OrTools.CP-SAT",
                alphaPriority = plan.AppliedParameters.AlphaPriority,
                betaSkill = plan.AppliedParameters.BetaSkill,
                gammaContext = plan.AppliedParameters.GammaContext,
                loadBalancePenalty = plan.AppliedParameters.LoadBalancePenalty,
                maxTasksPerMember = plan.AppliedParameters.MaxTasksPerMember,
                maxLoadPct = plan.MaxMemberLoadPercent,
                teamLoadStdDevPercent = plan.TeamLoadStdDevPercent
            }),
            CandidateUserIds = JsonSerializer.Serialize(plan.InputMembers.Select(m => m.UserId).ToList()),
            IssueCount = request.Selections.Count,
            Status = "Completed",
            LatencyMs = (int)Math.Round(plan.SolveDurationMs),
            CreatedAt = plan.CreatedAtUtc,
            CompletedAt = now
        };
        planningDb.AiAssignmentRuns.Add(run);

        var candidateEntities = new List<AiAssignmentCandidate>();
        var decisionEntities = new List<AiAssignmentDecision>();
        var appliedCount = 0;
        var acceptedCount = 0;
        var overriddenCount = 0;

        foreach (var sel in request.Selections.DistinctBy(s => s.IssueId))
        {
            if (!issues.TryGetValue(sel.IssueId, out var issue)) continue;

            recommendedByIssue.TryGetValue(issue.Id.ToString(), out var audit);
            Guid? cpSatSuggestedUserId = audit != null && Guid.TryParse(audit.AssignedUserId, out var sg) ? sg : null;

            var issueCells = plan.MatrixCells
                .Where(c => c.TaskId.Equals(issue.Id.ToString(), StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(c => c.FinalSuitabilityScore)
                .ToList();

            var issueCandidates = new List<AiAssignmentCandidate>();
            AiAssignmentCandidate? recommendedEntity = null;
            AiAssignmentCandidate? selectedEntity = null;

            int rank = 1;
            foreach (var cell in issueCells)
            {
                if (!Guid.TryParse(cell.UserId, out var candGuid)) continue;

                var memberMeta = plan.InputMembers.FirstOrDefault(m => m.UserId.Equals(cell.UserId, StringComparison.OrdinalIgnoreCase));
                var candEntity = new AiAssignmentCandidate
                {
                    Id = Guid.NewGuid(),
                    RunId = runId,
                    IssueId = issue.Id,
                    CandidateUserId = candGuid,
                    Rank = rank++,
                    TotalScore = (decimal)Math.Round(cell.FinalSuitabilityScore, 6),
                    LoadBalanceScore = memberMeta is { SprintCapacityHours: > 0 }
                        ? Math.Clamp((decimal)(memberMeta.AvailableHours * 100.0 / memberMeta.SprintCapacityHours), 0m, 100m)
                        : 50m,
                    SkillMatchScore = (decimal)Math.Round(cell.SkillMatchScore, 6),
                    HistoryScore = cell.ContextContinuityScore,
                    CapacityScore = memberMeta is { SprintCapacityHours: > 0 }
                        ? Math.Clamp((decimal)(memberMeta.AvailableHours * 100.0 / memberMeta.SprintCapacityHours), 0m, 100m)
                        : 50m,
                    IsColdStart = memberMeta is { RecentHistoryCount: 0 },
                    FeatureSnapshot = JsonSerializer.Serialize(new
                    {
                        estimatedHours = cell.EstimatedHours,
                        priorityComp = cell.PriorityComponent,
                        skillComp = cell.SkillComponent,
                        contextComp = cell.ContextComponent,
                        hasRequiredSkill = cell.HasRequiredSkill,
                        availableHours = memberMeta?.AvailableHours ?? 0
                    }),
                    Explanation = Truncate(
                        cpSatSuggestedUserId == candGuid && audit != null
                            ? $"CP-SAT chọn tối ưu (L_max={plan.MaxMemberLoadPercent}%): {cell.FinalSuitabilityScore:F2}đ. {cell.ContextJustification}"
                            : cell.ContextJustification,
                        1000),
                    CreatedAt = now
                };

                issueCandidates.Add(candEntity);
                if (cpSatSuggestedUserId == candGuid) recommendedEntity ??= candEntity;
                if (sel.AssigneeUserId == candGuid) selectedEntity ??= candEntity;
            }

            if (selectedEntity == null)
            {
                selectedEntity = new AiAssignmentCandidate
                {
                    Id = Guid.NewGuid(),
                    RunId = runId,
                    IssueId = issue.Id,
                    CandidateUserId = sel.AssigneeUserId,
                    Rank = issueCandidates.Count + 1,
                    TotalScore = 0m,
                    IsColdStart = false,
                    FeatureSnapshot = JsonSerializer.Serialize(new { manualSelection = true }),
                    Explanation = "Được chọn trực tiếp từ danh sách thành viên dự án.",
                    CreatedAt = now
                };
                issueCandidates.Add(selectedEntity);
            }

            candidateEntities.AddRange(issueCandidates);

            bool isAccepted = cpSatSuggestedUserId.HasValue && cpSatSuggestedUserId.Value == sel.AssigneeUserId;
            if (isAccepted) acceptedCount++;
            else overriddenCount++;

            var overrideReason = !isAccepted
                ? Truncate(string.IsNullOrWhiteSpace(sel.OverrideReason)
                    ? "Người quản lý điều chỉnh nhân sự thay thế đề xuất CP-SAT."
                    : InputGuardrail.StripUnsafeHtmlOrScript(sel.OverrideReason), 500)
                : null;

            decisionEntities.Add(new AiAssignmentDecision
            {
                Id = Guid.NewGuid(),
                RunId = runId,
                IssueId = issue.Id,
                SuggestedUserId = cpSatSuggestedUserId,
                SuggestedCandidateId = recommendedEntity?.Id ?? selectedEntity.Id,
                FinalUserId = sel.AssigneeUserId,
                Outcome = isAccepted ? "Accepted" : "Overridden",
                OverrideReason = overrideReason,
                DecidedBy = scope.UserId,
                DecidedAt = now,
                CreatedAt = now
            });

            var prevAssignee = issue.AssigneeId;
            issue.AssigneeId = sel.AssigneeUserId;
            issue.IsAiAssigned = true;
            issue.UpdatedAt = now;

            var reasonText = Truncate(
                isAccepted
                    ? $"Điều phối tối ưu CP-SAT (Điểm {audit?.FinalSuitabilityScore ?? 0:F1}, Tải đỉnh L_max {plan.MaxMemberLoadPercent}%)"
                    : (overrideReason ?? "Điều chỉnh từ đề xuất CP-SAT"),
                500);

            deliveryDb.IssueAssignmentHistories.Add(new IssueAssignmentHistory
            {
                Id = Guid.NewGuid(),
                IssueId = issue.Id,
                FromAssigneeId = prevAssignee,
                ToAssigneeId = sel.AssigneeUserId,
                AssignedBy = scope.UserId,
                AssignmentSource = "AiSuggested",
                AiCandidateId = selectedEntity.Id,
                StoryPointsAtTime = issue.StoryPoints,
                Reason = reasonText,
                AssignedAt = now
            });

            deliveryDb.ActivityLogs.Add(new ActivityLog
            {
                Id = Guid.NewGuid(),
                IssueId = issue.Id,
                UserId = scope.UserId,
                Action = "AiCpSatAllocationApplied",
                Detail = JsonSerializer.Serialize(new
                {
                    planId = plan.PlanId,
                    runId,
                    suggestedUserId = cpSatSuggestedUserId,
                    finalAssigneeUserId = sel.AssigneeUserId,
                    outcome = isAccepted ? "Accepted" : "Overridden",
                    suitabilityScore = audit?.FinalSuitabilityScore ?? 0,
                    maxLoadPercent = plan.MaxMemberLoadPercent
                }),
                CreatedAt = now
            });

            appliedCount++;
        }

        await planningDb.AiAssignmentCandidates.AddRangeAsync(candidateEntities, ct);
        await planningDb.AiAssignmentDecisions.AddRangeAsync(decisionEntities, ct);
        await deliveryDb.SaveChangesAsync(ct);
        await planningDb.SaveChangesAsync(ct);

        plan.Status = "applied";
        await stagingService.SaveProposalAsync(plan.PlanId, plan, TimeSpan.FromMinutes(30), ct);

        return new ApplyAllocationResponseDto
        {
            Success = true,
            PlanId = plan.PlanId,
            RunId = runId,
            AppliedCount = appliedCount,
            AcceptedAiCount = acceptedCount,
            OverriddenCount = overriddenCount,
            Message = $"Đã phân công chính thức {appliedCount} công việc theo nghiệm CP-SAT ({acceptedCount} giữ nguyên đề xuất tối ưu, {overriddenCount} điều chỉnh tay)."
        };
    }

    private async Task<(List<AllocationTaskPreviewDto> Previews, List<AllocationTaskInput> DomainTasks)> LoadRealTasksAsync(
        Guid projectId,
        Guid? sprintId,
        bool backlogOnly,
        bool unassignedOnly,
        IReadOnlyList<Guid>? specificTaskIds,
        CancellationToken ct)
    {
        var activeConfig = await ProjectActiveConfigResolver.ResolveAsync(planningDb, deliveryDb, projectId, ct);
        var query = deliveryDb.Issues.AsNoTracking()
            .Where(i => i.ProjectId == projectId && !i.IsDeleted && i.ParentId == null);

        if (specificTaskIds is { Count: > 0 })
        {
            query = query.Where(i => specificTaskIds.Contains(i.Id));
        }
        else if (sprintId.HasValue)
        {
            query = query.Where(i => i.SprintId == sprintId.Value);
        }
        else if (backlogOnly)
        {
            query = query.Where(i => i.SprintId == null);
        }

        if (unassignedOnly)
        {
            query = query.Where(i => i.AssigneeId == null);
        }

        var epicId = activeConfig.EpicType?.Id;
        var issues = await query
            .Where(i => !activeConfig.DoneStatusIds.Contains(i.StatusId) && (!epicId.HasValue || i.IssueTypeId != epicId.Value))
            .OrderBy(i => i.RankOrder)
            .ThenBy(i => i.IssueNumber)
            .Take(100)
            .ToListAsync(ct);

        if (issues.Count == 0) return ([], []);

        var issueIds = issues.Select(i => i.Id).ToList();
        var issueTypeMap = activeConfig.IssueTypes.ToDictionary(t => t.Id, t => t.Name);
        var statusMap = activeConfig.Statuses.ToDictionary(s => s.Id, s => s.Name);
        var prioMap = activeConfig.Priorities.ToDictionary(p => p.Id);

        var reqSkillLinks = await deliveryDb.IssueRequiredSkills.AsNoTracking()
            .Where(r => issueIds.Contains(r.IssueId))
            .ToListAsync(ct);

        var skillCatalogMap = await identityDb.SkillCatalogs.AsNoTracking()
            .ToDictionaryAsync(s => s.Id, s => s.Name, ct);

        var reqSkillsByIssue = reqSkillLinks
            .Where(r => skillCatalogMap.ContainsKey(r.SkillId))
            .GroupBy(r => r.IssueId)
            .ToDictionary(g => g.Key, g => g.Select(x => skillCatalogMap[x.SkillId]).Distinct(StringComparer.OrdinalIgnoreCase).ToList());

        var topsisScores = await LoadSavedTopsisScoresAsync(projectId, ct);

        var assigneeIds = issues.Where(i => i.AssigneeId.HasValue).Select(i => i.AssigneeId!.Value).Distinct().ToList();
        var assigneeNames = assigneeIds.Count > 0
            ? await identityDb.UserProfiles.AsNoTracking()
                .Where(p => assigneeIds.Contains(p.UserId))
                .GroupBy(p => p.UserId)
                .ToDictionaryAsync(g => g.Key, g => g.First().DisplayName, ct)
            : new Dictionary<Guid, string>();

        var componentIds = await deliveryDb.IssueComponentLinks.AsNoTracking()
            .Where(c => issueIds.Contains(c.IssueId))
            .ToListAsync(ct);
        var componentNameMap = await planningDb.ProjectComponents.AsNoTracking()
            .Where(c => c.ProjectId == projectId)
            .ToDictionaryAsync(c => c.Id, c => c.Name, ct);
        var moduleByIssue = componentIds
            .Where(c => componentNameMap.ContainsKey(c.ComponentId))
            .GroupBy(c => c.IssueId)
            .ToDictionary(g => g.Key, g => componentNameMap[g.First().ComponentId]);

        var previews = new List<AllocationTaskPreviewDto>(issues.Count);
        var domains = new List<AllocationTaskInput>(issues.Count);

        foreach (var issue in issues)
        {
            var key = $"{activeConfig.ProjectKey}-{issue.IssueNumber}";
            var typeName = issueTypeMap.GetValueOrDefault(issue.IssueTypeId, "Task");
            var prioInfo = issue.PriorityId.HasValue && prioMap.TryGetValue(issue.PriorityId.Value, out var pi) ? pi : null;
            var prioName = prioInfo?.Name ?? activeConfig.GetDefaultPriorityName();
            var statusName = statusMap.GetValueOrDefault(issue.StatusId, activeConfig.InitialStatusName);
            var sp = (double)(issue.StoryPoints ?? 3m);
            if (sp <= 0) sp = 3;

            double topsis = topsisScores.TryGetValue(issue.Id, out var savedScore)
                ? Math.Clamp(savedScore, 0.0, 1.0)
                : prioInfo?.Level switch { 1 => 0.90, 2 => 0.70, 3 => 0.45, 4 => 0.20, _ => 0.50 };

            var reqSkills = reqSkillsByIssue.GetValueOrDefault(issue.Id, []);
            var moduleName = moduleByIssue.GetValueOrDefault(issue.Id);

            previews.Add(new AllocationTaskPreviewDto
            {
                TaskId = issue.Id.ToString(),
                IssueKey = key,
                Title = issue.Title,
                IssueType = typeName,
                ModuleName = moduleName,
                RequiredSkills = reqSkills,
                StoryPoints = sp,
                TopsisPriorityScore = Math.Round(topsis, 4),
                PriorityLabel = prioName,
                StatusName = statusName,
                SprintId = issue.SprintId,
                CurrentAssigneeId = issue.AssigneeId,
                CurrentAssigneeName = issue.AssigneeId.HasValue ? assigneeNames.GetValueOrDefault(issue.AssigneeId.Value) : null
            });

            domains.Add(new AllocationTaskInput(
                TaskId: issue.Id.ToString(),
                IssueKey: key,
                Title: issue.Title,
                Description: issue.Description,
                IssueType: typeName,
                ModuleName: moduleName,
                RequiredSkills: reqSkills,
                StoryPoints: sp,
                TopsisPriorityScore: topsis));
        }

        return (previews, domains);
    }

    private async Task<(List<AllocationMemberSnapshotDto> Previews, List<AllocationMemberInput> DomainMembers)> LoadRealMembersAsync(
        Guid projectId,
        Guid? sprintId,
        CancellationToken ct)
    {
        var project = await planningDb.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId && !p.IsDeleted, ct);
        if (project == null) return ([], []);

        var activeConfig = await ProjectActiveConfigResolver.ResolveAsync(planningDb, deliveryDb, projectId, ct);

        var targetSprintId = sprintId;
        if (!targetSprintId.HasValue)
        {
            targetSprintId = await planningDb.Sprints.AsNoTracking()
                .Where(s => s.ProjectId == projectId && (s.Status == "Active" || s.Status == "active"))
                .Select(s => (Guid?)s.Id)
                .FirstOrDefaultAsync(ct);
        }

        var capacities = targetSprintId.HasValue
            ? await planningDb.SprintMemberCapacities.AsNoTracking()
                .Where(c => c.SprintId == targetSprintId.Value)
                .ToListAsync(ct)
            : [];
        var capMap = capacities.GroupBy(c => c.UserId).ToDictionary(g => g.Key, g => g.First());

        var memberRoles = await identityDb.UserRoles.AsNoTracking()
            .Where(ur => (ur.ScopeType == "Project" && ur.ScopeId == projectId) ||
                         (ur.ScopeType == "Organization" && ur.ScopeId == project.OrgId))
            .ToListAsync(ct);

        var userIds = memberRoles.Select(ur => ur.UserId).Distinct().ToList();
        if (project.LeadUserId != Guid.Empty && !userIds.Contains(project.LeadUserId))
        {
            userIds.Add(project.LeadUserId);
        }

        if (userIds.Count == 0) return ([], []);

        var activeUserIds = await identityDb.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.Id) && u.IsActive)
            .Select(u => u.Id)
            .ToListAsync(ct);

        var profiles = await identityDb.UserProfiles.AsNoTracking()
            .Where(p => activeUserIds.Contains(p.UserId))
            .ToListAsync(ct);
        var profileMap = profiles.GroupBy(p => p.UserId).ToDictionary(g => g.Key, g => g.First());

        var roleDict = await identityDb.Roles.AsNoTracking().ToDictionaryAsync(r => r.Id, r => r.Name, ct);
        var userSkills = await identityDb.UserSkills.AsNoTracking()
            .Where(us => activeUserIds.Contains(us.UserId))
            .ToListAsync(ct);
        var skillCatalogMap = await identityDb.SkillCatalogs.AsNoTracking()
            .ToDictionaryAsync(s => s.Id, s => s.Name, ct);

        var perfMetrics = await planningDb.UserPerformanceMetrics.AsNoTracking()
            .Where(m => m.ProjectId == projectId && activeUserIds.Contains(m.UserId))
            .OrderByDescending(m => m.CalculatedAt)
            .ToListAsync(ct);
        var perfByUser = perfMetrics.GroupBy(m => m.UserId).ToDictionary(g => g.Key, g => g.First());

        var memberIssues = await deliveryDb.Issues.AsNoTracking()
            .Where(i => i.ProjectId == projectId && !i.IsDeleted && i.ParentId == null && i.AssigneeId != null && activeUserIds.Contains(i.AssigneeId.Value))
            .OrderByDescending(i => i.UpdatedAt ?? i.CreatedAt)
            .Select(i => new
            {
                i.Id,
                i.IssueNumber,
                i.Title,
                i.SprintId,
                i.StatusId,
                i.AssigneeId,
                i.StoryPoints,
                i.EstimatedHours,
                i.RemainingHours,
                i.ResolvedAt
            })
            .ToListAsync(ct);

        var previews = new List<AllocationMemberSnapshotDto>(activeUserIds.Count);
        var domains = new List<AllocationMemberInput>(activeUserIds.Count);

        foreach (var uid in activeUserIds)
        {
            profileMap.TryGetValue(uid, out var prof);
            var roles = memberRoles
                .Where(ur => ur.UserId == uid)
                .Select(ur => roleDict.GetValueOrDefault(ur.RoleId, "Developer"))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (project.LeadUserId == uid && !roles.Contains("Project Director", StringComparer.OrdinalIgnoreCase))
            {
                roles.Insert(0, "Project Director");
            }

            // Không đưa tài khoản Viewer vào hàng đợi thực thi nếu dự án có Dev/QA
            if (roles.Count > 0 && roles.All(r => r.Contains("Viewer", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var skills = userSkills
                .Where(us => us.UserId == uid && skillCatalogMap.ContainsKey(us.SkillId))
                .Select(us => skillCatalogMap[us.SkillId])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var skillSet = new HashSet<string>(skills, StringComparer.OrdinalIgnoreCase);
            var seniority = string.IsNullOrWhiteSpace(prof?.SeniorityLevel) ? "Senior" : prof.SeniorityLevel.Trim();
            double velocity = seniority.ToLowerInvariant() switch
            {
                "junior" or "fresher" or "intern" => 3.0,
                "middle" or "mid" => 2.5,
                _ => 2.0
            };

            if (perfByUser.TryGetValue(uid, out var pm) && pm.CompletedPoints > 0 && pm.AvgCycleTimeHours is > 0)
            {
                var empVel = (double)(pm.AvgCycleTimeHours.Value / Math.Max(1m, pm.CompletedPoints / Math.Max(1, pm.CompletedIssueCount)));
                if (empVel is >= 1.0 and <= 6.0)
                {
                    velocity = Math.Round(empVel, 1);
                }
            }

            capMap.TryGetValue(uid, out var cap);
            int capHours = Math.Max(4, (int)Math.Round(cap?.AvailableHours ?? 40m));

            var userIssues = memberIssues.Where(i => i.AssigneeId == uid).ToList();
            var activeSprintIssues = userIssues
                .Where(i => (!targetSprintId.HasValue || i.SprintId == targetSprintId.Value) &&
                            i.ResolvedAt == null &&
                            !activeConfig.DoneStatusIds.Contains(i.StatusId))
                .ToList();

            int activeHours = (int)Math.Ceiling(activeSprintIssues.Sum(i =>
                (double)(i.RemainingHours ?? i.EstimatedHours ?? ((i.StoryPoints ?? 2m) * (decimal)velocity))));

            var activeAndRecent = userIssues
                .Take(10)
                .Select(i => new AllocationMemberActiveTask(
                    i.Id.ToString(),
                    $"{activeConfig.ProjectKey}-{i.IssueNumber}",
                    i.Title,
                    null,
                    activeConfig.DoneStatusIds.Contains(i.StatusId) ? "Done" : "InProgress",
                    (double)(i.RemainingHours ?? i.EstimatedHours ?? 4m)))
                .ToList();

            var displayName = !string.IsNullOrWhiteSpace(prof?.DisplayName)
                ? prof.DisplayName
                : $"Thành viên ({uid.ToString()[..8]})";

            previews.Add(new AllocationMemberSnapshotDto
            {
                UserId = uid.ToString(),
                FullName = displayName,
                JobTitle = prof?.JobTitle ?? "Kỹ sư Scrum",
                SeniorityLevel = seniority,
                Roles = roles,
                Skills = skills,
                SprintCapacityHours = capHours,
                CurrentActiveHours = activeHours,
                AvailableHours = Math.Max(0, capHours - activeHours),
                CurrentActiveTaskCount = activeSprintIssues.Count,
                HoursPerPointVelocity = velocity,
                RecentHistoryCount = activeAndRecent.Count
            });

            domains.Add(new AllocationMemberInput(
                UserId: uid.ToString(),
                FullName: displayName,
                JobTitle: prof?.JobTitle,
                SeniorityLevel: seniority,
                Roles: roles,
                Skills: skillSet,
                SprintCapacityHours: capHours,
                CurrentActiveHours: activeHours,
                CurrentActiveTaskCount: activeSprintIssues.Count,
                HoursPerPointVelocity: velocity,
                ActiveAndRecentTasks: activeAndRecent));
        }

        return (previews, domains);
    }

    private async Task<Dictionary<Guid, double>> LoadSavedTopsisScoresAsync(Guid projectId, CancellationToken ct)
    {
        var result = new Dictionary<Guid, double>();
        try
        {
            var conn = planningDb.Database.GetDbConnection();
            if (conn.ProviderName?.Contains("InMemory", StringComparison.OrdinalIgnoreCase) == true)
            {
                return result;
            }

            if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
SELECT `IssueId`, `LastTopsisScore`
FROM `IssuePriorityCriteria`
WHERE `ProjectId` = @projectId AND `LastTopsisScore` IS NOT NULL;";
            var param = cmd.CreateParameter();
            param.ParameterName = "@projectId";
            param.Value = projectId.ToString();
            cmd.Parameters.Add(param);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (Guid.TryParse(reader.GetString(0), out var issueId))
                {
                    result[issueId] = Convert.ToDouble(reader.GetDecimal(1));
                }
            }
        }
        catch
        {
            // Bỏ qua nếu bảng IssuePriorityCriteria chưa được khởi tạo
        }

        return result;
    }

    private async Task<HashSet<Guid>> LoadEligibleAssigneeIdsAsync(Planning.Domain.Entities.Project project, CancellationToken ct)
    {
        var roleUsers = await identityDb.UserRoles.AsNoTracking()
            .Where(ur => (ur.ScopeType == "Project" && ur.ScopeId == project.Id) ||
                         (ur.ScopeType == "Organization" && ur.ScopeId == project.OrgId))
            .Select(ur => ur.UserId)
            .Distinct()
            .ToListAsync(ct);

        if (project.LeadUserId != Guid.Empty && !roleUsers.Contains(project.LeadUserId))
        {
            roleUsers.Add(project.LeadUserId);
        }

        var activeIds = await identityDb.Users.AsNoTracking()
            .Where(u => roleUsers.Contains(u.Id) && u.IsActive)
            .Select(u => u.Id)
            .ToListAsync(ct);

        return activeIds.ToHashSet();
    }

    private async Task<(Dictionary<(string TaskId, string UserId), ContextContinuityScoreInput>? Map, bool UsedLlm)> TryScoreContextWithLlmAsync(
        string planId,
        IProjectScopeContext scope,
        IReadOnlyList<AllocationTaskInput> tasks,
        IReadOnlyList<AllocationMemberInput> members,
        List<string> warnings,
        CancellationToken ct)
    {
        if (aiClient == null) return (null, false);

        try
        {
            var payload = new
            {
                tasks = tasks.Take(20).Select(t => new { t.TaskId, t.IssueKey, t.Title, t.ModuleName, t.RequiredSkills }),
                members = members.Select(m => new
                {
                    m.UserId,
                    m.FullName,
                    user_active_and_recent_tasks = m.ActiveAndRecentTasks.Select(h => new { h.TaskId, h.IssueKey, h.Title, h.ModuleName, h.Status })
                })
            };

            var promptText = $$"""
Đánh giá mức độ liên hệ ngữ cảnh kỹ thuật theo Rubric cứng 4 mức (0=0đ khác nghiệp vụ, 1=30đ cùng tầng kỹ thuật, 2=70đ cùng phân hệ/module, 3=100đ cùng bảng/luồng xử lý trực tiếp).
BẮT BUỘC: Nếu rubricLevel >= 1 phải truyền matchedTaskId khớp CHÍNH XÁC từ user_active_and_recent_tasks của thành viên đó; nếu không khớp trả level 0 và matchedTaskId = null.

Dữ liệu:
{{JsonSerializer.Serialize(payload)}}

Trả về DUY NHẤT JSON:
{
  "scores": [
    { "taskId": "...", "userId": "...", "rubricLevel": 2, "matchedTaskId": "...", "justification": "..." }
  ]
}
""";

            var prompt = new AiPrompt
            {
                SystemInstruction = "Bạn là Bộ phân loại ngữ cảnh kỹ thuật. Chỉ xuất JSON hợp lệ theo Rubric 4 mức và không bao giờ tự bịa matchedTaskId.",
                Messages = [AiMessage.CreateUser(promptText)],
                Temperature = 0.1
            };

            var res = await aiClient.GenerateAsync(prompt, scope, ct);
            if (tokenTracker != null)
            {
                tokenTracker.RecordUsage(new AiUsageRecord(
                    planId,
                    scope.UserId,
                    scope.ProjectId,
                    res.Model ?? "gemini-default",
                    res.Usage?.PromptTokens ?? promptText.Length / 4,
                    res.Usage?.CompletionTokens ?? (res.Content?.Length ?? 0) / 4,
                    0,
                    res.IsSuccess,
                    DateTime.UtcNow,
                    "CpSatContextRubric"));
            }

            if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.Content))
            {
                warnings.Add("Không nhận được phản hồi Gemini cho Rubric ngữ cảnh; hệ thống đã tự động dùng bộ chấm ngữ cảnh tất định.");
                return (null, false);
            }

            var jsonStr = AiSprintDecompositionService.ExtractJsonObject(res.Content);
            if (JsonNode.Parse(jsonStr) is not JsonObject root || root["scores"] is not JsonArray arr)
            {
                warnings.Add("JSON Rubric ngữ cảnh từ LLM chưa chuẩn; đã dùng bộ chấm ngữ cảnh tất định.");
                return (null, false);
            }

            var memberById = members.ToDictionary(m => m.UserId, StringComparer.OrdinalIgnoreCase);
            var map = new Dictionary<(string TaskId, string UserId), ContextContinuityScoreInput>();

            foreach (var item in arr.OfType<JsonObject>())
            {
                var tid = item["taskId"]?.ToString();
                var uid = item["userId"]?.ToString();
                if (string.IsNullOrWhiteSpace(tid) || string.IsNullOrWhiteSpace(uid) || !memberById.TryGetValue(uid, out var mem))
                {
                    continue;
                }

                int level = 0;
                if (item["rubricLevel"] is JsonValue rv)
                {
                    if (!rv.TryGetValue<int>(out level) && rv.TryGetValue<double>(out var dv))
                    {
                        level = (int)Math.Round(dv);
                    }
                }

                var matchedId = item["matchedTaskId"]?.ToString();
                var justification = InputGuardrail.StripUnsafeHtmlOrScript(item["justification"]?.ToString() ?? string.Empty);

                var verified = suitabilityScorer.VerifyAndNormalizeRubric(
                    tid,
                    mem.UserId,
                    level,
                    matchedId,
                    justification,
                    mem.ActiveAndRecentTasks);

                map[(tid, mem.UserId)] = verified;
            }

            return (map, true);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "[SprintAllocationService] Lỗi chấm ngữ cảnh LLM, fallback sang chấm tất định");
            warnings.Add("Tạm thời chuyển sang bộ chấm ngữ cảnh tất định do lỗi kết nối mô hình LLM.");
            return (null, false);
        }
    }

    private static IReadOnlyList<TaskMemberCellBreakdown> BuildDemoMatrixWithParameters(
        IReadOnlyList<TaskMemberCellBreakdown> baseMatrix,
        AllocationParameters parameters)
    {
        var (alpha, beta, gamma) = parameters.NormalizedWeights();
        return baseMatrix.Select(c =>
        {
            // Khôi phục điểm ưu tiên gốc 0..100 từ PriorityComponent chuẩn mặc định (0.45)
            double rawPriority100 = c.PriorityComponent / 0.45;
            double pComp = Math.Round(alpha * rawPriority100, 2);
            double sComp = Math.Round(beta * c.SkillMatchScore, 2);
            double cComp = Math.Round(gamma * c.ContextContinuityScore, 2);
            double total = Math.Round(pComp + sComp + cComp, 2);
            return c with
            {
                PriorityComponent = pComp,
                SkillComponent = sComp,
                ContextComponent = cComp,
                FinalSuitabilityScore = total,
                ScaledObjectiveWeight = (long)Math.Round(total * 100.0)
            };
        }).ToList();
    }

    private static AllocationParameters MapToDomainParameters(AllocationParametersDto? dto)
    {
        if (dto == null) return new AllocationParameters();
        return new AllocationParameters(
            AlphaPriority: dto.AlphaPriority,
            BetaSkill: dto.BetaSkill,
            GammaContext: dto.GammaContext,
            LoadBalancePenalty: dto.LoadBalancePenalty,
            MaxTasksPerMember: dto.MaxTasksPerMember,
            MaxTimeSeconds: dto.MaxTimeSeconds,
            EnforceRequiredSkill: dto.EnforceRequiredSkill);
    }

    private static SolveAllocationResponseDto BuildSolveResponse(
        string planId,
        IProjectScopeContext scope,
        bool isDemoPreset,
        bool usedLlmContext,
        AllocationPlanResult solved,
        List<AllocationTaskPreviewDto> inputTasks,
        List<AllocationMemberSnapshotDto> inputMembers,
        List<string> warnings)
    {
        var (a, b, g) = solved.AppliedParameters.NormalizedWeights();
        return new SolveAllocationResponseDto
        {
            PlanId = planId,
            ProjectId = scope.ProjectId,
            OrganizationId = scope.OrganizationId,
            UserId = scope.UserId,
            Status = "pending",
            IsDemoPreset = isDemoPreset,
            StagedInRedis = true,
            UsedLlmContextScoring = usedLlmContext,
            IsSuccess = solved.IsSuccess,
            SolverStatus = solved.SolverStatus,
            SolveDurationMs = solved.SolveDurationMs,
            ObjectiveValueZ = solved.ObjectiveValueZ,
            MaxMemberLoadPercent = solved.MaxMemberLoadPercent,
            TeamLoadStdDevPercent = solved.TeamLoadStdDevPercent,
            TotalSuitabilityValue = solved.TotalSuitabilityValue,
            AppliedParameters = new AllocationParametersDto
            {
                AlphaPriority = Math.Round(a, 4),
                BetaSkill = Math.Round(b, 4),
                GammaContext = Math.Round(g, 4),
                LoadBalancePenalty = solved.AppliedParameters.LoadBalancePenalty,
                MaxTasksPerMember = solved.AppliedParameters.MaxTasksPerMember,
                MaxTimeSeconds = solved.AppliedParameters.MaxTimeSeconds,
                EnforceRequiredSkill = solved.AppliedParameters.EnforceRequiredSkill
            },
            InputTasks = inputTasks,
            InputMembers = inputMembers,
            Assignments = solved.Assignments.Select(x => new TaskAssignmentAuditDto
            {
                TaskId = x.TaskId,
                IssueKey = x.IssueKey,
                TaskTitle = x.TaskTitle,
                RequiredSkillSummary = x.RequiredSkillSummary,
                StoryPoints = x.StoryPoints,
                TopsisPriorityScore = x.TopsisPriorityScore,
                AssignedUserId = x.AssignedUserId,
                AssignedUserName = x.AssignedUserName,
                EstimatedHoursForUser = x.EstimatedHoursForUser,
                UserHoursBefore = x.UserHoursBefore,
                UserHoursAfter = x.UserHoursAfter,
                UserMaxCapacity = x.UserMaxCapacity,
                FinalSuitabilityScore = x.FinalSuitabilityScore,
                SkillMatchScore = x.SkillMatchScore,
                ContextContinuityScore = x.ContextContinuityScore,
                ContextEvidenceTaskId = x.ContextEvidenceTaskId,
                ContextJustification = x.ContextJustification,
                RunnerUps = x.RunnerUps.Select(r => new CounterfactualCandidateDto
                {
                    UserId = r.UserId,
                    UserName = r.UserName,
                    SuitabilityScore = r.SuitabilityScore,
                    EstimatedHoursForUser = r.EstimatedHoursForUser,
                    ProjectedTotalHours = r.ProjectedTotalHours,
                    MaxCapacity = r.MaxCapacity,
                    RejectionReason = r.RejectionReason
                }).ToList()
            }).ToList(),
            UnassignedBacklog = solved.UnassignedBacklog.Select(u => new UnassignedTaskNoticeDto
            {
                TaskId = u.TaskId,
                IssueKey = u.IssueKey,
                Title = u.Title,
                TopsisPriorityScore = u.TopsisPriorityScore,
                Reason = u.Reason
            }).ToList(),
            MemberLoads = solved.MemberLoads.Select(m => new MemberLoadSummaryDto
            {
                UserId = m.UserId,
                FullName = m.FullName,
                SprintCapacityHours = m.SprintCapacityHours,
                HoursBefore = m.HoursBefore,
                AddedHours = m.AddedHours,
                HoursAfter = m.HoursAfter,
                AvailableHoursBefore = m.AvailableHoursBefore,
                UtilizationPercent = m.UtilizationPercent,
                AssignedTaskCountAfter = m.AssignedTaskCountAfter
            }).ToList(),
            MatrixCells = solved.MatrixCells.Select(c => new TaskMemberCellBreakdownDto
            {
                TaskId = c.TaskId,
                UserId = c.UserId,
                HasRequiredSkill = c.HasRequiredSkill,
                EstimatedHours = c.EstimatedHours,
                PriorityComponent = c.PriorityComponent,
                SkillMatchScore = c.SkillMatchScore,
                SkillComponent = c.SkillComponent,
                ContextContinuityScore = c.ContextContinuityScore,
                ContextComponent = c.ContextComponent,
                FinalSuitabilityScore = c.FinalSuitabilityScore,
                ScaledObjectiveWeight = c.ScaledObjectiveWeight,
                MatchedContextTaskId = c.MatchedContextTaskId,
                ContextJustification = c.ContextJustification
            }).ToList(),
            BaselineComparisons = solved.BaselineComparisons.Select(bLine => new AlgorithmBaselineMetricsDto
            {
                AlgorithmName = bLine.AlgorithmName,
                AssignedTasksCount = bLine.AssignedTasksCount,
                TotalTasksCount = bLine.TotalTasksCount,
                TotalSuitabilityValue = bLine.TotalSuitabilityValue,
                MaxMemberLoadPercent = bLine.MaxMemberLoadPercent,
                TeamLoadStdDevPercent = bLine.TeamLoadStdDevPercent,
                SkillViolationCount = bLine.SkillViolationCount,
                CapacityViolationCount = bLine.CapacityViolationCount,
                ConstraintViolationRatePercent = bLine.ConstraintViolationRatePercent,
                SolveDurationMs = bLine.SolveDurationMs,
                SummaryVi = bLine.SummaryVi
            }).ToList(),
            Warnings = warnings,
            CreatedAtUtc = DateTime.UtcNow
        };
    }

    private static ApplyAllocationResponseDto Failure(string code, string message, string planId) =>
        new()
        {
            Success = false,
            ErrorCode = code,
            PlanId = planId,
            Message = message
        };

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var clean = value.Trim();
        return clean.Length > maxLength ? clean[..maxLength] : clean;
    }
}
