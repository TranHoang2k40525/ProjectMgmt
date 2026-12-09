using System.Text;

namespace Planning.Application.Estimation;

/// <summary>
/// Vector TF-IDF trên tập task lịch sử để đo cosine giữa task mới và task cũ.
/// tf = số lần xuất hiện, idf(t) = ln((1 + N) / (1 + df(t))) + 1 (công thức smooth của scikit-learn),
/// N = số task lịch sử, df(t) = số task lịch sử có từ t. Từ chưa gặp có df = 0 nên vẫn được tính vào độ dài vector.
/// </summary>
public sealed class TfIdfIndex
{
    private readonly Dictionary<string, int> _documentFrequency = new(StringComparer.Ordinal);
    private readonly int _documentCount;

    public TfIdfIndex(IEnumerable<string> documents)
    {
        foreach (var doc in documents)
        {
            _documentCount++;
            foreach (var term in Tokenize(doc).Distinct(StringComparer.Ordinal))
            {
                _documentFrequency[term] = _documentFrequency.GetValueOrDefault(term) + 1;
            }
        }
    }

    public double Idf(string term) =>
        Math.Log((1.0 + _documentCount) / (1.0 + _documentFrequency.GetValueOrDefault(term))) + 1.0;

    public SparseVector Vectorize(string text)
    {
        var weights = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var term in Tokenize(text))
        {
            weights[term] = weights.GetValueOrDefault(term) + 1.0;
        }

        foreach (var term in weights.Keys.ToList())
        {
            weights[term] *= Idf(term);
        }

        return new SparseVector(weights, Math.Sqrt(weights.Values.Sum(w => w * w)));
    }

    public static double Cosine(SparseVector a, SparseVector b)
    {
        if (a.Norm <= 1e-12 || b.Norm <= 1e-12) return 0.0;
        var (small, large) = a.Weights.Count <= b.Weights.Count ? (a, b) : (b, a);
        double dot = 0;
        foreach (var (term, w) in small.Weights)
        {
            if (large.Weights.TryGetValue(term, out var other)) dot += w * other;
        }

        return dot / (a.Norm * b.Norm);
    }

    /// <summary>Chữ thường, tách theo ký tự không phải chữ/số, bỏ token 1 ký tự. Giữ dấu tiếng Việt (mỗi âm tiết là 1 token).</summary>
    public static IEnumerable<string> Tokenize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;
        var normalized = text.Normalize(NormalizationForm.FormC).ToLowerInvariant();
        var sb = new StringBuilder();
        foreach (var ch in normalized.Append(' '))
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                continue;
            }

            if (sb.Length > 1) yield return sb.ToString();
            sb.Clear();
        }
    }
}

public sealed record SparseVector(IReadOnlyDictionary<string, double> Weights, double Norm);
