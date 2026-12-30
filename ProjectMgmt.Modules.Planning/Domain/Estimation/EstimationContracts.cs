namespace Planning.Domain.Estimation;

/// <summary>Tên 3 tầng ước lượng Story Point (Hybrid: LightGBM → Weighted KNN → LLM).</summary>
public static class StoryPointMethods
{
    public const string LightGbm = "LightGBM";
    public const string WeightedKnn = "WeightedKNN";
    public const string LlmFallback = "LlmFallback";
}

/// <summary>Ngưỡng định tuyến của bộ ước lượng lai.</summary>
/// <param name="MinHistoryForKnn">Số task lịch sử tối thiểu để dùng Weighted KNN (tài liệu nhóm: 20).</param>
/// <param name="MinHistoryForLightGbm">Số task lịch sử tối thiểu để train LightGBM (tài liệu nhóm: 200).</param>
/// <param name="MinSimilarity">Cosine TF-IDF lớn nhất phải đạt ngưỡng này mới tin KNN. Hiệu chỉnh trên tập val của 16 dự án Jira
/// (tools/StoryPointBenchmark): MAE thấp nhất ở 0.6–0.8, còn 0.3 kém hơn rõ (2.45 so với 2.24).</param>
/// <param name="K">Số láng giềng gần nhất.</param>
public sealed record StoryPointEstimationOptions(
    int MinHistoryForKnn = 20,
    int MinHistoryForLightGbm = 200,
    double MinSimilarity = 0.60,
    int K = 5);

/// <summary>Task đã hoàn thành có Story Point thật — dữ liệu học của dự án.</summary>
public sealed record StoryPointHistoryItem(
    string TaskId,
    string? IssueKey,
    string Title,
    string? Description,
    string? IssueType,
    int AcceptanceCriteriaCount,
    int SubtaskCount,
    double StoryPoints);

/// <summary>Task cần ước lượng. <see cref="LlmStoryPoints"/> là số AI đề xuất, chỉ dùng ở tầng LlmFallback.</summary>
public sealed record StoryPointQuery(
    string TaskId,
    string Title,
    string? Description,
    string? IssueType,
    int AcceptanceCriteriaCount,
    int SubtaskCount,
    double? LlmStoryPoints);

/// <summary>Một láng giềng dùng trong Weighted KNN: trọng số = Similarity².</summary>
public sealed record StoryPointNeighbor(
    string TaskId,
    string? IssueKey,
    string Title,
    double Similarity,
    double Weight,
    double StoryPoints);

/// <summary>Kết quả ước lượng kèm đầy đủ số liệu trung gian để đối chiếu giải tay.</summary>
/// <param name="RawValue">Giá trị liên tục trước khi làm tròn về Fibonacci (ŷ).</param>
public sealed record StoryPointEstimate(
    string TaskId,
    int StoryPoints,
    string Method,
    double RawValue,
    double MaxSimilarity,
    int HistoryCount,
    IReadOnlyList<StoryPointNeighbor> Neighbors,
    string Reason);
