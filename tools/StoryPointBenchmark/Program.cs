// Benchmark bài toán Ước lượng Story Point trên bộ dữ liệu Jira công khai của Choetkiertikul et al. (16 dự án, 23.313 issue).
// Tải CSV từ https://github.com/SPGenieDEV/GPT2-SP/tree/main/sp_dataset/marked_data (MIT), rồi chạy:
//   dotnet run -c Release --project tools/StoryPointBenchmark -- <thư mục chứa 16 file csv>
// Cột: issuekey,title,description,storypoint,split_mark (train/val/test). Kết quả in ra dạng bảng Markdown.
using System.Diagnostics;
using System.Globalization;
using Microsoft.VisualBasic.FileIO;
using Planning.Application.Estimation;
using Planning.Domain.Estimation;

if (args.Length != 1 || !Directory.Exists(args[0]))
{
    Console.Error.WriteLine("Cách dùng: StoryPointBenchmark <thư mục csv>");
    return 1;
}

var estimator = new HybridStoryPointEstimator();
var thresholds = new[] { 0.0, 0.1, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8, 0.9 };
var sampler = new Random(42); // cố định seed để chạy lại ra cùng kết quả
var smallHistorySize = 100; // mô phỏng dự án đang ở tầng KNN (20 ≤ N < 200)
var pooled = new Dictionary<string, List<double>>();
var valErrorsByThreshold = thresholds.ToDictionary(t => t, _ => new List<double>());
var lines = new List<string>
{
    "| Dự án | Train | Test | Mean | Median | KNN trung bình s² | KNN trung vị s² | LightGBM (N ≥ 200) | Lai N = 100 | Giây |",
    "|---|---|---|---|---|---|---|---|---|---|"
};

foreach (var file in Directory.GetFiles(args[0], "*.csv").OrderBy(f => f, StringComparer.Ordinal))
{
    var sw = Stopwatch.StartNew();
    var rows = ReadRows(file).Where(r => r.Sp > 0 && r.Sp <= 21).ToList(); // ETL: loại SP ≤ 0 và ngoại lai > 21
    var train = rows.Where(r => r.Split == "train").Select(ToHistory).ToList();
    var val = rows.Where(r => r.Split == "val").ToList();
    var test = rows.Where(r => r.Split == "test").ToList();
    var actual = test.Select(r => r.Sp).ToList();

    var mean = train.Average(h => h.StoryPoints);
    var median = Median(train.Select(h => h.StoryPoints));
    var meanSp = HybridStoryPointEstimator.SnapToFibonacci(mean);
    var medianSp = HybridStoryPointEstimator.SnapToFibonacci(median);

    // KNN thuần: không ngưỡng, không LightGBM; không có láng giềng thì lấy Mean (LlmStoryPoints = mean).
    var knnOnly = new StoryPointEstimationOptions(MinHistoryForKnn: 0, MinHistoryForLightGbm: int.MaxValue, MinSimilarity: 0);
    var knnEstimates = estimator.EstimateBatch(test.Select(r => ToQuery(r, mean)).ToList(), train, knnOnly);
    var knn = knnEstimates.Select(e => (double)e.StoryPoints).ToList();
    var knnMedian = knnEstimates.Select(e => e.Neighbors.Count == 0 ? medianSp : (double)HybridStoryPointEstimator.SnapToFibonacci(WeightedMedian(e.Neighbors))).ToList();

    // Cấu hình mặc định của hệ thống: train ≥ 200 nên chạy LightGBM.
    var lgbm = estimator.EstimateBatch(test.Select(r => ToQuery(r, mean)).ToList(), train).ToList();
    if (lgbm.Any(e => e.Method != StoryPointMethods.LightGbm)) throw new InvalidOperationException($"{file}: không chạy LightGBM");

    // Dự án nhỏ: lấy ngẫu nhiên 100 task train, tầng KNN với ngưỡng mặc định, không đủ giống thì Mean (thay cho số LLM).
    var small = train.OrderBy(_ => sampler.Next()).Take(smallHistorySize).ToList();
    var smallMean = small.Average(h => h.StoryPoints);
    var hybridSmall = estimator.EstimateBatch(test.Select(r => ToQuery(r, smallMean)).ToList(), small).Select(e => (double)e.StoryPoints).ToList();

    // Hiệu chỉnh ngưỡng trên tập val: cosine lớn nhất ≥ t thì dùng KNN, ngược lại dùng Mean.
    var valKnn = estimator.EstimateBatch(val.Select(r => ToQuery(r, mean)).ToList(), train, knnOnly);
    for (int i = 0; i < val.Count; i++)
    {
        foreach (var t in thresholds)
        {
            var pred = valKnn[i].MaxSimilarity >= t && valKnn[i].Neighbors.Count > 0 ? valKnn[i].StoryPoints : medianSp;
            valErrorsByThreshold[t].Add(Math.Abs(pred - val[i].Sp));
        }
    }

    var results = new (string Name, List<double> Pred)[]
    {
        ("Mean", actual.Select(_ => (double)meanSp).ToList()),
        ("Median", actual.Select(_ => (double)medianSp).ToList()),
        ("KNN", knn),
        ("KNNMedian", knnMedian),
        ("LightGBM", lgbm.Select(e => (double)e.StoryPoints).ToList()),
        ("HybridN100", hybridSmall)
    };
    foreach (var (name, pred) in results)
    {
        if (!pooled.TryGetValue(name, out var errs)) pooled[name] = errs = [];
        errs.AddRange(pred.Select((p, i) => Math.Abs(p - actual[i])));
    }

    lines.Add($"| {Path.GetFileNameWithoutExtension(file)} | {train.Count} | {test.Count} | "
        + string.Join(" | ", results.Select(r => Fmt(Mae(r.Pred, actual))))
        + $" | {sw.Elapsed.TotalSeconds:0.0} |");
    Console.Error.WriteLine($"{Path.GetFileName(file)} xong sau {sw.Elapsed.TotalSeconds:0.0}s");
}

Console.WriteLine("### MAE trên tập test (SP sau khi làm tròn Fibonacci; thấp hơn là tốt hơn)");
Console.WriteLine();
lines.ForEach(Console.WriteLine);
Console.WriteLine();
Console.WriteLine("### Gộp toàn bộ 16 dự án");
Console.WriteLine();
Console.WriteLine("| Phương pháp | MAE | MdAE | Số issue test |");
Console.WriteLine("|---|---|---|---|");
foreach (var (name, errs) in pooled)
{
    Console.WriteLine($"| {name} | {Fmt(errs.Average())} | {Fmt(Median(errs))} | {errs.Count} |");
}

Console.WriteLine();
Console.WriteLine("### Hiệu chỉnh ngưỡng cosine trên tập val (KNN nếu cosine lớn nhất ≥ t, ngược lại Median)");
Console.WriteLine();
Console.WriteLine("| t | MAE val |");
Console.WriteLine("|---|---|");
foreach (var (t, errs) in valErrorsByThreshold)
{
    Console.WriteLine($"| {t:0.0} | {Fmt(errs.Average())} |");
}

return 0;

static IEnumerable<Row> ReadRows(string path)
{
    using var parser = new TextFieldParser(path) { HasFieldsEnclosedInQuotes = true };
    parser.SetDelimiters(",");
    var header = parser.ReadFields()!;
    int key = Array.IndexOf(header, "issuekey"), title = Array.IndexOf(header, "title"), desc = Array.IndexOf(header, "description"),
        sp = Array.IndexOf(header, "storypoint"), split = Array.IndexOf(header, "split_mark");
    while (!parser.EndOfData)
    {
        var f = parser.ReadFields()!;
        if (double.TryParse(f[sp], NumberStyles.Float, CultureInfo.InvariantCulture, out var points))
        {
            yield return new Row(f[key], f[title], f[desc], points, f[split]);
        }
    }
}

static StoryPointHistoryItem ToHistory(Row r) => new(r.Key, r.Key, r.Title, r.Description, null, 0, 0, r.Sp);

static StoryPointQuery ToQuery(Row r, double fallback) => new(r.Key, r.Title, r.Description, null, 0, 0, fallback);

static double Mae(IReadOnlyList<double> pred, IReadOnlyList<double> actual) => pred.Select((p, i) => Math.Abs(p - actual[i])).Average();

static double Median(IEnumerable<double> values)
{
    var s = values.OrderBy(v => v).ToList();
    return s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
}

static double WeightedMedian(IReadOnlyList<StoryPointNeighbor> neighbors)
{
    var sorted = neighbors.OrderBy(n => n.StoryPoints).ToList();
    var half = sorted.Sum(n => n.Weight) / 2;
    double acc = 0;
    foreach (var n in sorted)
    {
        acc += n.Weight;
        if (acc >= half) return n.StoryPoints;
    }

    return sorted[^1].StoryPoints;
}

static string Fmt(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

internal sealed record Row(string Key, string Title, string Description, double Sp, string Split);
