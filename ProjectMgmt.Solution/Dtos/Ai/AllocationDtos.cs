using System.ComponentModel.DataAnnotations;

namespace ProjectMgmt.Solution.Dtos.Ai;

public sealed class AllocationParametersDto
{
    [Range(0.0, 1.0)]
    public double AlphaPriority { get; set; } = 0.45;

    [Range(0.0, 1.0)]
    public double BetaSkill { get; set; } = 0.35;

    [Range(0.0, 1.0)]
    public double GammaContext { get; set; } = 0.20;

    [Range(0, 1000)]
    public long LoadBalancePenalty { get; set; } = 50;

    [Range(1, 25)]
    public int MaxTasksPerMember { get; set; } = 6;

    [Range(0.2, 30.0)]
    public double MaxTimeSeconds { get; set; } = 2.0;

    public bool EnforceRequiredSkill { get; set; } = true;
}

public sealed class AllocationTaskPreviewDto
{
    public string TaskId { get; set; } = string.Empty;
    public string? IssueKey { get; set; }
    public string Title { get; set; } = string.Empty;
    public string IssueType { get; set; } = "Task";
    public string? ModuleName { get; set; }
    public List<string> RequiredSkills { get; set; } = [];
    public double StoryPoints { get; set; } = 3;
    public double TopsisPriorityScore { get; set; } = 0.5;
    public string PriorityLabel { get; set; } = "Medium";
    public string StatusName { get; set; } = "To Do";
    public Guid? SprintId { get; set; }
    public Guid? CurrentAssigneeId { get; set; }
    public string? CurrentAssigneeName { get; set; }
}

public sealed class AllocationMemberSnapshotDto
{
    public string UserId { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string? JobTitle { get; set; }
    public string? SeniorityLevel { get; set; }
    public List<string> Roles { get; set; } = [];
    public List<string> Skills { get; set; } = [];
    public int SprintCapacityHours { get; set; } = 40;
    public int CurrentActiveHours { get; set; }
    public int AvailableHours { get; set; }
    public int CurrentActiveTaskCount { get; set; }
    public double HoursPerPointVelocity { get; set; } = 2.0;
    public int RecentHistoryCount { get; set; }
}

public sealed class SolveAllocationRequestDto
{
    public Guid? SprintId { get; set; }
    public bool IncludeBacklogOnly { get; set; }
    public bool UnassignedOnly { get; set; }
    public bool UseLlmContextScoring { get; set; }
    public bool IsHandCalcDemo { get; set; }
    public List<Guid>? TaskIds { get; set; }
    public AllocationParametersDto? Parameters { get; set; }
}

public sealed class CounterfactualCandidateDto
{
    public string UserId { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public double SuitabilityScore { get; set; }
    public int EstimatedHoursForUser { get; set; }
    public int ProjectedTotalHours { get; set; }
    public int MaxCapacity { get; set; }
    public string RejectionReason { get; set; } = string.Empty;
}

public sealed class TaskAssignmentAuditDto
{
    public string TaskId { get; set; } = string.Empty;
    public string? IssueKey { get; set; }
    public string TaskTitle { get; set; } = string.Empty;
    public string RequiredSkillSummary { get; set; } = string.Empty;
    public double StoryPoints { get; set; }
    public double TopsisPriorityScore { get; set; }
    public string AssignedUserId { get; set; } = string.Empty;
    public string AssignedUserName { get; set; } = string.Empty;
    public int EstimatedHoursForUser { get; set; }
    public int UserHoursBefore { get; set; }
    public int UserHoursAfter { get; set; }
    public int UserMaxCapacity { get; set; }
    public double FinalSuitabilityScore { get; set; }
    public double SkillMatchScore { get; set; }
    public int ContextContinuityScore { get; set; }
    public string? ContextEvidenceTaskId { get; set; }
    public string ContextJustification { get; set; } = string.Empty;
    public List<CounterfactualCandidateDto> RunnerUps { get; set; } = [];
}

public sealed class UnassignedTaskNoticeDto
{
    public string TaskId { get; set; } = string.Empty;
    public string? IssueKey { get; set; }
    public string Title { get; set; } = string.Empty;
    public double TopsisPriorityScore { get; set; }
    public string Reason { get; set; } = string.Empty;
}

public sealed class MemberLoadSummaryDto
{
    public string UserId { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public int SprintCapacityHours { get; set; }
    public int HoursBefore { get; set; }
    public int AddedHours { get; set; }
    public int HoursAfter { get; set; }
    public int AvailableHoursBefore { get; set; }
    public double UtilizationPercent { get; set; }
    public int AssignedTaskCountAfter { get; set; }
}

public sealed class TaskMemberCellBreakdownDto
{
    public string TaskId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public bool HasRequiredSkill { get; set; }
    public int EstimatedHours { get; set; }
    public double PriorityComponent { get; set; }
    public double SkillMatchScore { get; set; }
    public double SkillComponent { get; set; }
    public int ContextContinuityScore { get; set; }
    public double ContextComponent { get; set; }
    public double FinalSuitabilityScore { get; set; }
    public long ScaledObjectiveWeight { get; set; }
    public string? MatchedContextTaskId { get; set; }
    public string ContextJustification { get; set; } = string.Empty;
}

public sealed class AlgorithmBaselineMetricsDto
{
    public string AlgorithmName { get; set; } = string.Empty;
    public int AssignedTasksCount { get; set; }
    public int TotalTasksCount { get; set; }
    public double TotalSuitabilityValue { get; set; }
    public double MaxMemberLoadPercent { get; set; }
    public double TeamLoadStdDevPercent { get; set; }
    public int SkillViolationCount { get; set; }
    public int CapacityViolationCount { get; set; }
    public double ConstraintViolationRatePercent { get; set; }
    public double SolveDurationMs { get; set; }
    public string SummaryVi { get; set; } = string.Empty;
}

public sealed class SolveAllocationResponseDto
{
    public string PlanId { get; set; } = string.Empty;
    public Guid ProjectId { get; set; }
    public Guid OrganizationId { get; set; }
    public Guid UserId { get; set; }
    public string Status { get; set; } = "pending"; // "pending" | "applied" | "cancelled"
    public bool IsDemoPreset { get; set; }
    public bool StagedInRedis { get; set; }
    public bool UsedLlmContextScoring { get; set; }
    public bool IsSuccess { get; set; }
    public string SolverStatus { get; set; } = string.Empty;
    public double SolveDurationMs { get; set; }
    public long ObjectiveValueZ { get; set; }
    public int MaxMemberLoadPercent { get; set; }
    public double TeamLoadStdDevPercent { get; set; }
    public double TotalSuitabilityValue { get; set; }
    public AllocationParametersDto AppliedParameters { get; set; } = new();
    public List<AllocationTaskPreviewDto> InputTasks { get; set; } = [];
    public List<AllocationMemberSnapshotDto> InputMembers { get; set; } = [];
    public List<TaskAssignmentAuditDto> Assignments { get; set; } = [];
    public List<UnassignedTaskNoticeDto> UnassignedBacklog { get; set; } = [];
    public List<MemberLoadSummaryDto> MemberLoads { get; set; } = [];
    public List<TaskMemberCellBreakdownDto> MatrixCells { get; set; } = [];
    public List<AlgorithmBaselineMetricsDto> BaselineComparisons { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class ApplyAllocationSelectionItemDto
{
    [Required]
    public Guid IssueId { get; set; }

    [Required]
    public Guid AssigneeUserId { get; set; }

    public string? OverrideReason { get; set; }
}

public sealed class ApplyAllocationRequestDto
{
    [Required]
    public string PlanId { get; set; } = string.Empty;

    [Required, MinLength(1)]
    public List<ApplyAllocationSelectionItemDto> Selections { get; set; } = [];
}

public sealed class ApplyAllocationResponseDto
{
    public bool Success { get; set; }
    public string? ErrorCode { get; set; }
    public string PlanId { get; set; } = string.Empty;
    public Guid RunId { get; set; }
    public int AppliedCount { get; set; }
    public int AcceptedAiCount { get; set; }
    public int OverriddenCount { get; set; }
    public string Message { get; set; } = string.Empty;
}

