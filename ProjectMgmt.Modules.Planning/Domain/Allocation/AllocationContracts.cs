namespace Planning.Domain.Allocation;

/// <summary>
/// Tham số mô hình tối ưu điều phối nhân sự CP-SAT (OR-Tools).
/// Mặc định tổng alpha + beta + gamma = 1.0 (tự chuẩn hóa khi người dùng tùy chỉnh).
/// </summary>
public sealed record AllocationParameters(
    double AlphaPriority = 0.45,
    double BetaSkill = 0.35,
    double GammaContext = 0.20,
    long LoadBalancePenalty = 50,
    int MaxTasksPerMember = 6,
    double MaxTimeSeconds = 2.0,
    bool EnforceRequiredSkill = true)
{
    public (double Alpha, double Beta, double Gamma) NormalizedWeights()
    {
        var a = Math.Max(0.0, AlphaPriority);
        var b = Math.Max(0.0, BetaSkill);
        var g = Math.Max(0.0, GammaContext);
        var sum = a + b + g;
        if (sum <= 1e-9)
        {
            return (0.45, 0.35, 0.20);
        }

        return (a / sum, b / sum, g / sum);
    }
}

/// <summary>
/// Công việc đầu vào cho bài toán Điều phối Nhân sự (kết nối đầu ra P_i từ BWM+TOPSIS và SP từ Backlog/Sprint).
/// </summary>
public sealed record AllocationTaskInput(
    string TaskId,
    string? IssueKey,
    string Title,
    string? Description,
    string? IssueType,
    string? ModuleName,
    IReadOnlyList<string> RequiredSkills,
    double StoryPoints,
    double TopsisPriorityScore);

/// <summary>
/// Công việc đang thực thi hoặc vừa hoàn thành gần đây của nhân sự (làm căn cứ kiểm chứng Context Continuity).
/// </summary>
public sealed record AllocationMemberActiveTask(
    string TaskId,
    string? IssueKey,
    string Title,
    string? ModuleName,
    string Status,
    double RemainingHours);

/// <summary>
/// Snapshot năng lực & quỹ giờ thực tế của nhân sự tại thời điểm lập kế hoạch.
/// </summary>
public sealed record AllocationMemberInput(
    string UserId,
    string FullName,
    string? JobTitle,
    string? SeniorityLevel,
    IReadOnlyList<string> Roles,
    IReadOnlySet<string> Skills,
    int SprintCapacityHours,
    int CurrentActiveHours,
    int CurrentActiveTaskCount,
    double HoursPerPointVelocity,
    IReadOnlyList<AllocationMemberActiveTask> ActiveAndRecentTasks)
{
    public int AvailableHours => Math.Max(0, SprintCapacityHours - CurrentActiveHours);
}

/// <summary>
/// Điểm mạch ngữ cảnh theo Rubric cứng 4 mức (0 / 30 / 70 / 100) kèm kiểm chứng ID có thật.
/// </summary>
public sealed record ContextContinuityScoreInput(
    string TaskId,
    string UserId,
    int RubricLevel,
    int RubricScore,
    string? MatchedTaskId,
    string JustificationSummary,
    bool WasVerifiedAgainstMemberHistory);

/// <summary>
/// Chi tiết tính toán tại một ô (Task i, Member j) phục vụ đối chiếu giải tay và hậu kiểm.
/// </summary>
public sealed record TaskMemberCellBreakdown(
    string TaskId,
    string UserId,
    bool HasRequiredSkill,
    int EstimatedHours,
    double PriorityComponent,
    double SkillMatchScore,
    double SkillComponent,
    int ContextContinuityScore,
    double ContextComponent,
    double FinalSuitabilityScore,
    long ScaledObjectiveWeight,
    string? MatchedContextTaskId,
    string ContextJustification);

/// <summary>
/// Ứng viên đối chứng (Runner-up) kèm lý do không được CP-SAT chọn làm phương án tối ưu.
/// </summary>
public sealed record CounterfactualCandidate(
    string UserId,
    string UserName,
    double SuitabilityScore,
    int EstimatedHoursForUser,
    int ProjectedTotalHours,
    int MaxCapacity,
    string RejectionReason);

/// <summary>
/// Kết quả phân công tối ưu cho 1 công việc kèm biên bản giải trình đối chứng.
/// </summary>
public sealed record TaskAssignmentAudit(
    string TaskId,
    string? IssueKey,
    string TaskTitle,
    string RequiredSkillSummary,
    double StoryPoints,
    double TopsisPriorityScore,
    string AssignedUserId,
    string AssignedUserName,
    int EstimatedHoursForUser,
    int UserHoursBefore,
    int UserHoursAfter,
    int UserMaxCapacity,
    double FinalSuitabilityScore,
    double SkillMatchScore,
    int ContextContinuityScore,
    string? ContextEvidenceTaskId,
    string ContextJustification,
    IReadOnlyList<CounterfactualCandidate> RunnerUps);

/// <summary>
/// Công việc chưa thể xếp vào Sprint do thiếu quỹ giờ hoặc thiếu kỹ năng bắt buộc, đẩy về Backlog an toàn.
/// </summary>
public sealed record UnassignedTaskNotice(
    string TaskId,
    string? IssueKey,
    string Title,
    double TopsisPriorityScore,
    string Reason);

/// <summary>
/// Tổng hợp tải công việc trước và sau phân bổ của từng thành viên.
/// </summary>
public sealed record MemberLoadSummary(
    string UserId,
    string FullName,
    int SprintCapacityHours,
    int HoursBefore,
    int AddedHours,
    int HoursAfter,
    int AvailableHoursBefore,
    double UtilizationPercent,
    int AssignedTaskCountAfter);

/// <summary>
/// Bảng chỉ số đối chứng giữa các chiến lược điều phối (CP-SAT Min-Max vs Greedy Baseline).
/// </summary>
public sealed record AlgorithmBaselineMetrics(
    string AlgorithmName,
    int AssignedTasksCount,
    int TotalTasksCount,
    double TotalSuitabilityValue,
    double MaxMemberLoadPercent,
    double TeamLoadStdDevPercent,
    int SkillViolationCount,
    int CapacityViolationCount,
    double ConstraintViolationRatePercent,
    double SolveDurationMs,
    string SummaryVi);

/// <summary>
/// Bộ nghiệm hoàn chỉnh của bài toán Điều phối Nhân sự CP-SAT.
/// </summary>
public sealed record AllocationPlanResult(
    bool IsSuccess,
    string SolverStatus,
    double SolveDurationMs,
    long ObjectiveValueZ,
    int MaxMemberLoadPercent,
    double TeamLoadStdDevPercent,
    double TotalSuitabilityValue,
    AllocationParameters AppliedParameters,
    IReadOnlyList<TaskAssignmentAudit> Assignments,
    IReadOnlyList<UnassignedTaskNotice> UnassignedBacklog,
    IReadOnlyList<MemberLoadSummary> MemberLoads,
    IReadOnlyList<TaskMemberCellBreakdown> MatrixCells,
    IReadOnlyList<AlgorithmBaselineMetrics> BaselineComparisons);

