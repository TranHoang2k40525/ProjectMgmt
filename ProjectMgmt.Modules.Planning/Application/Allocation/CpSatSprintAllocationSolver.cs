using System.Diagnostics;
using System.Globalization;
using Google.OrTools.Sat;
using Planning.Domain.Allocation;

namespace Planning.Application.Allocation;

public interface ICpSatSprintAllocationSolver
{
    AllocationPlanResult Solve(
        IReadOnlyList<AllocationTaskInput> tasks,
        IReadOnlyList<AllocationMemberInput> members,
        IReadOnlyList<TaskMemberCellBreakdown> precomputedMatrix,
        AllocationParameters? parameters = null);

    AllocationPlanResult SolveWithScorer(
        IReadOnlyList<AllocationTaskInput> tasks,
        IReadOnlyList<AllocationMemberInput> members,
        IReadOnlyDictionary<(string TaskId, string UserId), ContextContinuityScoreInput>? contextOverrides = null,
        AllocationParameters? parameters = null);

    IReadOnlyList<TaskMemberCellBreakdown> BuildSuitabilityMatrix(
        IReadOnlyList<AllocationTaskInput> tasks,
        IReadOnlyList<AllocationMemberInput> members,
        IReadOnlyDictionary<(string TaskId, string UserId), ContextContinuityScoreInput>? contextOverrides = null,
        AllocationParameters? parameters = null);

    (
        IReadOnlyList<AllocationTaskInput> Tasks,
        IReadOnlyList<AllocationMemberInput> Members,
        IReadOnlyList<TaskMemberCellBreakdown> PrecomputedMatrix,
        AllocationParameters Parameters
    ) GetGoldenHandCalcBenchmark();
}

/// <summary>
/// Bộ giải Điều phối Nhân sự Tối ưu Toàn cục bằng Google OR-Tools CP-SAT (Constraint Programming - Satisfiability).
/// Đảm bảo 0% vi phạm ràng buộc cứng (kỹ năng bắt buộc, quỹ giờ khả dụng, chống phân mảnh),
/// tuyến tính hóa cân bằng tải Min-Max L_max, đẩy việc dư sang UnassignedBacklog và xuất Counterfactual Audit Log.
/// </summary>
public sealed class CpSatSprintAllocationSolver(IGroundedSuitabilityScorer scorer) : ICpSatSprintAllocationSolver
{
    public IReadOnlyList<TaskMemberCellBreakdown> BuildSuitabilityMatrix(
        IReadOnlyList<AllocationTaskInput> tasks,
        IReadOnlyList<AllocationMemberInput> members,
        IReadOnlyDictionary<(string TaskId, string UserId), ContextContinuityScoreInput>? contextOverrides = null,
        AllocationParameters? parameters = null)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(members);

        var appliedParams = parameters ?? new AllocationParameters();
        var (alpha, beta, gamma) = appliedParams.NormalizedWeights();
        var cells = new List<TaskMemberCellBreakdown>(tasks.Count * members.Count);

        foreach (var task in tasks)
        {
            foreach (var member in members)
            {
                double skillScore = scorer.ComputeSkillMatchScore(task, member, out var hasRequiredSkill, out _);

                ContextContinuityScoreInput contextInfo;
                if (contextOverrides != null && contextOverrides.TryGetValue((task.TaskId, member.UserId), out var ov))
                {
                    contextInfo = scorer.VerifyAndNormalizeRubric(
                        task.TaskId,
                        member.UserId,
                        ov.RubricLevel,
                        ov.MatchedTaskId,
                        ov.JustificationSummary,
                        member.ActiveAndRecentTasks);
                }
                else
                {
                    contextInfo = scorer.ComputeDeterministicContext(task, member);
                }

                double prioComp = alpha * (Math.Clamp(task.TopsisPriorityScore, 0.0, 1.0) * 100.0);
                double skillComp = beta * skillScore;
                double contextComp = gamma * contextInfo.RubricScore;
                double suitability = Math.Round(prioComp + skillComp + contextComp, 2);

                double sp = Math.Max(0.5, task.StoryPoints);
                double velocity = Math.Max(0.5, member.HoursPerPointVelocity);
                int estHours = Math.Max(1, (int)Math.Ceiling(sp * velocity));

                cells.Add(new TaskMemberCellBreakdown(
                    TaskId: task.TaskId,
                    UserId: member.UserId,
                    HasRequiredSkill: !appliedParams.EnforceRequiredSkill || hasRequiredSkill,
                    EstimatedHours: estHours,
                    PriorityComponent: Math.Round(prioComp, 2),
                    SkillMatchScore: Math.Round(skillScore, 2),
                    SkillComponent: Math.Round(skillComp, 2),
                    ContextContinuityScore: contextInfo.RubricScore,
                    ContextComponent: Math.Round(contextComp, 2),
                    FinalSuitabilityScore: suitability,
                    ScaledObjectiveWeight: (long)Math.Round(suitability * 100.0),
                    MatchedContextTaskId: contextInfo.MatchedTaskId,
                    ContextJustification: contextInfo.JustificationSummary));
            }
        }

        return cells;
    }

    public AllocationPlanResult SolveWithScorer(
        IReadOnlyList<AllocationTaskInput> tasks,
        IReadOnlyList<AllocationMemberInput> members,
        IReadOnlyDictionary<(string TaskId, string UserId), ContextContinuityScoreInput>? contextOverrides = null,
        AllocationParameters? parameters = null)
    {
        var appliedParams = parameters ?? new AllocationParameters();
        var matrix = BuildSuitabilityMatrix(tasks, members, contextOverrides, appliedParams);
        return Solve(tasks, members, matrix, appliedParams);
    }

    public AllocationPlanResult Solve(
        IReadOnlyList<AllocationTaskInput> tasks,
        IReadOnlyList<AllocationMemberInput> members,
        IReadOnlyList<TaskMemberCellBreakdown> precomputedMatrix,
        AllocationParameters? parameters = null)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(precomputedMatrix);

        var appliedParams = parameters ?? new AllocationParameters();
        var sw = Stopwatch.StartNew();

        int numTasks = tasks.Count;
        int numMembers = members.Count;

        if (numTasks == 0 || numMembers == 0)
        {
            sw.Stop();
            var emptyUnassigned = tasks.Select(t => new UnassignedTaskNotice(
                t.TaskId,
                t.IssueKey,
                t.Title,
                t.TopsisPriorityScore,
                numMembers == 0 ? "Dự án chưa có thành viên khả dụng." : "Không có công việc cần điều phối.")).ToList();

            var emptyLoads = members.Select(m => new MemberLoadSummary(
                m.UserId,
                m.FullName,
                m.SprintCapacityHours,
                m.CurrentActiveHours,
                0,
                m.CurrentActiveHours,
                m.AvailableHours,
                m.SprintCapacityHours > 0 ? Math.Round(m.CurrentActiveHours * 100.0 / m.SprintCapacityHours, 2) : 0,
                m.CurrentActiveTaskCount)).ToList();

            return new AllocationPlanResult(
                true,
                "Optimal",
                Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                0,
                emptyLoads.Count > 0 ? (int)Math.Ceiling(emptyLoads.Max(l => l.UtilizationPercent)) : 0,
                0,
                0,
                appliedParams,
                [],
                emptyUnassigned,
                emptyLoads,
                precomputedMatrix,
                []);
        }

        var cellByKey = precomputedMatrix.ToDictionary(c => (c.TaskId, c.UserId));
        var model = new CpModel();
        var x = new BoolVar[numTasks, numMembers];
        var cellGrid = new TaskMemberCellBreakdown[numTasks, numMembers];

        // 1. Khởi tạo biến quyết định nhị phân x[t, m] và Ràng buộc cứng 1 (Kỹ năng bắt buộc)
        for (int t = 0; t < numTasks; t++)
        {
            for (int m = 0; m < numMembers; m++)
            {
                x[t, m] = model.NewBoolVar($"x_{t}_{m}");

                if (!cellByKey.TryGetValue((tasks[t].TaskId, members[m].UserId), out var cell))
                {
                    throw new InvalidOperationException($"Thiếu ô ma trận cho ({tasks[t].TaskId}, {members[m].UserId}).");
                }

                cellGrid[t, m] = cell;

                if (appliedParams.EnforceRequiredSkill && !cell.HasRequiredSkill)
                {
                    model.Add(x[t, m] == 0);
                }
            }
        }

        // 2. Ràng buộc cứng 2: Mỗi công việc giao cho tối đa 1 người (0 = đẩy lại Backlog, bảo đảm luôn khả thi)
        for (int t = 0; t < numTasks; t++)
        {
            var assignees = new List<ILiteral>(numMembers);
            for (int m = 0; m < numMembers; m++)
            {
                assignees.Add(x[t, m]);
            }
            model.Add(LinearExpr.Sum(assignees) <= 1);
        }

        // 3. Ràng buộc cứng 3 (Chống quá giờ), 4 (Chống phân mảnh) & 5 (Tuyến tính hóa Cân bằng tải Min-Max L_max)
        IntVar maxLoadPct = model.NewIntVar(0, 100, "L_max");

        for (int m = 0; m < numMembers; m++)
        {
            var member = members[m];
            var hoursTerms = new List<LinearExpr>(numTasks);
            var countTerms = new List<ILiteral>(numTasks);

            for (int t = 0; t < numTasks; t++)
            {
                hoursTerms.Add(x[t, m] * cellGrid[t, m].EstimatedHours);
                countTerms.Add(x[t, m]);
            }

            var addedHoursExpr = LinearExpr.Sum(hoursTerms);
            var addedCountExpr = LinearExpr.Sum(countTerms);

            // Chặn tuyệt đối không vượt quỹ giờ trống AvailableHours
            model.Add(addedHoursExpr <= member.AvailableHours);

            // Chống phân mảnh: tổng việc tối đa trên 1 người <= Max(K_max, việc đang ôm sẵn để không vô nghiệm nếu sẵn có nhiều)
            int remainingSlot = Math.Max(0, appliedParams.MaxTasksPerMember - member.CurrentActiveTaskCount);
            model.Add(addedCountExpr <= remainingSlot);

            // Tuyến tính hóa Min-Max: 100 * (Active + Added) <= L_max * EffectiveCapacity
            int effectiveCap = Math.Max(member.SprintCapacityHours, member.CurrentActiveHours);
            if (effectiveCap > 0)
            {
                model.Add((addedHoursExpr + member.CurrentActiveHours) * 100 <= maxLoadPct * effectiveCap);
            }
        }

        // 4. Hàm mục tiêu đa trọng số trên số nguyên Int64
        var objectiveTerms = new List<LinearExpr>(numTasks * numMembers);
        for (int t = 0; t < numTasks; t++)
        {
            for (int m = 0; m < numMembers; m++)
            {
                objectiveTerms.Add(x[t, m] * cellGrid[t, m].ScaledObjectiveWeight);
            }
        }

        long penalty = Math.Max(0, appliedParams.LoadBalancePenalty);
        model.Maximize(LinearExpr.Sum(objectiveTerms) - (maxLoadPct * penalty));

        // 5. Giải bằng CP-SAT (Deterministic worker count cho quy mô <= 80 để đảm bảo giải tay & test lặp lại ổn định 100%)
        int workers = numTasks <= 80 ? 1 : 4;
        var solver = new CpSolver
        {
            StringParameters = string.Format(
                CultureInfo.InvariantCulture,
                "max_time_in_seconds:{0}, num_search_workers:{1}",
                Math.Clamp(appliedParams.MaxTimeSeconds, 0.2, 30.0),
                workers)
        };

        CpSolverStatus status = solver.Solve(model);
        sw.Stop();

        if (status != CpSolverStatus.Optimal && status != CpSolverStatus.Feasible)
        {
            var failedBacklog = tasks.Select(t => new UnassignedTaskNotice(
                t.TaskId,
                t.IssueKey,
                t.Title,
                t.TopsisPriorityScore,
                $"Bộ giải CP-SAT không tìm được nghiệm hợp lệ ({status}).")).ToList();

            return new AllocationPlanResult(
                false,
                status.ToString(),
                Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                0,
                0,
                0,
                0,
                appliedParams,
                [],
                failedBacklog,
                [],
                precomputedMatrix,
                []);
        }

        // 6. Tính tải thực tế sau phân công cho từng thành viên
        var addedHoursByMember = new int[numMembers];
        var addedCountByMember = new int[numMembers];
        var chosenMemberByTask = new int[numTasks];
        Array.Fill(chosenMemberByTask, -1);

        for (int t = 0; t < numTasks; t++)
        {
            for (int m = 0; m < numMembers; m++)
            {
                if (solver.Value(x[t, m]) == 1)
                {
                    chosenMemberByTask[t] = m;
                    addedHoursByMember[m] += cellGrid[t, m].EstimatedHours;
                    addedCountByMember[m]++;
                    break;
                }
            }
        }

        var finalHoursByMember = new int[numMembers];
        var memberLoads = new List<MemberLoadSummary>(numMembers);
        for (int m = 0; m < numMembers; m++)
        {
            var member = members[m];
            finalHoursByMember[m] = member.CurrentActiveHours + addedHoursByMember[m];
            int denomCap = Math.Max(1, Math.Max(member.SprintCapacityHours, member.CurrentActiveHours));
            double utilPct = Math.Round(finalHoursByMember[m] * 100.0 / denomCap, 2);

            memberLoads.Add(new MemberLoadSummary(
                UserId: member.UserId,
                FullName: member.FullName,
                SprintCapacityHours: member.SprintCapacityHours,
                HoursBefore: member.CurrentActiveHours,
                AddedHours: addedHoursByMember[m],
                HoursAfter: finalHoursByMember[m],
                AvailableHoursBefore: member.AvailableHours,
                UtilizationPercent: utilPct,
                AssignedTaskCountAfter: member.CurrentActiveTaskCount + addedCountByMember[m]));
        }

        // 7. Trích xuất kết quả & Biên bản giải trình đối chứng (Counterfactual Audit Log)
        var assignments = new List<TaskAssignmentAudit>();
        var unassigned = new List<UnassignedTaskNotice>();
        double totalSuitabilityValue = 0.0;

        for (int t = 0; t < numTasks; t++)
        {
            var task = tasks[t];
            int chosenIdx = chosenMemberByTask[t];

            if (chosenIdx < 0)
            {
                bool anySkilled = Enumerable.Range(0, numMembers)
                    .Any(m => !appliedParams.EnforceRequiredSkill || cellGrid[t, m].HasRequiredSkill);

                string reason = !anySkilled
                    ? $"Không có thành viên nào đáp ứng kỹ năng bắt buộc ({FormatSkills(task.RequiredSkills)})."
                    : "Đội ngũ kỹ năng phù hợp đã dùng hết quỹ giờ khả dụng (AvailableHours) cho các việc ưu tiên/cân bằng tải tối ưu hơn.";

                unassigned.Add(new UnassignedTaskNotice(task.TaskId, task.IssueKey, task.Title, task.TopsisPriorityScore, reason));
                continue;
            }

            var chosen = members[chosenIdx];
            var chosenCell = cellGrid[t, chosenIdx];
            totalSuitabilityValue += chosenCell.FinalSuitabilityScore;

            var runnerUps = Enumerable.Range(0, numMembers)
                .Where(m => m != chosenIdx)
                .OrderByDescending(m => (!appliedParams.EnforceRequiredSkill || cellGrid[t, m].HasRequiredSkill) ? 1 : 0)
                .ThenByDescending(m => cellGrid[t, m].FinalSuitabilityScore)
                .Take(2)
                .Select(m =>
                {
                    var cand = members[m];
                    var candCell = cellGrid[t, m];
                    int projected = finalHoursByMember[m] + candCell.EstimatedHours;
                    int effectiveCap = Math.Max(cand.SprintCapacityHours, cand.CurrentActiveHours);
                    int candSlot = cand.CurrentActiveTaskCount + addedCountByMember[m];

                    string rejectionReason;
                    if (appliedParams.EnforceRequiredSkill && !candCell.HasRequiredSkill)
                    {
                        rejectionReason = $"Thiếu kỹ năng bắt buộc ({FormatSkills(task.RequiredSkills)}).";
                    }
                    else if (projected > cand.SprintCapacityHours)
                    {
                        rejectionReason = $"Vượt quỹ giờ tối đa nếu nhận thêm ({projected}h/{effectiveCap}h).";
                    }
                    else if (candSlot >= appliedParams.MaxTasksPerMember)
                    {
                        rejectionReason = $"Đã chạm trần {appliedParams.MaxTasksPerMember} công việc/người.";
                    }
                    else if (candCell.FinalSuitabilityScore > chosenCell.FinalSuitabilityScore)
                    {
                        rejectionReason = $"Điểm đơn lẻ cao hơn ({candCell.FinalSuitabilityScore:F2}) nhưng CP-SAT hoán đổi để nhường quỹ giờ cứu việc khác và giảm tải đỉnh L_max.";
                    }
                    else
                    {
                        rejectionReason = $"Điểm phù hợp thấp hơn ({candCell.FinalSuitabilityScore:F2} vs {chosenCell.FinalSuitabilityScore:F2}) hoặc tăng tải đỉnh L_max.";
                    }

                    return new CounterfactualCandidate(
                        cand.UserId,
                        cand.FullName,
                        candCell.FinalSuitabilityScore,
                        candCell.EstimatedHours,
                        projected,
                        cand.SprintCapacityHours,
                        rejectionReason);
                })
                .ToList();

            assignments.Add(new TaskAssignmentAudit(
                TaskId: task.TaskId,
                IssueKey: task.IssueKey,
                TaskTitle: task.Title,
                RequiredSkillSummary: FormatSkills(task.RequiredSkills),
                StoryPoints: task.StoryPoints,
                TopsisPriorityScore: task.TopsisPriorityScore,
                AssignedUserId: chosen.UserId,
                AssignedUserName: chosen.FullName,
                EstimatedHoursForUser: chosenCell.EstimatedHours,
                UserHoursBefore: chosen.CurrentActiveHours,
                UserHoursAfter: finalHoursByMember[chosenIdx],
                UserMaxCapacity: chosen.SprintCapacityHours,
                FinalSuitabilityScore: chosenCell.FinalSuitabilityScore,
                SkillMatchScore: chosenCell.SkillMatchScore,
                ContextContinuityScore: chosenCell.ContextContinuityScore,
                ContextEvidenceTaskId: chosenCell.MatchedContextTaskId,
                ContextJustification: chosenCell.ContextJustification,
                RunnerUps: runnerUps));
        }

        double stdDev = ComputeLoadStdDev(memberLoads.Select(l => l.UtilizationPercent).ToList());
        int lMaxSolved = (int)solver.Value(maxLoadPct);
        long zSolved = (long)Math.Round(solver.ObjectiveValue);
        double solveMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3);

        // 8. Chạy 2 Baseline đối chứng (Greedy có kiểm tra giờ vs Greedy/LLM ngây thơ không kiểm tra giờ)
        var cpSatMetrics = new AlgorithmBaselineMetrics(
            AlgorithmName: "CP-SAT (Google OR-Tools Min-Max)",
            AssignedTasksCount: assignments.Count,
            TotalTasksCount: numTasks,
            TotalSuitabilityValue: Math.Round(totalSuitabilityValue, 2),
            MaxMemberLoadPercent: lMaxSolved,
            TeamLoadStdDevPercent: stdDev,
            SkillViolationCount: 0,
            CapacityViolationCount: 0,
            ConstraintViolationRatePercent: 0.0,
            SolveDurationMs: solveMs,
            SummaryVi: $"Phân công tối ưu {assignments.Count}/{numTasks} việc, tổng giá trị {totalSuitabilityValue:F2}, 0% vi phạm ràng buộc, độ lệch chuẩn tải {stdDev:F2}%.");

        var greedyConstrained = RunGreedyConstrainedBaseline(tasks, members, cellGrid, appliedParams);
        var greedyNaive = RunGreedyNaiveUnconstrainedBaseline(tasks, members, cellGrid, appliedParams);

        return new AllocationPlanResult(
            IsSuccess: true,
            SolverStatus: status.ToString(),
            SolveDurationMs: solveMs,
            ObjectiveValueZ: zSolved,
            MaxMemberLoadPercent: lMaxSolved,
            TeamLoadStdDevPercent: stdDev,
            TotalSuitabilityValue: Math.Round(totalSuitabilityValue, 2),
            AppliedParameters: appliedParams,
            Assignments: assignments,
            UnassignedBacklog: unassigned,
            MemberLoads: memberLoads,
            MatrixCells: precomputedMatrix,
            BaselineComparisons: [cpSatMetrics, greedyConstrained, greedyNaive]);
    }

    public (
        IReadOnlyList<AllocationTaskInput> Tasks,
        IReadOnlyList<AllocationMemberInput> Members,
        IReadOnlyList<TaskMemberCellBreakdown> PrecomputedMatrix,
        AllocationParameters Parameters
    ) GetGoldenHandCalcBenchmark()
    {
        var parameters = new AllocationParameters(
            AlphaPriority: 0.45,
            BetaSkill: 0.35,
            GammaContext: 0.20,
            LoadBalancePenalty: 50,
            MaxTasksPerMember: 4,
            MaxTimeSeconds: 2.0,
            EnforceRequiredSkill: true);

        var members = new List<AllocationMemberInput>
        {
            new(
                UserId: "D1",
                FullName: "An (Backend Senior)",
                JobTitle: "Backend Senior",
                SeniorityLevel: "Senior",
                Roles: ["Developer"],
                Skills: new HashSet<string>(["Backend", "Database"], StringComparer.OrdinalIgnoreCase),
                SprintCapacityHours: 20,
                CurrentActiveHours: 4,
                CurrentActiveTaskCount: 1,
                HoursPerPointVelocity: 2.0,
                ActiveAndRecentTasks:
                [
                    new("OLD-1", "PM-01", "Dựng Auth JWT & User Table", "Auth", "InProgress", 4)
                ]),
            new(
                UserId: "D2",
                FullName: "Bình (Fullstack)",
                JobTitle: "Fullstack Developer",
                SeniorityLevel: "Senior",
                Roles: ["Developer"],
                Skills: new HashSet<string>(["Backend", "Frontend"], StringComparer.OrdinalIgnoreCase),
                SprintCapacityHours: 20,
                CurrentActiveHours: 0,
                CurrentActiveTaskCount: 0,
                HoursPerPointVelocity: 2.0,
                ActiveAndRecentTasks:
                [
                    new("OLD-2", "PM-02", "Khung Dashboard Backlog Angular", "Backlog", "Done", 0)
                ]),
            new(
                UserId: "D3",
                FullName: "Chi (Frontend & QA)",
                JobTitle: "QA / Frontend Engineer",
                SeniorityLevel: "Middle",
                Roles: ["QA Engineer"],
                Skills: new HashSet<string>(["Frontend", "QA"], StringComparer.OrdinalIgnoreCase),
                SprintCapacityHours: 16,
                CurrentActiveHours: 4,
                CurrentActiveTaskCount: 1,
                HoursPerPointVelocity: 2.0,
                ActiveAndRecentTasks:
                [
                    new("OLD-3", "PM-03", "Kiểm thử E2E luồng Đăng nhập", "QA", "InProgress", 4)
                ])
        };

        var tasks = new List<AllocationTaskInput>
        {
            new("T1", "DEMO-1", "API Bảo mật JWT & Refresh Token", "Backend auth API", "Task", "Auth", ["Backend"], 5, 0.90),
            new("T2", "DEMO-2", "Tối ưu truy vấn & Migration MySQL", "Database query", "Task", "CoreDB", ["Backend"], 5, 0.80),
            new("T3", "DEMO-3", "Giao diện Bảng Kanban kéo thả", "Frontend board UI", "Story", "Backlog", ["Frontend"], 3, 0.70),
            new("T4", "DEMO-4", "Viết bộ Test E2E luồng thanh toán", "QA Playwright suite", "Task", "QA", ["QA"], 3, 0.60),
            new("T5", "DEMO-5", "API Đồng bộ Webhook Real-time", "Backend webhook sync", "Task", "Realtime", ["Backend"], 5, 0.40)
        };

        // Ma trận giải tay cố định số tròn để người trình bày nhẩm trực tiếp trên bảng khớp 100% phần mềm:
        // W_{i,j} = 0.45*(100*P_i) + 0.35*Skill_{i,j} + 0.20*Context_{i,j}
        TaskMemberCellBreakdown Cell(string tid, string uid, bool hasSkill, int hours, double pScore, double skill, int ctx, string? ctxId, string ctxNote)
        {
            double pComp = Math.Round(0.45 * (pScore * 100.0), 2);
            double sComp = Math.Round(0.35 * skill, 2);
            double cComp = Math.Round(0.20 * ctx, 2);
            double total = Math.Round(pComp + sComp + cComp, 2);
            return new TaskMemberCellBreakdown(
                tid, uid, hasSkill, hours, pComp, skill, sComp, ctx, cComp, total,
                (long)Math.Round(total * 100.0), ctxId, ctxNote);
        }

        var matrix = new List<TaskMemberCellBreakdown>
        {
            // T1 (P=0.90 -> 40.50, 5 SP -> 10h)
            Cell("T1", "D1", true,  10, 0.90, 90, 100, "OLD-1", "Cùng phân hệ Auth & bảng User (100đ)"),
            Cell("T1", "D2", true,  10, 0.90, 70, 30,  "OLD-2", "Cùng tầng phát triển ứng dụng (30đ)"),
            Cell("T1", "D3", false, 10, 0.90, 0,  0,   null,    "Không có kỹ năng Backend (chặn cứng)"),

            // T2 (P=0.80 -> 36.00, 5 SP -> 10h)
            Cell("T2", "D1", true,  10, 0.80, 80, 70,  "OLD-1", "Cùng chuyên môn xử lý DB lõi (70đ)"),
            Cell("T2", "D2", true,  10, 0.80, 75, 30,  "OLD-2", "Cùng tầng phát triển ứng dụng (30đ)"),
            Cell("T2", "D3", false, 10, 0.80, 0,  0,   null,    "Không có kỹ năng Backend (chặn cứng)"),

            // T3 (P=0.70 -> 31.50, 3 SP -> 6h)
            Cell("T3", "D1", false, 6,  0.70, 0,  0,   null,    "Không có kỹ năng Frontend (chặn cứng)"),
            Cell("T3", "D2", true,  6,  0.70, 90, 70,  "OLD-2", "Cùng phân hệ Backlog Frontend (70đ)"),
            Cell("T3", "D3", true,  6,  0.70, 70, 30,  "OLD-3", "Cùng tầng giao diện/kiểm thử UI (30đ)"),

            // T4 (P=0.60 -> 27.00, 3 SP -> 6h)
            Cell("T4", "D1", false, 6,  0.60, 0,  0,   null,    "Không có kỹ năng QA (chặn cứng)"),
            Cell("T4", "D2", false, 6,  0.60, 0,  0,   null,    "Không có kỹ năng QA (chặn cứng)"),
            Cell("T4", "D3", true,  6,  0.60, 90, 70,  "OLD-3", "Cùng quy trình E2E QA (70đ)"),

            // T5 (P=0.40 -> 18.00, 5 SP -> 10h)
            Cell("T5", "D1", true,  10, 0.40, 80, 30,  "OLD-1", "Cùng tầng Backend API (30đ)"),
            Cell("T5", "D2", true,  10, 0.40, 70, 30,  "OLD-2", "Cùng tầng phát triển ứng dụng (30đ)"),
            Cell("T5", "D3", false, 10, 0.40, 0,  0,   null,    "Không có kỹ năng Backend (chặn cứng)")
        };

        return (tasks, members, matrix, parameters);
    }

    private static AlgorithmBaselineMetrics RunGreedyConstrainedBaseline(
        IReadOnlyList<AllocationTaskInput> tasks,
        IReadOnlyList<AllocationMemberInput> members,
        TaskMemberCellBreakdown[,] cellGrid,
        AllocationParameters parameters)
    {
        var sw = Stopwatch.StartNew();
        var remHours = members.Select(m => m.AvailableHours).ToArray();
        var taskCounts = members.Select(m => m.CurrentActiveTaskCount).ToArray();
        var usedHours = members.Select(m => m.CurrentActiveHours).ToArray();

        int assignedCount = 0;
        double totalValue = 0.0;

        // Duyệt tuần tự theo độ ưu tiên TOPSIS giảm dần và chọn người có Suitability cao nhất còn đủ giờ & slot
        var orderedTaskIndices = Enumerable.Range(0, tasks.Count)
            .OrderByDescending(t => tasks[t].TopsisPriorityScore)
            .ToList();

        foreach (int t in orderedTaskIndices)
        {
            int bestM = -1;
            double bestScore = -1.0;

            for (int m = 0; m < members.Count; m++)
            {
                var cell = cellGrid[t, m];
                if (parameters.EnforceRequiredSkill && !cell.HasRequiredSkill) continue;
                if (cell.EstimatedHours > remHours[m]) continue;
                if (taskCounts[m] >= parameters.MaxTasksPerMember) continue;

                if (cell.FinalSuitabilityScore > bestScore)
                {
                    bestScore = cell.FinalSuitabilityScore;
                    bestM = m;
                }
            }

            if (bestM >= 0)
            {
                remHours[bestM] -= cellGrid[t, bestM].EstimatedHours;
                usedHours[bestM] += cellGrid[t, bestM].EstimatedHours;
                taskCounts[bestM]++;
                assignedCount++;
                totalValue += bestScore;
            }
        }

        sw.Stop();
        var loads = Enumerable.Range(0, members.Count)
            .Select(m =>
            {
                int cap = Math.Max(1, Math.Max(members[m].SprintCapacityHours, members[m].CurrentActiveHours));
                return Math.Round(usedHours[m] * 100.0 / cap, 2);
            })
            .ToList();

        double maxLoad = loads.Count > 0 ? loads.Max() : 0;
        double stdDev = ComputeLoadStdDev(loads);

        return new AlgorithmBaselineMetrics(
            AlgorithmName: "Greedy Có Ràng buộc (Tham lam tuần tự)",
            AssignedTasksCount: assignedCount,
            TotalTasksCount: tasks.Count,
            TotalSuitabilityValue: Math.Round(totalValue, 2),
            MaxMemberLoadPercent: Math.Round(maxLoad, 2),
            TeamLoadStdDevPercent: stdDev,
            SkillViolationCount: 0,
            CapacityViolationCount: 0,
            ConstraintViolationRatePercent: 0.0,
            SolveDurationMs: Math.Round(sw.Elapsed.TotalMilliseconds, 3),
            SummaryVi: $"Xếp được {assignedCount}/{tasks.Count} việc (tổng {totalValue:F2}); dễ bị nghẽn cục bộ nên bỏ lỡ việc phía sau.");
    }

    private static AlgorithmBaselineMetrics RunGreedyNaiveUnconstrainedBaseline(
        IReadOnlyList<AllocationTaskInput> tasks,
        IReadOnlyList<AllocationMemberInput> members,
        TaskMemberCellBreakdown[,] cellGrid,
        AllocationParameters parameters)
    {
        var sw = Stopwatch.StartNew();
        var usedHours = members.Select(m => m.CurrentActiveHours).ToArray();
        int assignedCount = 0;
        double totalValue = 0.0;
        int skillViolations = 0;

        for (int t = 0; t < tasks.Count; t++)
        {
            int bestM = Enumerable.Range(0, members.Count)
                .OrderByDescending(m => cellGrid[t, m].FinalSuitabilityScore)
                .First();

            if (parameters.EnforceRequiredSkill && !cellGrid[t, bestM].HasRequiredSkill)
            {
                skillViolations++;
            }

            usedHours[bestM] += cellGrid[t, bestM].EstimatedHours;
            assignedCount++;
            totalValue += cellGrid[t, bestM].FinalSuitabilityScore;
        }

        sw.Stop();

        var loads = Enumerable.Range(0, members.Count)
            .Select(m =>
            {
                int cap = Math.Max(1, Math.Max(members[m].SprintCapacityHours, members[m].CurrentActiveHours));
                return Math.Round(usedHours[m] * 100.0 / cap, 2);
            })
            .ToList();

        int capacityViolations = Enumerable.Range(0, members.Count)
            .Count(m => usedHours[m] > members[m].SprintCapacityHours);
        int totalEvents = Math.Max(1, tasks.Count + members.Count);
        double violationRate = Math.Round((skillViolations + capacityViolations) * 100.0 / totalEvents, 1);

        return new AlgorithmBaselineMetrics(
            AlgorithmName: "Naive Top-Score (Không kiểm soát tải giờ)",
            AssignedTasksCount: assignedCount,
            TotalTasksCount: tasks.Count,
            TotalSuitabilityValue: Math.Round(totalValue, 2),
            MaxMemberLoadPercent: Math.Round(loads.Count > 0 ? loads.Max() : 0, 2),
            TeamLoadStdDevPercent: ComputeLoadStdDev(loads),
            SkillViolationCount: skillViolations,
            CapacityViolationCount: capacityViolations,
            ConstraintViolationRatePercent: violationRate,
            SolveDurationMs: Math.Round(sw.Elapsed.TotalMilliseconds, 3),
            SummaryVi: $"Gán {capacityViolations} thành viên bị quá tải > 100% quỹ giờ và {skillViolations} việc sai kỹ năng (tỉ lệ vi phạm {violationRate:F1}%).");
    }

    private static double ComputeLoadStdDev(IReadOnlyList<double> loads)
    {
        if (loads.Count == 0) return 0.0;
        double avg = loads.Average();
        return Math.Round(Math.Sqrt(loads.Average(v => Math.Pow(v - avg, 2))), 2);
    }

    private static string FormatSkills(IReadOnlyList<string> skills) =>
        skills.Count == 0 ? "Linh hoạt" : string.Join(", ", skills);
}
