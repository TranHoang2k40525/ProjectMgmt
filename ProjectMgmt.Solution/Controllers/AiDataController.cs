using DeliveryIntelligence.Application.Dto;
using DeliveryIntelligence.Application.IServices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using ProjectMgmt.IdentityAccess.Contracts;

namespace ProjectMgmt.Solution.Controllers;

[Authorize]
[Route("api/ai-data")]
public class AiDataController(
    IDatasetService datasets,
    IDataCleaningService cleaning,
    IDatasetReviewService review,
    ICurrentUserContext currentUser,
    IPermissionEvaluator permissions) : ApiControllerBase, IAsyncActionFilter
{
    [NonAction]
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!currentUser.UserId.HasValue)
        {
            context.Result = Unauthorized();
            return;
        }

        if (!await permissions.HasPermissionAsync(currentUser.UserId.Value, "ai.dataset.manage", "System", null))
        {
            context.Result = Forbid();
            return;
        }

        await next();
    }

    [HttpGet("datasets")]
    public async Task<ActionResult<IReadOnlyList<DatasetDto>>> ListDatasets() => Ok(await datasets.ListDatasetsAsync());

    [HttpPost("datasets")]
    public async Task<ActionResult<DatasetDto>> CreateDataset(CreateDatasetDto request) =>
        FromResult(await datasets.CreateDatasetAsync(request, currentUser.UserId!.Value));

    [HttpGet("datasets/{id:guid}/versions")]
    public async Task<ActionResult<IReadOnlyList<DatasetVersionDto>>> ListVersions(Guid id) => FromResult(await datasets.ListVersionsAsync(id));

    [HttpPost("datasets/{id:guid}/versions")]
    public async Task<ActionResult<DatasetVersionDto>> CreateVersion(Guid id, CreateDatasetVersionDto request) => FromResult(await datasets.CreateVersionAsync(id, request));

    [HttpGet("versions/{id:guid}")]
    public async Task<ActionResult<DatasetVersionDto>> GetVersion(Guid id) => FromResult(await datasets.GetVersionAsync(id));

    [HttpGet("versions/{id:guid}/samples")]
    public async Task<ActionResult<PagedResultDto<DatasetSampleDto>>> ListSamples(Guid id, [FromQuery] SampleQueryDto query) => FromResult(await datasets.ListSamplesAsync(id, query));

    [HttpPost("versions/{id:guid}/samples")]
    public async Task<ActionResult<DatasetSampleDto>> AddSample(Guid id, SaveDatasetSampleDto request) => FromResult(await datasets.AddSampleAsync(id, request));

    [HttpGet("samples/{id:guid}")]
    public async Task<ActionResult<DatasetSampleDto>> GetSample(Guid id) => FromResult(await datasets.GetSampleAsync(id));

    [HttpPut("samples/{id:guid}")]
    public async Task<ActionResult<DatasetSampleDto>> UpdateSample(Guid id, SaveDatasetSampleDto request) => FromResult(await datasets.UpdateSampleAsync(id, request));

    [HttpGet("cleaning-rules")]
    public async Task<ActionResult<IReadOnlyList<CleaningRuleDto>>> ListRules() => Ok(await cleaning.ListRulesAsync());

    [HttpPost("cleaning-rules")]
    public async Task<ActionResult<CleaningRuleDto>> CreateRule(CreateCleaningRuleDto request) => FromResult(await cleaning.CreateRuleAsync(request));

    [HttpPut("cleaning-rules/{id:guid}")]
    public async Task<ActionResult<CleaningRuleDto>> UpdateRule(Guid id, UpdateCleaningRuleDto request) => FromResult(await cleaning.UpdateRuleAsync(id, request));

    [HttpPost("versions/{id:guid}/clean")]
    public async Task<ActionResult<CleaningRunSummaryDto>> Clean(Guid id) => FromResult(await cleaning.RunAsync(id));

    [HttpGet("samples/{id:guid}/flags")]
    public async Task<ActionResult<IReadOnlyList<QualityFlagDto>>> SampleFlags(Guid id) => FromResult(await cleaning.GetSampleFlagsAsync(id));

    [HttpGet("versions/{id:guid}/flags")]
    public async Task<ActionResult<IReadOnlyList<QualityFlagDto>>> VersionFlags(Guid id, [FromQuery] bool unresolvedOnly = false) => FromResult(await review.GetVersionFlagsAsync(id, unresolvedOnly));

    [HttpPost("flags/{id:guid}/resolve")]
    public async Task<ActionResult<QualityFlagDto>> ResolveFlag(Guid id) => FromResult(await cleaning.ResolveFlagAsync(id, currentUser.UserId!.Value));

    [HttpPost("samples/{id:guid}/approve")]
    public async Task<ActionResult<DatasetSampleDto>> Approve(Guid id, ApproveSampleDto request) => FromResult(await review.ApproveAsync(id, request, currentUser.UserId!.Value));

    [HttpPost("samples/{id:guid}/reject")]
    public async Task<ActionResult<DatasetSampleDto>> Reject(Guid id, RejectSampleDto request) => FromResult(await review.RejectAsync(id, request, currentUser.UserId!.Value));

    [HttpPost("versions/{id:guid}/freeze")]
    public async Task<ActionResult<DatasetVersionDto>> Freeze(Guid id, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] FreezeVersionDto? request) => FromResult(await review.FreezeAsync(id, request ?? new FreezeVersionDto()));
}
