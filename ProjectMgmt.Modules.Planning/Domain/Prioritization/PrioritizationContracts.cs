namespace Planning.Domain.Prioritization;

public enum CriterionDirection
{
    Benefit = 0,
    Cost = 1
}

public sealed record PrioritizationCriterionDefinition(
    string Code,
    string NameVi,
    CriterionDirection Direction);

public static class DefaultScrumCriteria
{
    public const string BusinessValue = "BusinessValue";
    public const string TimeCriticality = "TimeCriticality";
    public const string RiskReduction = "RiskReduction";
    public const string StoryPoints = "StoryPoints";

    public static readonly IReadOnlyList<PrioritizationCriterionDefinition> All =
    [
        new(BusinessValue, "Giá trị nghiệp vụ", CriterionDirection.Benefit),
        new(TimeCriticality, "Tính cấp bách thời gian", CriterionDirection.Benefit),
        new(RiskReduction, "Giảm thiểu rủi ro", CriterionDirection.Benefit),
        new(StoryPoints, "Chi phí / Story Points", CriterionDirection.Cost)
    ];
}

public sealed record BwmCriteriaWeightsRequest(
    string BestCriterion,
    string WorstCriterion,
    IReadOnlyDictionary<string, double> BestToOthers,
    IReadOnlyDictionary<string, double> OthersToWorst,
    IReadOnlyList<PrioritizationCriterionDefinition>? Criteria = null);

public sealed record BwmWeightsResult(
    IReadOnlyDictionary<string, double> Weights,
    double XiStar,
    double InputConsistencyRatio,
    double RatioConsistencyIndex,
    bool IsConsistent,
    string ConsistencyNoteVi,
    double SolveDurationMs);

public sealed record TopsisTaskInput(
    string TaskId,
    string? IssueKey,
    string Title,
    double BusinessValue,
    double TimeCriticality,
    double RiskReduction,
    double StoryPoints,
    string? CurrentPriority = null);

public sealed record TopsisCriterionBreakdown(
    string CriterionCode,
    double RawValue,
    double NormalizedR,
    double Weight,
    double WeightedV,
    double IdealBestV,
    double IdealWorstV);

public sealed record TopsisRankedTaskResult(
    string TaskId,
    string? IssueKey,
    string Title,
    int Rank,
    double TopsisScore,
    double DistanceToIdealBest,
    double DistanceToIdealWorst,
    string MappedPriorityLabel,
    IReadOnlyDictionary<string, TopsisCriterionBreakdown> Breakdown);

public sealed record TopsisRankingResult(
    BwmWeightsResult WeightsUsed,
    IReadOnlyDictionary<string, double> ColumnNorms,
    IReadOnlyDictionary<string, double> IdealBest,
    IReadOnlyDictionary<string, double> IdealWorst,
    IReadOnlyList<TopsisRankedTaskResult> RankedTasks,
    double SolveDurationMs);
