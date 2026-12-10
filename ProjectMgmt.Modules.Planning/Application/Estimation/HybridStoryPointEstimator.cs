using System.Globalization;
using Planning.Domain.Estimation;

namespace Planning.Application.Estimation;

public interface IHybridStoryPointEstimator
{
    IReadOnlyList<StoryPointEstimate> EstimateBatch(
        IReadOnlyList<StoryPointQuery> queries,
        IReadOnlyList<StoryPointHistoryItem> history,
        StoryPointEstimationOptions? options = null);
}

/// <summary>
/// Bài toán Ước lượng Story Point — bộ định tuyến lai 3 tầng (Cold-Start Fallback):
/// N ≥ 200 task lịch sử → LightGBM; 20 ≤ N (hoặc LightGBM lỗi) và cosine lớn nhất ≥ ngưỡng → Weighted KNN;
/// còn lại → giữ số LLM đề xuất (LlmFallback). Mọi kết quả làm tròn về Fibonacci {1, 2, 3, 5, 8, 13}.
/// </summary>
public sealed class HybridStoryPointEstimator : IHybridStoryPointEstimator
{
    public static readonly int[] Fibonacci = [1, 2, 3, 5, 8, 13];

    public IReadOnlyList<StoryPointEstimate> EstimateBatch(
        IReadOnlyList<StoryPointQuery> queries,
        IReadOnlyList<StoryPointHistoryItem> history,
        StoryPointEstimationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(queries);
        ArgumentNullException.ThrowIfNull(history);
        options ??= new StoryPointEstimationOptions();
        if (queries.Count == 0) return [];

        var index = new TfIdfIndex(history.Select(DocumentText));
        var historyVectors = history.Select(h => index.Vectorize(DocumentText(h))).ToList();

        LightGbmStoryPointModel? lightGbm = null;
        string? lightGbmError = null;
        if (history.Count >= options.MinHistoryForLightGbm)
        {
            try
            {
                lightGbm = LightGbmStoryPointModel.Train(history, historyVectors, options.K);
            }
            catch (Exception ex)
            {
                // Thư viện native không tải được (môi trường thiếu lib_lightgbm…) thì vẫn còn tầng KNN.
                lightGbmError = ex.Message;
            }
        }

        return queries.Select(q => EstimateOne(q, history, historyVectors, index, options, lightGbm, lightGbmError)).ToList();
    }

    private static StoryPointEstimate EstimateOne(
        StoryPointQuery query,
        IReadOnlyList<StoryPointHistoryItem> history,
        IReadOnlyList<SparseVector> historyVectors,
        TfIdfIndex index,
        StoryPointEstimationOptions options,
        LightGbmStoryPointModel? lightGbm,
        string? lightGbmError)
    {
        var queryVector = index.Vectorize(DocumentText(query.Title, query.Description));
        var neighbors = NearestNeighbors(queryVector, query.IssueType, history, historyVectors, options.K);
        var maxSimilarity = neighbors.Count > 0 ? neighbors[0].Similarity : 0.0;
        var knnValue = WeightedAverage(neighbors);
        int n = history.Count;

        if (lightGbm != null)
        {
            var prior = KnnPrior(queryVector, history, historyVectors, options.K, excludeIndex: -1);
            var raw = lightGbm.Predict(query, prior);
            return new StoryPointEstimate(query.TaskId, SnapToFibonacci(raw), StoryPointMethods.LightGbm, raw, maxSimilarity, n, neighbors,
                $"Dự án có {n} task hoàn thành (≥ {options.MinHistoryForLightGbm}) nên dùng LightGBM; dự báo {Fmt(raw)} → {SnapToFibonacci(raw)} SP.");
        }

        if (n >= options.MinHistoryForKnn && knnValue.HasValue && maxSimilarity >= options.MinSimilarity)
        {
            var reason = $"{n} task lịch sử, cosine lớn nhất {Fmt(maxSimilarity)} ≥ {Fmt(options.MinSimilarity)}: "
                + $"ŷ = Σs²·y / Σs² = {Fmt(knnValue.Value)} → {SnapToFibonacci(knnValue.Value)} SP.";
            if (lightGbmError != null) reason += $" (LightGBM lỗi: {lightGbmError})";
            return new StoryPointEstimate(query.TaskId, SnapToFibonacci(knnValue.Value), StoryPointMethods.WeightedKnn, knnValue.Value, maxSimilarity, n, neighbors, reason);
        }

        var llm = query.LlmStoryPoints is > 0 ? query.LlmStoryPoints.Value : 3.0;
        var why = n < options.MinHistoryForKnn
            ? $"Chỉ có {n} task lịch sử (< {options.MinHistoryForKnn})"
            : $"Không có task cũ đủ giống (cosine lớn nhất {Fmt(maxSimilarity)} < {Fmt(options.MinSimilarity)})";
        var source = query.LlmStoryPoints is > 0 ? $"giữ số AI đề xuất {Fmt(llm)}" : "AI không đề xuất nên dùng mặc định 3";
        return new StoryPointEstimate(query.TaskId, SnapToFibonacci(llm), StoryPointMethods.LlmFallback, llm, maxSimilarity, n, neighbors,
            $"{why}: {source} → {SnapToFibonacci(llm)} SP.");
    }

    /// <summary>
    /// Top-K task lịch sử theo cosine (chỉ lấy cosine &gt; 0), ưu tiên cùng loại việc; nếu không có task cùng loại thì xét tất cả.
    /// Hòa cosine thì giữ thứ tự gốc trong lịch sử.
    /// </summary>
    public static IReadOnlyList<StoryPointNeighbor> NearestNeighbors(
        SparseVector queryVector,
        string? issueType,
        IReadOnlyList<StoryPointHistoryItem> history,
        IReadOnlyList<SparseVector> historyVectors,
        int k)
    {
        var candidates = Enumerable.Range(0, history.Count).ToList();
        if (!string.IsNullOrWhiteSpace(issueType))
        {
            var sameType = candidates.Where(i => string.Equals(history[i].IssueType, issueType, StringComparison.OrdinalIgnoreCase)).ToList();
            if (sameType.Count > 0) candidates = sameType;
        }

        return candidates
            .Select(i => (Index: i, Similarity: TfIdfIndex.Cosine(queryVector, historyVectors[i])))
            .Where(x => x.Similarity > 1e-12)
            .OrderByDescending(x => x.Similarity)
            .ThenBy(x => x.Index)
            .Take(Math.Max(1, k))
            .Select(x => new StoryPointNeighbor(
                history[x.Index].TaskId,
                history[x.Index].IssueKey,
                history[x.Index].Title,
                x.Similarity,
                x.Similarity * x.Similarity,
                history[x.Index].StoryPoints))
            .ToList();
    }

    /// <summary>ŷ = Σ s²·y / Σ s²; null khi không có láng giềng.</summary>
    public static double? WeightedAverage(IReadOnlyList<StoryPointNeighbor> neighbors)
    {
        var totalWeight = neighbors.Sum(n => n.Weight);
        return totalWeight <= 1e-12 ? null : neighbors.Sum(n => n.Weight * n.StoryPoints) / totalWeight;
    }

    /// <summary>KNN không ngưỡng dùng làm đặc trưng văn bản cho LightGBM; không có láng giềng thì lấy trung bình SP lịch sử.</summary>
    internal static double KnnPrior(
        SparseVector queryVector,
        IReadOnlyList<StoryPointHistoryItem> history,
        IReadOnlyList<SparseVector> historyVectors,
        int k,
        int excludeIndex)
    {
        var others = Enumerable.Range(0, history.Count)
            .Where(i => i != excludeIndex)
            .Select(i => (Sim: TfIdfIndex.Cosine(queryVector, historyVectors[i]), Sp: history[i].StoryPoints))
            .ToList();
        var top = others.Where(x => x.Sim > 1e-12).OrderByDescending(x => x.Sim).Take(Math.Max(1, k)).ToList();
        var total = top.Sum(x => x.Sim * x.Sim);
        if (total > 1e-12) return top.Sum(x => x.Sim * x.Sim * x.Sp) / total;
        return others.Count > 0 ? others.Average(x => x.Sp) : 3.0;
    }

    /// <summary>Làm tròn về Fibonacci gần nhất trong {1,2,3,5,8,13}; cách đều 2 số thì lấy số lớn hơn (ước lượng an toàn).</summary>
    public static int SnapToFibonacci(double value)
    {
        if (double.IsNaN(value) || value <= 1) return 1;
        return Fibonacci
            .OrderBy(f => Math.Abs(f - value))
            .ThenByDescending(f => f)
            .First();
    }

    private static string DocumentText(StoryPointHistoryItem h) => DocumentText(h.Title, h.Description);

    private static string DocumentText(string title, string? description) =>
        string.IsNullOrWhiteSpace(description) ? title : $"{title} {description}";

    private static string Fmt(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);
}
