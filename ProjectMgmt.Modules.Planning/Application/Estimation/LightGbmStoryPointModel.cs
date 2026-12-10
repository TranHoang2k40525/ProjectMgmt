using Microsoft.ML;
using Microsoft.ML.Data;
using Microsoft.ML.Trainers.LightGbm;
using Planning.Domain.Estimation;

namespace Planning.Application.Estimation;

/// <summary>
/// Hồi quy LightGBM (ML.NET) học Story Point từ task đã hoàn thành của chính dự án.
/// 9 đặc trưng: one-hot loại việc (Story/Task/Bug/khác), số tiêu chí nghiệm thu, số việc con,
/// số từ tiêu đề, số từ mô tả, và KnnPrior = Weighted KNN TF-IDF (tín hiệu văn bản).
/// Khi train, KnnPrior của mỗi dòng tính kiểu leave-one-out (bỏ chính nó) để không rò nhãn.
/// Nhãn là ln(SP), dự báo lấy e^ŷ: SP lệch phải nên học trên log kéo dự báo về gần trung vị, hợp với thước đo MAE
/// (benchmark 16 dự án Jira: MAE 2.68 → 2.42).
/// </summary>
public sealed class LightGbmStoryPointModel
{
    public const int FeatureCount = 9;

    private readonly PredictionEngine<FeatureRow, ScoreRow> _engine;

    private LightGbmStoryPointModel(PredictionEngine<FeatureRow, ScoreRow> engine) => _engine = engine;

    public static LightGbmStoryPointModel Train(
        IReadOnlyList<StoryPointHistoryItem> history,
        IReadOnlyList<SparseVector> historyVectors,
        int k)
    {
        var rows = new List<FeatureRow>(history.Count);
        for (int i = 0; i < history.Count; i++)
        {
            var prior = HybridStoryPointEstimator.KnnPrior(historyVectors[i], history, historyVectors, k, excludeIndex: i);
            rows.Add(new FeatureRow
            {
                Features = BuildFeatures(history[i].IssueType, history[i].AcceptanceCriteriaCount, history[i].SubtaskCount, history[i].Title, history[i].Description, prior),
                Label = (float)Math.Log(history[i].StoryPoints)
            });
        }

        // Seed cố định + 1 luồng: train lại trên cùng dữ liệu luôn ra cùng mô hình.
        var ml = new MLContext(seed: 42);
        var trainer = ml.Regression.Trainers.LightGbm(new LightGbmRegressionTrainer.Options
        {
            NumberOfLeaves = 8,
            MinimumExampleCountPerLeaf = 5,
            LearningRate = 0.1,
            NumberOfIterations = 100,
            NumberOfThreads = 1,
            Seed = 42
        });
        var model = trainer.Fit(ml.Data.LoadFromEnumerable(rows));
        return new LightGbmStoryPointModel(ml.Model.CreatePredictionEngine<FeatureRow, ScoreRow>(model));
    }

    public double Predict(StoryPointQuery query, double knnPrior) =>
        _engine.Predict(new FeatureRow
        {
            Features = BuildFeatures(query.IssueType, query.AcceptanceCriteriaCount, query.SubtaskCount, query.Title, query.Description, knnPrior)
        }).Score is var logSp ? Math.Exp(logSp) : 0;

    private static float[] BuildFeatures(string? issueType, int acCount, int subtaskCount, string title, string? description, double knnPrior)
    {
        var type = (issueType ?? string.Empty).Trim().ToLowerInvariant();
        bool story = type == "story", task = type == "task", bug = type == "bug";
        return
        [
            story ? 1f : 0f,
            task ? 1f : 0f,
            bug ? 1f : 0f,
            story || task || bug ? 0f : 1f,
            acCount,
            subtaskCount,
            TfIdfIndex.Tokenize(title).Count(),
            TfIdfIndex.Tokenize(description).Count(),
            (float)knnPrior
        ];
    }

    private sealed class FeatureRow
    {
        [VectorType(FeatureCount)]
        public float[] Features { get; set; } = [];

        public float Label { get; set; }
    }

    private sealed class ScoreRow
    {
        public float Score { get; set; }
    }
}
