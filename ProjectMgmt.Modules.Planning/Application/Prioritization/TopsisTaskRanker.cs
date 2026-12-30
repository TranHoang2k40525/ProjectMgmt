using System.Diagnostics;
using Planning.Domain.Prioritization;

namespace Planning.Application.Prioritization;

public interface ITopsisTaskRanker
{
    TopsisRankingResult Rank(
        IReadOnlyList<TopsisTaskInput> tasks,
        BwmWeightsResult weightsResult);

    TopsisRankingResult Rank(
        IReadOnlyList<TopsisTaskInput> tasks,
        BwmCriteriaWeightsRequest? bwmRequest = null);

    double ComputeKendallsTau(
        IReadOnlyList<string> orderedTaskIdsA,
        IReadOnlyList<string> orderedTaskIdsB);

    IReadOnlyList<(string TaskId, double WsjfScore, int Rank)> ComputeWsjfBaseline(
        IReadOnlyList<TopsisTaskInput> tasks,
        IReadOnlyDictionary<string, double> weights);

    string MapScoreToCanonicalPriority(double topsisScore);
}

/// <summary>
/// Bộ xếp hạng đa tiêu chí TOPSIS (Hwang &amp; Yoon, 1981) sử dụng chuẩn hóa Vector và khoảng cách Euclid,
/// hỗ trợ xử lý đầy đủ các trường hợp biên và đối chứng độ ổn định Kendall's tau với WSJF.
/// </summary>
public sealed class TopsisTaskRanker(IBwmWeightSolver bwmSolver) : ITopsisTaskRanker
{
    private const double Eps = 1e-12;

    public TopsisRankingResult Rank(
        IReadOnlyList<TopsisTaskInput> tasks,
        BwmCriteriaWeightsRequest? bwmRequest = null)
    {
        var weights = bwmSolver.Solve(bwmRequest ?? bwmSolver.GetDefaultSprintRequest());
        return Rank(tasks, weights);
    }

    public TopsisRankingResult Rank(
        IReadOnlyList<TopsisTaskInput> tasks,
        BwmWeightsResult weightsResult)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(weightsResult);

        var sw = Stopwatch.StartNew();
        var criteria = DefaultScrumCriteria.All;
        int m = tasks.Count;
        int n = criteria.Count;

        var emptyNorms = criteria.ToDictionary(c => c.Code, _ => 0.0, StringComparer.OrdinalIgnoreCase);

        if (m == 0)
        {
            sw.Stop();
            return new TopsisRankingResult(
                weightsResult,
                emptyNorms,
                emptyNorms,
                emptyNorms,
                [],
                Math.Round(sw.Elapsed.TotalMilliseconds, 3));
        }

        double[] w = criteria
            .Select(c => weightsResult.Weights.TryGetValue(c.Code, out var val) ? Math.Max(0.0, val) : 0.0)
            .ToArray();
        double wSum = w.Sum();
        if (wSum > Eps)
        {
            for (int j = 0; j < n; j++) w[j] /= wSum;
        }
        else
        {
            for (int j = 0; j < n; j++) w[j] = 1.0 / n;
        }

        // Ma trận quyết định X[m, n]
        var x = new double[m, n];
        for (int i = 0; i < m; i++)
        {
            x[i, 0] = Math.Max(0.0, tasks[i].BusinessValue);
            x[i, 1] = Math.Max(0.0, tasks[i].TimeCriticality);
            x[i, 2] = Math.Max(0.0, tasks[i].RiskReduction);
            x[i, 3] = Math.Max(0.0, tasks[i].StoryPoints);
        }

        // Bước 1: Chuẩn hóa Vector theo cột
        var norms = new double[n];
        var r = new double[m, n];
        var v = new double[m, n];

        for (int j = 0; j < n; j++)
        {
            double sumSq = 0.0;
            for (int i = 0; i < m; i++)
            {
                sumSq += x[i, j] * x[i, j];
            }

            double norm = Math.Sqrt(sumSq);
            norms[j] = norm;

            for (int i = 0; i < m; i++)
            {
                r[i, j] = norm > Eps ? x[i, j] / norm : 0.0;
                v[i, j] = w[j] * r[i, j];
            }
        }

        // Bước 3: Xác định cực Lý tưởng Tốt (A+) và Lý tưởng Xấu (A-)
        var aPos = new double[n];
        var aNeg = new double[n];
        for (int j = 0; j < n; j++)
        {
            double colMin = double.PositiveInfinity;
            double colMax = double.NegativeInfinity;
            for (int i = 0; i < m; i++)
            {
                if (v[i, j] < colMin) colMin = v[i, j];
                if (v[i, j] > colMax) colMax = v[i, j];
            }

            if (criteria[j].Direction == CriterionDirection.Benefit)
            {
                aPos[j] = colMax;
                aNeg[j] = colMin;
            }
            else
            {
                aPos[j] = colMin;
                aNeg[j] = colMax;
            }
        }

        // Bước 4 & 5: Khoảng cách Euclid S+, S- và điểm P_i
        var scored = new List<(int OriginalIndex, double Sp, double Sn, double Pi)>(m);
        for (int i = 0; i < m; i++)
        {
            double sumSqPos = 0.0;
            double sumSqNeg = 0.0;
            for (int j = 0; j < n; j++)
            {
                double dp = v[i, j] - aPos[j];
                double dn = v[i, j] - aNeg[j];
                sumSqPos += dp * dp;
                sumSqNeg += dn * dn;
            }

            double sp = Math.Sqrt(sumSqPos);
            double sn = Math.Sqrt(sumSqNeg);

            double pi = m == 1
                ? 1.0
                : (sp + sn) > Eps
                    ? sn / (sp + sn)
                    : 0.5;

            scored.Add((i, sp, sn, pi));
        }

        // Sắp xếp giảm dần theo P_i; hòa thì ưu tiên lợi ích lớn hơn rồi chi phí thấp hơn
        var ordered = scored
            .OrderByDescending(item => item.Pi)
            .ThenByDescending(item => tasks[item.OriginalIndex].BusinessValue)
            .ThenBy(item => tasks[item.OriginalIndex].StoryPoints)
            .ThenBy(item => item.OriginalIndex)
            .ToList();

        var rankedResults = new List<TopsisRankedTaskResult>(m);
        for (int rankIdx = 0; rankIdx < ordered.Count; rankIdx++)
        {
            var entry = ordered[rankIdx];
            int i = entry.OriginalIndex;
            var task = tasks[i];

            var breakdown = new Dictionary<string, TopsisCriterionBreakdown>(StringComparer.OrdinalIgnoreCase);
            for (int j = 0; j < n; j++)
            {
                breakdown[criteria[j].Code] = new TopsisCriterionBreakdown(
                    CriterionCode: criteria[j].Code,
                    RawValue: Math.Round(x[i, j], 4),
                    NormalizedR: Math.Round(r[i, j], 6),
                    Weight: Math.Round(w[j], 6),
                    WeightedV: Math.Round(v[i, j], 6),
                    IdealBestV: Math.Round(aPos[j], 6),
                    IdealWorstV: Math.Round(aNeg[j], 6));
            }

            rankedResults.Add(new TopsisRankedTaskResult(
                TaskId: task.TaskId,
                IssueKey: task.IssueKey,
                Title: task.Title,
                Rank: rankIdx + 1,
                TopsisScore: Math.Round(entry.Pi, 6),
                DistanceToIdealBest: Math.Round(entry.Sp, 6),
                DistanceToIdealWorst: Math.Round(entry.Sn, 6),
                MappedPriorityLabel: MapScoreToCanonicalPriority(entry.Pi),
                Breakdown: breakdown));
        }

        var normMap = criteria.Select((c, j) => (c.Code, Val: Math.Round(norms[j], 6)))
            .ToDictionary(k => k.Code, k => k.Val, StringComparer.OrdinalIgnoreCase);
        var posMap = criteria.Select((c, j) => (c.Code, Val: Math.Round(aPos[j], 6)))
            .ToDictionary(k => k.Code, k => k.Val, StringComparer.OrdinalIgnoreCase);
        var negMap = criteria.Select((c, j) => (c.Code, Val: Math.Round(aNeg[j], 6)))
            .ToDictionary(k => k.Code, k => k.Val, StringComparer.OrdinalIgnoreCase);

        sw.Stop();
        return new TopsisRankingResult(
            WeightsUsed: weightsResult,
            ColumnNorms: normMap,
            IdealBest: posMap,
            IdealWorst: negMap,
            RankedTasks: rankedResults,
            SolveDurationMs: Math.Round(sw.Elapsed.TotalMilliseconds, 3));
    }

    public double ComputeKendallsTau(
        IReadOnlyList<string> orderedTaskIdsA,
        IReadOnlyList<string> orderedTaskIdsB)
    {
        if (orderedTaskIdsA.Count < 2 || orderedTaskIdsA.Count != orderedTaskIdsB.Count)
        {
            return orderedTaskIdsA.SequenceEqual(orderedTaskIdsB) ? 1.0 : 0.0;
        }

        var posA = orderedTaskIdsA
            .Select((id, idx) => (id, idx))
            .ToDictionary(x => x.id, x => x.idx, StringComparer.OrdinalIgnoreCase);
        var posB = orderedTaskIdsB
            .Select((id, idx) => (id, idx))
            .ToDictionary(x => x.id, x => x.idx, StringComparer.OrdinalIgnoreCase);

        int m = orderedTaskIdsA.Count;
        int concordant = 0;
        int discordant = 0;

        for (int i = 0; i < m; i++)
        {
            for (int j = i + 1; j < m; j++)
            {
                string idI = orderedTaskIdsA[i];
                string idJ = orderedTaskIdsA[j];
                if (!posB.TryGetValue(idI, out int bI) || !posB.TryGetValue(idJ, out int bJ))
                {
                    continue;
                }

                int diffA = posA[idI] - posA[idJ];
                int diffB = bI - bJ;
                if ((long)diffA * diffB > 0) concordant++;
                else if ((long)diffA * diffB < 0) discordant++;
            }
        }

        double pairs = m * (m - 1) / 2.0;
        return pairs > 0 ? Math.Round((concordant - discordant) / pairs, 6) : 1.0;
    }

    public IReadOnlyList<(string TaskId, double WsjfScore, int Rank)> ComputeWsjfBaseline(
        IReadOnlyList<TopsisTaskInput> tasks,
        IReadOnlyDictionary<string, double> weights)
    {
        double w1 = weights.GetValueOrDefault(DefaultScrumCriteria.BusinessValue, 0.4);
        double w2 = weights.GetValueOrDefault(DefaultScrumCriteria.TimeCriticality, 0.3);
        double w3 = weights.GetValueOrDefault(DefaultScrumCriteria.RiskReduction, 0.3);

        return tasks
            .Select(t =>
            {
                double cod = (w1 * t.BusinessValue) + (w2 * t.TimeCriticality) + (w3 * t.RiskReduction);
                double size = Math.Max(0.5, t.StoryPoints);
                return (t.TaskId, WsjfScore: Math.Round(cod / size, 6));
            })
            .OrderByDescending(x => x.WsjfScore)
            .Select((x, idx) => (x.TaskId, x.WsjfScore, Rank: idx + 1))
            .ToList();
    }

    public string MapScoreToCanonicalPriority(double topsisScore) => topsisScore switch
    {
        >= 0.70 => "Highest",
        >= 0.50 => "High",
        >= 0.25 => "Medium",
        _ => "Low"
    };
}
