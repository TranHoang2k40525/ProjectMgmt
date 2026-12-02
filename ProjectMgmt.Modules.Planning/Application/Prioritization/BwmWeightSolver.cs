using System.Diagnostics;
using Planning.Domain.Prioritization;

namespace Planning.Application.Prioritization;

public interface IBwmWeightSolver
{
    BwmWeightsResult Solve(BwmCriteriaWeightsRequest request);
    BwmCriteriaWeightsRequest GetDefaultSprintRequest();
}

/// <summary>
/// Giải bài toán quy hoạch tuyến tính Linear BWM (Rezaei, 2016) bằng phương pháp Simplex hai pha
/// kết hợp kiểm tra độ nhất quán đầu vào Input-Based CR (Liang, Brunelli &amp; Rezaei, 2020).
/// </summary>
public sealed class BwmWeightSolver : IBwmWeightSolver
{
    private const double Eps = 1e-10;
    public const double ConsistencyThreshold = 0.10;

    private static readonly Dictionary<int, double> RezaeiNonlinearCiTable =
        new()
        {
            [1] = 0.00,
            [2] = 0.44,
            [3] = 1.00,
            [4] = 1.63,
            [5] = 2.30,
            [6] = 3.00,
            [7] = 3.73,
            [8] = 4.47,
            [9] = 5.23
        };

    public BwmCriteriaWeightsRequest GetDefaultSprintRequest() => new(
        BestCriterion: DefaultScrumCriteria.BusinessValue,
        WorstCriterion: DefaultScrumCriteria.StoryPoints,
        BestToOthers: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            [DefaultScrumCriteria.BusinessValue] = 1,
            [DefaultScrumCriteria.TimeCriticality] = 2,
            [DefaultScrumCriteria.RiskReduction] = 3,
            [DefaultScrumCriteria.StoryPoints] = 6
        },
        OthersToWorst: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            [DefaultScrumCriteria.BusinessValue] = 6,
            [DefaultScrumCriteria.TimeCriticality] = 4,
            [DefaultScrumCriteria.RiskReduction] = 2,
            [DefaultScrumCriteria.StoryPoints] = 1
        },
        Criteria: DefaultScrumCriteria.All);

    public BwmWeightsResult Solve(BwmCriteriaWeightsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sw = Stopwatch.StartNew();

        var criteria = request.Criteria is { Count: > 0 }
            ? request.Criteria
            : DefaultScrumCriteria.All;

        int n = criteria.Count;
        if (n < 2)
        {
            throw new ArgumentException("Cần tối thiểu 2 tiêu chí để giải mô hình BWM.");
        }

        var indexByCode = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < n; i++)
        {
            if (!indexByCode.TryAdd(criteria[i].Code, i))
            {
                throw new ArgumentException($"Mã tiêu chí '{criteria[i].Code}' bị trùng lặp.");
            }
        }

        if (!indexByCode.TryGetValue(request.BestCriterion ?? string.Empty, out int bestIdx))
        {
            throw new ArgumentException($"Tiêu chí tốt nhất '{request.BestCriterion}' không nằm trong danh sách tiêu chí.");
        }

        if (!indexByCode.TryGetValue(request.WorstCriterion ?? string.Empty, out int worstIdx))
        {
            throw new ArgumentException($"Tiêu chí kém nhất '{request.WorstCriterion}' không nằm trong danh sách tiêu chí.");
        }

        if (bestIdx == worstIdx)
        {
            throw new ArgumentException("Tiêu chí tốt nhất (Best) và tiêu chí kém nhất (Worst) phải khác nhau.");
        }

        var bestToOthers = new double[n];
        var othersToWorst = new double[n];
        for (int j = 0; j < n; j++)
        {
            string code = criteria[j].Code;
            if (j == bestIdx)
            {
                bestToOthers[j] = 1.0;
            }
            else
            {
                bestToOthers[j] = ResolveScaleValue(request.BestToOthers, code, "BestToOthers");
            }

            if (j == worstIdx)
            {
                othersToWorst[j] = 1.0;
            }
            else if (j == bestIdx)
            {
                // Đảm bảo a_BW đồng nhất giữa BestToOthers[Worst] và OthersToWorst[Best] nếu chỉ truyền một phía
                othersToWorst[j] = TryResolveScaleValue(request.OthersToWorst, code) ?? bestToOthers[worstIdx];
            }
            else
            {
                othersToWorst[j] = ResolveScaleValue(request.OthersToWorst, code, "OthersToWorst");
            }
        }

        double aBw = Math.Max(bestToOthers[worstIdx], othersToWorst[bestIdx]);
        bestToOthers[worstIdx] = aBw;
        othersToWorst[bestIdx] = aBw;

        // Edge case: tất cả tiêu chí quan trọng ngang nhau (a_BW == 1)
        if (Math.Abs(aBw - 1.0) < Eps &&
            bestToOthers.All(v => Math.Abs(v - 1.0) < Eps) &&
            othersToWorst.All(v => Math.Abs(v - 1.0) < Eps))
        {
            var equalWeights = criteria.ToDictionary(c => c.Code, _ => 1.0 / n, StringComparer.OrdinalIgnoreCase);
            sw.Stop();
            return new BwmWeightsResult(
                equalWeights,
                XiStar: 0.0,
                InputConsistencyRatio: 0.0,
                RatioConsistencyIndex: 0.0,
                IsConsistent: true,
                ConsistencyNoteVi: "Các tiêu chí có mức độ ưu tiên ngang nhau (CR^I = 0.0000).",
                SolveDurationMs: Math.Round(sw.Elapsed.TotalMilliseconds, 3));
        }

        double[] rawWeights;
        double xiStar;

        if (n == 2)
        {
            double wBest = aBw / (1.0 + aBw);
            double wWorst = 1.0 / (1.0 + aBw);
            rawWeights = new double[2];
            rawWeights[bestIdx] = wBest;
            rawWeights[worstIdx] = wWorst;
            xiStar = 0.0;
        }
        else
        {
            (rawWeights, xiStar) = SolveLinearBwmSimplex(n, bestIdx, worstIdx, bestToOthers, othersToWorst);
        }

        double inputCr = ComputeInputBasedConsistencyRatio(n, bestIdx, worstIdx, bestToOthers, othersToWorst, aBw);
        double ci = InterpolateCi(aBw);
        bool isConsistent = inputCr <= ConsistencyThreshold + 1e-9;

        var weightMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        for (int j = 0; j < n; j++)
        {
            weightMap[criteria[j].Code] = Math.Round(rawWeights[j], 8);
        }

        sw.Stop();
        string note = isConsistent
            ? $"Bộ trọng số đạt độ nhất quán chuẩn (CR^I = {inputCr:F4} <= {ConsistencyThreshold:F2})."
            : $"Đánh giá giữa các tiêu chí có độ mâu thuẫn cao (CR^I = {inputCr:F4} > {ConsistencyThreshold:F2}), nên điều chỉnh lại cặp so sánh lệch nhiều nhất.";

        return new BwmWeightsResult(
            Weights: weightMap,
            XiStar: Math.Round(xiStar, 8),
            InputConsistencyRatio: Math.Round(inputCr, 6),
            RatioConsistencyIndex: ci,
            IsConsistent: isConsistent,
            ConsistencyNoteVi: note,
            SolveDurationMs: Math.Round(sw.Elapsed.TotalMilliseconds, 3));
    }

    private static double ResolveScaleValue(IReadOnlyDictionary<string, double>? map, string code, string fieldName)
    {
        double? val = TryResolveScaleValue(map, code);
        if (!val.HasValue)
        {
            throw new ArgumentException($"Thiếu giá trị so sánh cho tiêu chí '{code}' trong '{fieldName}'.");
        }

        if (val.Value < 1.0 || val.Value > 9.0)
        {
            throw new ArgumentException($"Giá trị so sánh '{code}' = {val.Value} phải nằm trong thang đo Saaty [1..9].");
        }

        return val.Value;
    }

    private static double? TryResolveScaleValue(IReadOnlyDictionary<string, double>? map, string code)
    {
        if (map == null) return null;
        if (map.TryGetValue(code, out double v)) return v;
        foreach (var kv in map)
        {
            if (kv.Key.Equals(code, StringComparison.OrdinalIgnoreCase))
            {
                return kv.Value;
            }
        }
        return null;
    }

    private static double ComputeInputBasedConsistencyRatio(
        int n,
        int bestIdx,
        int worstIdx,
        double[] bestToOthers,
        double[] othersToWorst,
        double aBw)
    {
        if (aBw <= 1.0 + Eps) return 0.0;

        double maxCr = 0.0;
        double denom = (aBw * aBw) - aBw;
        for (int j = 0; j < n; j++)
        {
            if (j == bestIdx || j == worstIdx) continue;
            double crj = Math.Abs((bestToOthers[j] * othersToWorst[j]) - aBw) / denom;
            if (crj > maxCr) maxCr = crj;
        }
        return maxCr;
    }

    private static double InterpolateCi(double aBw)
    {
        int floor = Math.Clamp((int)Math.Floor(aBw), 1, 9);
        int ceil = Math.Clamp((int)Math.Ceiling(aBw), 1, 9);
        if (floor == ceil) return RezaeiNonlinearCiTable[floor];
        double t = aBw - floor;
        return Math.Round(RezaeiNonlinearCiTable[floor] * (1.0 - t) + RezaeiNonlinearCiTable[ceil] * t, 4);
    }

    /// <summary>
    /// Giải LP Linear BWM:
    /// Biến chính: w_0..w_{n-1}, xi (n + 1 biến >= 0).
    /// Ràng buộc bất đẳng thức: <= 0 với biến bù slack >= 0 (tối đa 4*(n-1) - 2 hàng).
    /// Ràng buộc đẳng thức cuối: sum(w_j) = 1 với 1 biến nhân tạo (artificial) để chạy Pha 1.
    /// </summary>
    private static (double[] Weights, double XiStar) SolveLinearBwmSimplex(
        int n,
        int bestIdx,
        int worstIdx,
        double[] aB,
        double[] aW)
    {
        var ineqRows = new List<double[]>();
        int xiCol = n;

        void AddAbsPair(int leftCol, double coeff, int rightCol)
        {
            var r1 = new double[n + 1];
            r1[leftCol] = 1.0;
            r1[rightCol] = -coeff;
            r1[xiCol] = -1.0;
            ineqRows.Add(r1);

            var r2 = new double[n + 1];
            r2[leftCol] = -1.0;
            r2[rightCol] = coeff;
            r2[xiCol] = -1.0;
            ineqRows.Add(r2);
        }

        for (int j = 0; j < n; j++)
        {
            if (j != bestIdx)
            {
                AddAbsPair(bestIdx, aB[j], j);
            }
            if (j != worstIdx && j != bestIdx)
            {
                AddAbsPair(j, aW[j], worstIdx);
            }
        }

        int mIneq = ineqRows.Count;
        int m = mIneq + 1; // +1 hàng sum(w_j) = 1
        int numPrimary = n + 1;
        int numSlacks = mIneq;
        int artCol = numPrimary + numSlacks;
        int totalCols = artCol + 1; // +1 artificial, +1 RHS ở cột totalCols

        var tab = new double[m + 1, totalCols + 1];
        var basis = new int[m];

        for (int i = 0; i < mIneq; i++)
        {
            for (int c = 0; c < numPrimary; c++)
            {
                tab[i, c] = ineqRows[i][c];
            }
            tab[i, numPrimary + i] = 1.0;
            tab[i, totalCols] = 0.0;
            basis[i] = numPrimary + i;
        }

        // Hàng đẳng thức: sum(w_j) + a_0 = 1
        int eqRow = mIneq;
        for (int j = 0; j < n; j++)
        {
            tab[eqRow, j] = 1.0;
        }
        tab[eqRow, artCol] = 1.0;
        tab[eqRow, totalCols] = 1.0;
        basis[eqRow] = artCol;

        // Pha 1: minimize a_0  <=>  maximize (-a_0)
        // Z_phase1 + a_0 = 0  => trừ hàng eqRow vào hàng mục tiêu để khử cột cơ sở artCol
        for (int c = 0; c <= totalCols; c++)
        {
            tab[m, c] = -tab[eqRow, c];
        }
        tab[m, artCol] = 0.0;

        RunSimplex(tab, basis, m, totalCols, activeColLimit: totalCols);

        // Nếu biến nhân tạo còn trong cơ sở với giá trị 0, pivot nó ra bằng cột không nhân tạo khác 0
        for (int r = 0; r < m; r++)
        {
            if (basis[r] == artCol)
            {
                for (int c = 0; c < artCol; c++)
                {
                    if (Math.Abs(tab[r, c]) > Eps)
                    {
                        Pivot(tab, basis, m, totalCols, r, c);
                        break;
                    }
                }
            }
        }

        // Pha 2: minimize xi  (objective row: z - xi = 0 => coeff[xiCol] = +1)
        for (int c = 0; c <= totalCols; c++)
        {
            tab[m, c] = 0.0;
        }
        tab[m, xiCol] = 1.0;
        tab[m, artCol] = 0.0;

        for (int r = 0; r < m; r++)
        {
            int bCol = basis[r];
            if (bCol < artCol && Math.Abs(tab[m, bCol]) > Eps)
            {
                double factor = tab[m, bCol];
                for (int c = 0; c <= totalCols; c++)
                {
                    tab[m, c] -= factor * tab[r, c];
                }
            }
        }

        RunSimplex(tab, basis, m, totalCols, activeColLimit: artCol);

        var weights = new double[n];
        double xi = 0.0;
        for (int r = 0; r < m; r++)
        {
            int bCol = basis[r];
            double val = Math.Max(0.0, tab[r, totalCols]);
            if (bCol < n) weights[bCol] = val;
            else if (bCol == xiCol) xi = val;
        }

        double sum = weights.Sum();
        if (sum > Eps)
        {
            for (int j = 0; j < n; j++) weights[j] /= sum;
        }

        return (weights, xi);
    }

    private static void RunSimplex(double[,] tab, int[] basis, int m, int totalCols, int activeColLimit)
    {
        const int maxIterations = 500;
        for (int iter = 0; iter < maxIterations; iter++)
        {
            // Quy tắc Bland: chọn cột vào có chỉ số nhỏ nhất với reduced cost < -Eps
            int enterCol = -1;
            for (int c = 0; c < activeColLimit; c++)
            {
                if (tab[m, c] < -Eps)
                {
                    enterCol = c;
                    break;
                }
            }

            if (enterCol == -1) break;

            int leaveRow = -1;
            double bestRatio = double.PositiveInfinity;
            for (int r = 0; r < m; r++)
            {
                double a = tab[r, enterCol];
                if (a > Eps)
                {
                    double rhs = Math.Max(0.0, tab[r, totalCols]);
                    double ratio = rhs / a;
                    if (ratio < bestRatio - Eps ||
                        (Math.Abs(ratio - bestRatio) <= Eps && (leaveRow == -1 || basis[r] < basis[leaveRow])))
                    {
                        bestRatio = ratio;
                        leaveRow = r;
                    }
                }
            }

            if (leaveRow == -1) break;
            Pivot(tab, basis, m, totalCols, leaveRow, enterCol);
        }
    }

    private static void Pivot(double[,] tab, int[] basis, int m, int totalCols, int pivotRow, int pivotCol)
    {
        double pivVal = tab[pivotRow, pivotCol];
        for (int c = 0; c <= totalCols; c++)
        {
            tab[pivotRow, c] /= pivVal;
        }

        for (int r = 0; r <= m; r++)
        {
            if (r == pivotRow) continue;
            double factor = tab[r, pivotCol];
            if (Math.Abs(factor) <= Eps) continue;
            for (int c = 0; c <= totalCols; c++)
            {
                tab[r, c] -= factor * tab[pivotRow, c];
            }
        }

        basis[pivotRow] = pivotCol;
    }
}
