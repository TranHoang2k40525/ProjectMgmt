using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Planning.Domain.Allocation;

namespace Planning.Application.Allocation;

public interface IGroundedSuitabilityScorer
{
    double ComputeSkillMatchScore(
        AllocationTaskInput task,
        AllocationMemberInput member,
        out bool hasRequiredSkill,
        out IReadOnlyList<string> missingSkills);

    ContextContinuityScoreInput VerifyAndNormalizeRubric(
        string taskId,
        string userId,
        int rawLevel,
        string? matchedTaskId,
        string? justification,
        IReadOnlyList<AllocationMemberActiveTask> memberHistory);

    ContextContinuityScoreInput ComputeDeterministicContext(
        AllocationTaskInput task,
        AllocationMemberInput member);
}

/// <summary>
/// Bộ chấm điểm phù hợp có kiểm chứng (Grounded Suitability Scorer):
/// - Tính SkillMatch dựa trên kỹ năng bắt buộc, vai trò và tương đồng Cosine giữa văn bản Task với hồ sơ + 10 task lịch sử.
/// - Kiểm chứng Rubric Ngữ cảnh 4 mức (0 / 30 / 70 / 100): bắt buộc MatchedTaskId tồn tại thật trong lịch sử member.
/// </summary>
public sealed partial class GroundedSuitabilityScorer : IGroundedSuitabilityScorer
{
    private static readonly Dictionary<string, string[]> SkillAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Backend"] = ["backend", "back-end", "c#", ".net", "dotnet", "asp.net", "api", "rest", "sql", "mysql", "database", "redis", "microservice", "server", "ef core", "auth", "jwt"],
        ["Frontend"] = ["frontend", "front-end", "angular", "react", "vue", "typescript", "javascript", "html", "css", "scss", "tailwind", "ui", "ux", "component", "modal", "dashboard"],
        ["QA"] = ["qa", "qc", "tester", "test", "testing", "playwright", "xunit", "vitest", "selenium", "e2e", "regression", "kiểm thử", "test case", "uat"],
        ["Database"] = ["database", "db", "sql", "mysql", "schema", "migration", "index", "query", "stored procedure", "trigger", "redis", "cơ sở dữ liệu"],
        ["DevOps"] = ["devops", "docker", "kubernetes", "k8s", "ci/cd", "github actions", "iis", "nginx", "deploy", "pipeline", "terraform"],
        ["Design"] = ["design", "figma", "wireframe", "mockup", "prototype", "ui/ux", "thiết kế giao diện"]
    };

    public double ComputeSkillMatchScore(
        AllocationTaskInput task,
        AllocationMemberInput member,
        out bool hasRequiredSkill,
        out IReadOnlyList<string> missingSkills)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(member);

        var isViewerOnly = member.Roles.Count > 0 &&
            member.Roles.All(r => r.Contains("Viewer", StringComparison.OrdinalIgnoreCase));

        var missing = new List<string>();
        var required = task.RequiredSkills
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var memberSkillsLower = member.Skills
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => NormalizeToken(s))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (required.Count == 0)
        {
            hasRequiredSkill = !isViewerOnly;
        }
        else
        {
            foreach (var req in required)
            {
                if (!MemberSatisfiesSkill(req, memberSkillsLower, member.JobTitle, member.Roles))
                {
                    missing.Add(req);
                }
            }
            hasRequiredSkill = missing.Count == 0 && !isViewerOnly;
        }

        missingSkills = missing;

        // Xây dựng túi từ có trọng số TF cho Vector Task và Vector Lịch sử + Hồ sơ Nhân sự
        var taskText = $"{task.Title} {task.Description} {task.ModuleName} {task.IssueType} {string.Join(' ', required)}";
        var historyText = string.Join(' ', member.ActiveAndRecentTasks.Take(10).Select(t => $"{t.Title} {t.ModuleName}"));
        var memberText = $"{string.Join(' ', member.Skills)} {member.JobTitle} {member.SeniorityLevel} {string.Join(' ', member.Roles)} {historyText}";

        var taskVec = BuildFrequencyVector(taskText);
        var memberVec = BuildFrequencyVector(memberText);
        var cosine = ComputeCosineSimilarity(taskVec, memberVec); // [0, 1]

        // Nếu khớp kỹ năng bắt buộc, kết hợp độ khớp trực tiếp và tương đồng vector lịch sử
        double matchedRatio = required.Count > 0
            ? (double)(required.Count - missing.Count) / required.Count
            : (hasRequiredSkill ? 0.80 : 0.0);

        double baseScore = required.Count > 0
            ? (matchedRatio * 68.0) + (cosine * 32.0)
            : 48.0 + (cosine * 50.0);

        if (isViewerOnly)
        {
            baseScore = Math.Min(baseScore, 15.0);
        }
        else if (hasRequiredSkill && required.Count > 0)
        {
            baseScore = Math.Clamp(baseScore, 65.0, 99.0);
        }

        return Math.Round(Math.Clamp(baseScore, 0.0, 100.0), 2);
    }

    public ContextContinuityScoreInput VerifyAndNormalizeRubric(
        string taskId,
        string userId,
        int rawLevel,
        string? matchedTaskId,
        string? justification,
        IReadOnlyList<AllocationMemberActiveTask> memberHistory)
    {
        var boundedLevel = rawLevel is >= 0 and <= 3 ? rawLevel : 0;
        if (boundedLevel == 0)
        {
            return new ContextContinuityScoreInput(
                taskId,
                userId,
                RubricLevel: 0,
                RubricScore: 0,
                MatchedTaskId: null,
                JustificationSummary: string.IsNullOrWhiteSpace(justification)
                    ? "Không có liên hệ ngữ cảnh trực tiếp với các việc hiện tại."
                    : justification.Trim(),
                WasVerifiedAgainstMemberHistory: true);
        }

        var matched = !string.IsNullOrWhiteSpace(matchedTaskId)
            ? memberHistory.FirstOrDefault(h =>
                h.TaskId.Equals(matchedTaskId.Trim(), StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(h.IssueKey) && h.IssueKey.Equals(matchedTaskId.Trim(), StringComparison.OrdinalIgnoreCase)))
            : null;

        if (matched == null)
        {
            // Chốt chặn chống ảo giác: AI hoặc dữ liệu ngoài khai ID công việc không thuộc nhân sự -> ép về 0 điểm
            return new ContextContinuityScoreInput(
                taskId,
                userId,
                RubricLevel: 0,
                RubricScore: 0,
                MatchedTaskId: null,
                JustificationSummary: "Không xác thực được mã công việc tham chiếu trong lịch sử nhân sự (ép về 0 để chống ảo giác).",
                WasVerifiedAgainstMemberHistory: false);
        }

        int score = MapRubricLevelToScore(boundedLevel);
        return new ContextContinuityScoreInput(
            taskId,
            userId,
            RubricLevel: boundedLevel,
            RubricScore: score,
            MatchedTaskId: matched.TaskId,
            JustificationSummary: string.IsNullOrWhiteSpace(justification)
                ? $"Liên kết ngữ cảnh mức {boundedLevel} ({score} điểm) với {matched.IssueKey ?? matched.TaskId}: {matched.Title}."
                : justification.Trim(),
            WasVerifiedAgainstMemberHistory: true);
    }

    public ContextContinuityScoreInput ComputeDeterministicContext(
        AllocationTaskInput task,
        AllocationMemberInput member)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(member);

        if (member.ActiveAndRecentTasks.Count == 0)
        {
            return new ContextContinuityScoreInput(
                task.TaskId,
                member.UserId,
                0,
                0,
                null,
                "Thành viên chưa có công việc lịch sử/đang làm trong Sprint (Cold-Start).",
                WasVerifiedAgainstMemberHistory: true);
        }

        var taskVec = BuildFrequencyVector($"{task.Title} {task.Description} {task.ModuleName}");
        AllocationMemberActiveTask? bestHist = null;
        double bestSim = -1;
        int bestLevel = 0;

        foreach (var hist in member.ActiveAndRecentTasks)
        {
            var histVec = BuildFrequencyVector($"{hist.Title} {hist.ModuleName}");
            var sim = ComputeCosineSimilarity(taskVec, histVec);
            bool sameModule = !string.IsNullOrWhiteSpace(task.ModuleName)
                && !string.IsNullOrWhiteSpace(hist.ModuleName)
                && task.ModuleName.Equals(hist.ModuleName, StringComparison.OrdinalIgnoreCase);

            int candidateLevel = 0;
            if (sameModule && sim >= 0.40) candidateLevel = 3;
            else if (sameModule || sim >= 0.35) candidateLevel = 2;
            else if (sim >= 0.15) candidateLevel = 1;

            if (candidateLevel > bestLevel || (candidateLevel == bestLevel && sim > bestSim))
            {
                bestLevel = candidateLevel;
                bestSim = sim;
                bestHist = hist;
            }
        }

        if (bestLevel == 0 || bestHist == null)
        {
            return new ContextContinuityScoreInput(
                task.TaskId,
                member.UserId,
                0,
                0,
                null,
                "Khác phân hệ nghiệp vụ với các công việc gần đây.",
                WasVerifiedAgainstMemberHistory: true);
        }

        int score = MapRubricLevelToScore(bestLevel);
        string refLabel = bestHist.IssueKey ?? bestHist.TaskId;
        string summary = bestLevel switch
        {
            3 => $"Cùng luồng nghiệp vụ/bảng dữ liệu trực tiếp với {refLabel} ({bestHist.Title}).",
            2 => $"Thuộc cùng phân hệ chuyên môn với {refLabel} ({bestHist.Title}).",
            _ => $"Cùng tầng kỹ thuật liên quan tới {refLabel} ({bestHist.Title})."
        };

        return new ContextContinuityScoreInput(
            task.TaskId,
            member.UserId,
            bestLevel,
            score,
            bestHist.TaskId,
            summary,
            WasVerifiedAgainstMemberHistory: true);
    }

    public static int MapRubricLevelToScore(int level) => level switch
    {
        3 => 100,
        2 => 70,
        1 => 30,
        _ => 0
    };

    private static bool MemberSatisfiesSkill(
        string requiredSkill,
        HashSet<string> memberSkillsNormalized,
        string? jobTitle,
        IReadOnlyList<string> roles)
    {
        var normReq = NormalizeToken(requiredSkill);
        if (memberSkillsNormalized.Contains(normReq))
        {
            return true;
        }

        foreach (var mSkill in memberSkillsNormalized)
        {
            if (mSkill.Contains(normReq, StringComparison.OrdinalIgnoreCase) ||
                normReq.Contains(mSkill, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var jobAndRoles = NormalizeToken($"{jobTitle} {string.Join(' ', roles)}");
        if (!string.IsNullOrEmpty(normReq) && ContainsWholeWord(jobAndRoles, normReq))
        {
            return true;
        }

        if (SkillAliases.TryGetValue(requiredSkill.Trim(), out var aliases))
        {
            var combinedMemberText = $"{string.Join(' ', memberSkillsNormalized)} {jobAndRoles}";
            return aliases.Any(alias => ContainsWholeWord(combinedMemberText, NormalizeToken(alias)));
        }

        return false;
    }

    private static bool ContainsWholeWord(string haystack, string needle)
    {
        if (string.IsNullOrWhiteSpace(haystack) || string.IsNullOrWhiteSpace(needle)) return false;
        var idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool leftOk = idx == 0 || !char.IsLetterOrDigit(haystack[idx - 1]);
            int afterIdx = idx + needle.Length;
            bool rightOk = afterIdx >= haystack.Length || !char.IsLetterOrDigit(haystack[afterIdx]);
            if (leftOk && rightOk) return true;
            idx += needle.Length;
        }
        return false;
    }

    private static Dictionary<string, double> BuildFrequencyVector(string text)
    {
        var vec = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) return vec;

        var normalized = NormalizeToken(text);
        foreach (Match match in WordRegex().Matches(normalized))
        {
            var token = match.Value;
            if (token.Length < 2) continue;
            vec[token] = vec.GetValueOrDefault(token) + 1.0;
        }
        return vec;
    }

    private static double ComputeCosineSimilarity(
        Dictionary<string, double> a,
        Dictionary<string, double> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0.0;

        double dot = 0.0;
        double normA = 0.0;
        double normB = 0.0;

        foreach (var kv in a)
        {
            normA += kv.Value * kv.Value;
            if (b.TryGetValue(kv.Key, out var bv))
            {
                dot += kv.Value * bv;
            }
        }

        foreach (var kv in b)
        {
            normB += kv.Value * kv.Value;
        }

        double denom = Math.Sqrt(normA) * Math.Sqrt(normB);
        return denom > 1e-12 ? Math.Clamp(dot / denom, 0.0, 1.0) : 0.0;
    }

    private static string NormalizeToken(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var decomposed = input.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch == 'đ' ? 'd' : ch);
            }
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    [GeneratedRegex(@"[\p{L}\p{N}#\+\.]+")]
    private static partial Regex WordRegex();
}

