using System.ComponentModel.DataAnnotations;

namespace ProjectMgmt.Solution.Dtos.Ai;

public sealed class BwmConfigDto
{
    [Required]
    public string BestCriterion { get; set; } = "BusinessValue";

    [Required]
    public string WorstCriterion { get; set; } = "StoryPoints";

    [Required]
    public Dictionary<string, double> BestToOthers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [Required]
    public Dictionary<string, double> OthersToWorst { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class BwmConfigResponseDto
{
    public Guid ProjectId { get; set; }
    public bool IsSavedCustom { get; set; }
    public BwmConfigDto Input { get; set; } = new();
    public Dictionary<string, double> Weights { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public double XiStar { get; set; }
    public double InputConsistencyRatio { get; set; }
    public double RatioConsistencyIndex { get; set; }
    public bool IsConsistent { get; set; }
    public string ConsistencyNoteVi { get; set; } = string.Empty;
    public double SolveDurationMs { get; set; }
    public List<CriterionDefinitionDto> Criteria { get; set; } = [];
}

public sealed class CriterionDefinitionDto
{
    public string Code { get; set; } = string.Empty;
    public string NameVi { get; set; } = string.Empty;
    public string Direction { get; set; } = "Benefit";
}

public sealed class PrioritizationTaskItemInputDto
{
    [Required]
    public string TaskId { get; set; } = string.Empty;

    public string? IssueKey { get; set; }

    [Required]
    public string Title { get; set; } = string.Empty;

    [Range(0, 100)]
    public double BusinessValue { get; set; } = 5;

    [Range(0, 100)]
    public double TimeCriticality { get; set; } = 5;

    [Range(0, 100)]
    public double RiskReduction { get; set; } = 3;

    [Range(0.5, 100)]
    public double StoryPoints { get; set; } = 3;

    public string? CurrentPriority { get; set; }
    public string? StatusName { get; set; }
    public Guid? SprintId { get; set; }
}

public sealed class RankTasksRequestDto
{
    public Guid? SprintId { get; set; }
    public bool IncludeBacklogOnly { get; set; }
    public bool PersistCriteria { get; set; } = true;
    public BwmConfigDto? BwmOverride { get; set; }
    public List<PrioritizationTaskItemInputDto>? Tasks { get; set; }
}

public sealed class TopsisCriterionBreakdownDto
{
    public string CriterionCode { get; set; } = string.Empty;
    public double RawValue { get; set; }
    public double NormalizedR { get; set; }
    public double Weight { get; set; }
    public double WeightedV { get; set; }
    public double IdealBestV { get; set; }
    public double IdealWorstV { get; set; }
}

public sealed class TopsisRankedTaskItemDto
{
    public string TaskId { get; set; } = string.Empty;
    public string? IssueKey { get; set; }
    public string Title { get; set; } = string.Empty;
    public int Rank { get; set; }
    public double TopsisScore { get; set; }
    public double DistanceToIdealBest { get; set; }
    public double DistanceToIdealWorst { get; set; }
    public string MappedPriorityLabel { get; set; } = "Medium";
    public string? CurrentPriority { get; set; }
    public double WsjfScore { get; set; }
    public int WsjfRank { get; set; }
    public Dictionary<string, TopsisCriterionBreakdownDto> Breakdown { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class StabilityComparisonDto
{
    public string PerturbedTaskId { get; set; } = string.Empty;
    public string PerturbedTaskTitle { get; set; } = string.Empty;
    public double OriginalStoryPoints { get; set; }
    public double PerturbedStoryPoints { get; set; }
    public double TopsisKendallsTau { get; set; }
    public double WsjfKendallsTau { get; set; }
    public string SummaryVi { get; set; } = string.Empty;
}

public sealed class RankTasksResponseDto
{
    public Guid ProjectId { get; set; }
    public BwmConfigResponseDto Bwm { get; set; } = new();
    public Dictionary<string, double> ColumnNorms { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, double> IdealBest { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, double> IdealWorst { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<TopsisRankedTaskItemDto> RankedTasks { get; set; } = [];
    public StabilityComparisonDto? StabilityCheck { get; set; }
    public double SolveDurationMs { get; set; }
}

public sealed class ApplyPrioritizationItemDto
{
    [Required]
    public Guid IssueId { get; set; }

    public int Rank { get; set; }
    public double TopsisScore { get; set; }
    public string MappedPriorityLabel { get; set; } = "Medium";
    public double BusinessValue { get; set; }
    public double TimeCriticality { get; set; }
    public double RiskReduction { get; set; }
    public double StoryPoints { get; set; }
}

public sealed class ApplyPrioritizationRequestDto
{
    [Required, MinLength(1)]
    public List<ApplyPrioritizationItemDto> Items { get; set; } = [];

    public bool UpdatePriorityLabels { get; set; } = true;
    public bool ReorderBacklogRank { get; set; } = true;
}

public sealed class ApplyPrioritizationResponseDto
{
    public int UpdatedCount { get; set; }
    public string Message { get; set; } = string.Empty;
}
