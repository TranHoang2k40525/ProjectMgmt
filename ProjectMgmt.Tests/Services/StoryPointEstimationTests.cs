namespace ProjectMgmt.Tests.Services;

using Planning.Application.Estimation;
using Planning.Domain.Estimation;
using Xunit;

public class StoryPointEstimationTests
{
    private readonly HybridStoryPointEstimator _estimator = new();

    // Bộ số giải tay trong docs/ai/09-uoc-luong-story-point.md (mục 5).
    private static readonly StoryPointHistoryItem[] HandHistory =
    [
        History("H1", "Đăng nhập bằng email", 3),
        History("H2", "Đăng nhập bằng Google", 5),
        History("H3", "Xuất báo cáo Excel", 8),
        History("H4", "Quên mật khẩu qua email", 3),
        History("H5", "Thanh toán VNPay", 13)
    ];

    private static readonly StoryPointQuery HandQuery =
        new("Q", "Đăng nhập bằng Google và email", null, "Story", 0, 0, LlmStoryPoints: 8);

    [Fact]
    public void WeightedKnnMatchesHandCalculation()
    {
        var result = Assert.Single(_estimator.EstimateBatch([HandQuery], HandHistory, new StoryPointEstimationOptions(MinHistoryForKnn: 5)));

        Assert.Equal(StoryPointMethods.WeightedKnn, result.Method);
        Assert.Equal(["H2", "H1", "H4"], result.Neighbors.Select(n => n.TaskId));
        Assert.Equal([0.7413, 0.6961, 0.1302], result.Neighbors.Select(n => Math.Round(n.Similarity, 4)));
        Assert.Equal([0.5495, 0.4846, 0.0170], result.Neighbors.Select(n => Math.Round(n.Weight, 4)));
        Assert.Equal(4.0457, Math.Round(result.RawValue, 4));
        Assert.Equal(5, result.StoryPoints); // 4.0457 gần 5 (0.95) hơn 3 (1.05)
    }

    [Fact]
    public void TfIdfIdfValuesMatchHandCalculation()
    {
        var index = new TfIdfIndex(HandHistory.Select(h => h.Title));

        Assert.Equal(1.6931, Math.Round(index.Idf("đăng"), 4)); // df = 2: ln(6/3) + 1
        Assert.Equal(2.0986, Math.Round(index.Idf("google"), 4)); // df = 1: ln(6/2) + 1
        Assert.Equal(2.7918, Math.Round(index.Idf("và"), 4)); // df = 0: ln(6/1) + 1
    }

    [Fact]
    public void FallsBackToLlmWhenHistoryIsTooSmall()
    {
        var withLlm = Assert.Single(_estimator.EstimateBatch([HandQuery], HandHistory));
        var withoutLlm = Assert.Single(_estimator.EstimateBatch([HandQuery with { LlmStoryPoints = null }], HandHistory));

        Assert.Equal((StoryPointMethods.LlmFallback, 8), (withLlm.Method, withLlm.StoryPoints));
        Assert.Equal((StoryPointMethods.LlmFallback, 3), (withoutLlm.Method, withoutLlm.StoryPoints));
    }

    [Fact]
    public void FallsBackToLlmWhenNoHistoryTaskIsSimilarEnough()
    {
        var history = Enumerable.Range(1, 25).Select(i => History($"T{i}", $"Thanh toán hóa đơn {i}", 5)).ToArray();
        var query = new StoryPointQuery("Q", "Đăng nhập bằng Google", null, "Story", 0, 0, LlmStoryPoints: 2);

        var result = Assert.Single(_estimator.EstimateBatch([query], history));

        Assert.Equal((StoryPointMethods.LlmFallback, 2), (result.Method, result.StoryPoints));
        Assert.Empty(result.Neighbors);
    }

    [Fact]
    public void KnnPrefersNeighborsOfTheSameIssueType()
    {
        StoryPointHistoryItem[] history =
        [
            History("S1", "Lỗi đăng nhập Google", 8, "Story"),
            History("B1", "Lỗi đăng nhập Google", 2, "Bug")
        ];
        var query = new StoryPointQuery("Q", "Lỗi đăng nhập Google", null, "Bug", 0, 0, null);

        var result = Assert.Single(_estimator.EstimateBatch([query], history, new StoryPointEstimationOptions(MinHistoryForKnn: 1)));

        Assert.Equal(["B1"], result.Neighbors.Select(n => n.TaskId));
        Assert.Equal(2, result.StoryPoints);
    }

    [Theory]
    [InlineData(0.2, 1)]
    [InlineData(1.5, 2)] // cách đều 1 và 2 → lấy số lớn
    [InlineData(4.0, 5)]
    [InlineData(6.5, 8)]
    [InlineData(10.5, 13)]
    [InlineData(40, 13)]
    public void SnapsToNearestFibonacciRoundingTiesUp(double value, int expected) =>
        Assert.Equal(expected, HybridStoryPointEstimator.SnapToFibonacci(value));

    [Fact]
    public void UsesLightgbmWithEnoughHistoryAndIsDeterministic()
    {
        // SP thật phụ thuộc số tiêu chí nghiệm thu: 1→1, 2→2, 3→3, 4→5, 5→8.
        int[] spByAc = [0, 1, 2, 3, 5, 8];
        var history = Enumerable.Range(0, 240)
            .Select(i => new StoryPointHistoryItem($"T{i}", null, $"Chức năng số {i}", null, "Story", 1 + i % 5, 0, spByAc[1 + i % 5]))
            .ToArray();
        StoryPointQuery[] queries =
        [
            new("small", "Chức năng mới", null, "Story", 1, 0, null),
            new("large", "Chức năng mới", null, "Story", 5, 0, null)
        ];

        var first = _estimator.EstimateBatch(queries, history);
        var second = _estimator.EstimateBatch(queries, history);

        Assert.All(first, r => Assert.Equal(StoryPointMethods.LightGbm, r.Method));
        Assert.Equal(1, first[0].StoryPoints);
        Assert.Equal(8, first[1].StoryPoints);
        Assert.Equal(first.Select(r => r.RawValue), second.Select(r => r.RawValue));
    }

    [Fact]
    public void EmptyQueriesReturnEmpty()
    {
        Assert.Empty(_estimator.EstimateBatch([], HandHistory));
    }

    private static StoryPointHistoryItem History(string id, string title, double sp, string type = "Story") =>
        new(id, id, title, null, type, 0, 0, sp);
}
