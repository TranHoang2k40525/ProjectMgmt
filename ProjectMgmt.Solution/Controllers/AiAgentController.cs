namespace ProjectMgmt.Solution.Controllers;

using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Planning.Infrastructure;
using ProjectMgmt.Core.Ai;
using ProjectMgmt.Core.Security;
using ProjectMgmt.Core.Staging;
using ProjectMgmt.IdentityAccess.Contracts;
using ProjectMgmt.Solution.Dtos.Ai;
using ProjectMgmt.Solution.Security;
using ProjectMgmt.Solution.Services.Ai;

[ApiController]
[Authorize]
[Route("api/ai/agent")]
public class AiAgentController : ControllerBase
{
    private static readonly JsonSerializerOptions SseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly IAiSprintDecompositionService _decompositionService;
    private readonly IAiDocumentTextExtractor _textExtractor;
    private readonly IStateStagingService _stagingService;
    private readonly PlanningDbContext _planningDb;
    private readonly ProjectAccess _projectAccess;
    private readonly ICurrentUserContext _currentUser;
    private readonly IUserLookupService _userLookup;
    private readonly ILogger<AiAgentController> _logger;
    private readonly IAiSprintCommitCoordinator? _commitCoordinator;
    private readonly IAiTokenUsageTracker? _tokenTracker;
    private readonly IAiConversationSessionStore? _sessionStore;
    private readonly AiQuotaOptions? _quotaOptions;
    private readonly IAiTaskQuickActionService? _quickActionService;

    public AiAgentController(
        IAiSprintDecompositionService decompositionService,
        IAiDocumentTextExtractor textExtractor,
        IStateStagingService stagingService,
        PlanningDbContext planningDb,
        ProjectAccess projectAccess,
        ICurrentUserContext currentUser,
        IUserLookupService userLookup,
        ILogger<AiAgentController> logger,
        IAiSprintCommitCoordinator? commitCoordinator = null,
        IAiTokenUsageTracker? tokenTracker = null,
        IAiConversationSessionStore? sessionStore = null,
        IOptions<AiOptions>? aiOptions = null,
        IAiTaskQuickActionService? quickActionService = null)
    {
        _decompositionService = decompositionService;
        _textExtractor = textExtractor;
        _stagingService = stagingService;
        _planningDb = planningDb;
        _projectAccess = projectAccess;
        _currentUser = currentUser;
        _userLookup = userLookup;
        _logger = logger;
        _commitCoordinator = commitCoordinator;
        _tokenTracker = tokenTracker;
        _sessionStore = sessionStore;
        _quotaOptions = aiOptions?.Value?.Quota;
        _quickActionService = quickActionService;
    }

    /// <summary>
    /// Initiates real-time Server-Sent Events (SSE) streaming for AI sprint decomposition.
    /// Emits progress steps (15%, 35%, 55%, 75%, 100%), tool calls, reasoning thoughts, and staged proposal.
    /// </summary>
    [HttpPost("decompose/stream")]
    [Consumes("multipart/form-data")]
    public async Task DecomposeStream([FromForm] AiDecomposeStreamRequest request)
    {
        var ct = HttpContext.RequestAborted;
        var stopwatch = Stopwatch.StartNew();

        var userId = _currentUser.UserId;
        if (!userId.HasValue || userId.Value == Guid.Empty)
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (request.ProjectId == Guid.Empty)
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers["Cache-Control"] = "no-cache, no-transform";
        Response.Headers["X-Accel-Buffering"] = "no";
        Response.Headers["Connection"] = "keep-alive";

        var bufferingFeature = HttpContext.Features.Get<IHttpResponseBodyFeature>();
        bufferingFeature?.DisableBuffering();

        async Task EmitEventAsync<T>(string eventType, T data)
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                var json = JsonSerializer.Serialize(data, SseJsonOptions);
                var payload = $"event: {eventType}\ndata: {json}\n\n";
                var bytes = Encoding.UTF8.GetBytes(payload);
                await Response.Body.WriteAsync(bytes, 0, bytes.Length, ct);
                await Response.Body.FlushAsync(ct);
            }
            catch (OperationCanceledException)
            {
                // Disconnection during write/flush
            }
            catch (Exception) when (HttpContext.RequestAborted.IsCancellationRequested)
            {
                // Socket abort
            }
        }

        // Hội thoại có trạng thái: tái sử dụng phiên Redis cũ nếu client gửi kèm SessionId hợp lệ
        var requestedSessionId = request.SessionId?.Trim();
        var sessionId = !string.IsNullOrWhiteSpace(requestedSessionId) && requestedSessionId.StartsWith("sprint_ai_", StringComparison.Ordinal)
            ? requestedSessionId
            : $"sprint_ai_{Guid.NewGuid():N}";
        AiSprintProposalDto? existingProposal = null;

        try
        {
            if (request.ProjectId == Guid.Empty)
            {
                await EmitEventAsync(AiSseEventTypes.Error, new AiErrorPayload("INVALID_PROJECT_ID", "Mã dự án không hợp lệ."));
                return;
            }

            var project = await _planningDb.Projects.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == request.ProjectId && !p.IsDeleted, ct);

            if (project == null)
            {
                await EmitEventAsync(AiSseEventTypes.Error, new AiErrorPayload("PROJECT_NOT_FOUND", "Dự án không tồn tại hoặc đã bị xóa."));
                return;
            }

            if (!await HasAiWriteAccessAsync(request.ProjectId, project.LeadUserId, userId.Value))
            {
                await EmitEventAsync(AiSseEventTypes.Error, new AiErrorPayload("FORBIDDEN", "Bạn không có quyền sử dụng Trợ Lý AI để phân tách hoặc khởi tạo công việc trong dự án này."));
                return;
            }

            var scope = new ProjectScopeContext(project.OrgId, request.ProjectId, userId.Value);
            ProjectScopeGuard.Validate(scope, project.OrgId, request.ProjectId);

            var quotaCheck = _tokenTracker?.CheckPreExecutionQuota(userId.Value, request.ProjectId, _quotaOptions);
            if (quotaCheck is { Allowed: false })
            {
                await EmitEventAsync(
                    AiSseEventTypes.Error,
                    new AiErrorPayload(quotaCheck.ErrorCode ?? "RATE_LIMIT_EXCEEDED", quotaCheck.Message ?? "Đã vượt giới hạn sử dụng AI cho phép."));
                return;
            }

            if (!string.IsNullOrWhiteSpace(requestedSessionId) && requestedSessionId.StartsWith("sprint_ai_", StringComparison.Ordinal))
            {
                existingProposal = await _stagingService.GetProposalAsync<AiSprintProposalDto>(sessionId, ct);
                // Khóa cứng phiên theo (OrganizationId, ProjectId, UserId) để không đọc nhầm ngữ cảnh
                var redisScopeMismatch = existingProposal != null &&
                    ((existingProposal.ProjectId != Guid.Empty && existingProposal.ProjectId != request.ProjectId) ||
                     (existingProposal.OrganizationId.HasValue && existingProposal.OrganizationId.Value != Guid.Empty && existingProposal.OrganizationId.Value != project.OrgId) ||
                     (existingProposal.UserId.HasValue && existingProposal.UserId.Value != Guid.Empty && existingProposal.UserId.Value != userId.Value));

                if (redisScopeMismatch)
                {
                    existingProposal = null;
                    sessionId = $"sprint_ai_{Guid.NewGuid():N}";
                }
                else if (existingProposal == null && _sessionStore != null)
                {
                    // Redis miss / hết TTL -> khôi phục từ MySQL nếu đúng chủ sở hữu
                    var (dbProposal, isForbidden) = await _sessionStore.GetProposalWithOwnershipCheckAsync(
                        sessionId,
                        userId.Value,
                        project.OrgId,
                        ct);

                    if (isForbidden || (dbProposal != null && dbProposal.ProjectId != request.ProjectId))
                    {
                        existingProposal = null;
                        sessionId = $"sprint_ai_{Guid.NewGuid():N}";
                    }
                    else if (dbProposal != null)
                    {
                        existingProposal = dbProposal;
                        await _stagingService.SaveProposalAsync(sessionId, existingProposal, TimeSpan.FromHours(2), ct);
                    }
                }
            }

            var userDisplay = await _userLookup.GetDisplayInfoAsync(userId.Value);
            var actorName = userDisplay?.DisplayName ?? "Thành viên Scrum";

            // Step 0: Emit session_init
            await EmitEventAsync(AiSseEventTypes.SessionInit, new AiSessionInitPayload(
                sessionId,
                request.ProjectId,
                actorName,
                DateTime.UtcNow));

            // Step 1: Tiếp nhận & Phân tích đầu vào cụ thể (15%)
            var step1PreviewText = (request.Prompt ?? request.Text ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            if (step1PreviewText.Length > 48) step1PreviewText = step1PreviewText[..48].TrimEnd() + "...";
            var step1Label = request.File != null
                ? $"Phân tích · Tệp đính kèm — Đọc \"{request.File.FileName}\""
                : (!string.IsNullOrWhiteSpace(step1PreviewText)
                    ? $"Phân tích · Định tuyến Ý định — Đọc yêu cầu \"{step1PreviewText}\""
                    : "Phân tích · Tài liệu đầu vào — Trích xuất nội dung văn bản");
            await EmitEventAsync(AiSseEventTypes.StepProgress, new AiStepProgressPayload(
                1, 5, "INGEST_DOCUMENTS", step1Label, 15, "Đang kiểm tra an toàn đầu vào và trích xuất ngữ cảnh..."));

            string extractedContent;
            try
            {
                var inputText = !string.IsNullOrWhiteSpace(request.Text)
                    ? request.Text
                    : request.Prompt;
                extractedContent = await _textExtractor.ExtractAsync(request.File, inputText, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Lỗi trích xuất tài liệu tại Step 1");
                await EmitEventAsync(AiSseEventTypes.Error, new AiErrorPayload("DOCUMENT_EXTRACTION_FAILED", ex.Message, 1));
                return;
            }

            // Steps 2 through 5: Orchestrated Decomposition Pipeline
            await _decompositionService.ExecutePipelineAsync(
                sessionId: sessionId,
                scope: scope,
                targetSprintId: request.TargetSprintId,
                extractedDocumentContent: extractedContent,
                userPrompt: request.Prompt,
                onStepProgress: async (stepIdx, stepName, labelVi, percent, detail) =>
                {
                    await EmitEventAsync(AiSseEventTypes.StepProgress, new AiStepProgressPayload(
                        stepIdx, 5, stepName, labelVi, percent, detail));
                },
                onToolCall: async (toolName, toolArgs, summaryVi, durMs) =>
                {
                    var (actionVerb, targetLabel, detailPreview) = BuildToolTraceMetadata(toolName, toolArgs, summaryVi);
                    await EmitEventAsync(AiSseEventTypes.ToolCall, new AiToolCallPayload(
                        toolName, toolArgs, summaryVi, durMs, actionVerb, targetLabel, detailPreview));
                },
                onThoughtDelta: async delta =>
                {
                    await EmitEventAsync(AiSseEventTypes.ThoughtStream, new AiThoughtDeltaPayload(
                        delta, delta.Length));
                },
                onProposalReady: async proposal =>
                {
                    proposal.OrganizationId = scope.OrganizationId;
                    proposal.ProjectId = scope.ProjectId;
                    proposal.UserId = scope.UserId;

                    if (proposal.PendingRemovalPlan != null
                        && string.Equals(proposal.PendingRemovalPlan.Status, "pending", StringComparison.OrdinalIgnoreCase))
                    {
                        var isLead = project.LeadUserId == userId.Value;
                        var allowDelete = isLead || await _projectAccess.AllowsAsync(project.Id, "issue.delete");
                        var allowDetach = isLead
                            || await _projectAccess.AllowsAsync(project.Id, "issue.update")
                            || await _projectAccess.AllowsAsync(project.Id, "sprint.create")
                            || await _projectAccess.AllowsAsync(project.Id, "project.update");

                        var plan = proposal.PendingRemovalPlan;
                        plan.CanDelete = allowDelete;
                        plan.CanDetachToBacklog = allowDetach && plan.Candidates.Any(c => c.SprintId.HasValue);

                        if (!plan.CanDelete && !plan.CanDetachToBacklog)
                        {
                            var backlogOnlyWithoutDelete = !allowDelete && allowDetach && !plan.Candidates.Any(c => c.SprintId.HasValue);
                            var rbacDeniedMsg = backlogOnlyWithoutDelete
                                ? "Bạn không có quyền xóa vĩnh viễn công việc (`issue.delete`). Các công việc được chọn hiện đang nằm trong Kho Backlog (không thuộc Sprint nào nên không thể gỡ về Backlog)."
                                : "Bạn không có quyền gỡ công việc khỏi Sprint hoặc xóa công việc trong dự án này (yêu cầu quyền cập nhật/xóa công việc hoặc vai trò Quản lý).";

                            proposal.PendingRemovalPlan = null;
                            proposal.TriggerAction = "none";
                            proposal.AssistantReply = rbacDeniedMsg;
                            var lastTurn = proposal.ConversationHistory?.LastOrDefault(t => t.Role == "assistant");
                            if (lastTurn != null)
                            {
                                lastTurn.RemovalPlan = null;
                                lastTurn.ActionType = "none";
                                lastTurn.Content = rbacDeniedMsg;
                            }
                        }
                        else
                        {
                            if (string.Equals(plan.RequestedMode, "soft_delete", StringComparison.OrdinalIgnoreCase) && !plan.CanDelete && plan.CanDetachToBacklog)
                            {
                                plan.RequestedMode = "detach_to_backlog";
                                var count = plan.Candidates.Count;
                                var keys = string.Join(", ", plan.Candidates.Take(5).Select(c => c.IssueKey));
                                var more = count > 5 ? $" và {count - 5} công việc khác" : string.Empty;
                                var detachOnlyMsg = $"Bạn không có quyền xóa vĩnh viễn công việc (`issue.delete`), nên hệ thống chỉ hỗ trợ **Gỡ về Kho Backlog** cho {count} công việc đang thuộc Sprint ({keys}{more}). Vui lòng kiểm tra và nhấn nút xác nhận Gỡ về Backlog ở thẻ bên dưới.";
                                proposal.AssistantReply = detachOnlyMsg;
                                var assistantTurn = proposal.ConversationHistory?.LastOrDefault(t => t.Role == "assistant");
                                if (assistantTurn != null)
                                {
                                    assistantTurn.Content = detachOnlyMsg;
                                }
                            }
                            else if (string.Equals(plan.RequestedMode, "detach_to_backlog", StringComparison.OrdinalIgnoreCase) && !plan.CanDetachToBacklog && plan.CanDelete)
                            {
                                plan.RequestedMode = "soft_delete";
                            }

                            var lastTurn = proposal.ConversationHistory?.LastOrDefault(t => t.Role == "assistant");
                            if (lastTurn != null)
                            {
                                lastTurn.RemovalPlan = plan;
                            }
                        }
                    }

                    await _stagingService.SaveProposalAsync(sessionId, proposal, TimeSpan.FromHours(2), ct);
                    await EmitEventAsync(AiSseEventTypes.ProposalReady, proposal);
                },
                model: request.Model,
                cancellationToken: ct,
                existingProposal: existingProposal);

            stopwatch.Stop();
            var stagedProposal = await _stagingService.GetProposalAsync<AiSprintProposalDto>(sessionId, ct);
            var taskCount = stagedProposal?.Tasks.Count ?? 0;
            var storyPoints = stagedProposal?.TotalStoryPoints ?? 0;
            var effectiveModel = request.Model ?? "Gemini 3.6 Flash";

            if (_sessionStore != null && stagedProposal != null)
            {
                await _sessionStore.SaveSessionStateAsync(scope, actorName, effectiveModel, stagedProposal, ct);
            }

            if (_tokenTracker != null)
            {
                var inputLen = (extractedContent?.Length ?? 0) + (request.Prompt?.Length ?? 0);
                var estPromptTokens = Math.Max(250, inputLen / 4);
                var estCompletionTokens = Math.Max(400, taskCount * 140);
                _tokenTracker.RecordUsage(new AiUsageRecord(
                    SessionId: sessionId,
                    UserId: userId.Value,
                    ProjectId: request.ProjectId,
                    Model: effectiveModel,
                    PromptTokens: estPromptTokens,
                    CompletionTokens: estCompletionTokens,
                    DurationMs: stopwatch.ElapsedMilliseconds,
                    Success: true,
                    TimestampUtc: DateTime.UtcNow,
                    OperationName: "DecomposeSprint"));

                if (stagedProposal != null)
                {
                    _tokenTracker.RecordSession(new AiSessionSummary(
                        SessionId: sessionId,
                        ProjectId: request.ProjectId,
                        CreatedByUserId: userId.Value,
                        CreatedByName: actorName,
                        SprintGoal: stagedProposal.SprintGoal,
                        TaskCount: taskCount,
                        TotalStoryPoints: storyPoints,
                        Model: effectiveModel,
                        CreatedAtUtc: DateTime.UtcNow,
                        Title: AiIndexedMemoryEngine.BuildSessionTitle(stagedProposal),
                        TurnCount: stagedProposal.ConversationHistory?.Count ?? 0,
                        MemoryCount: stagedProposal.IndexedMemories?.Count ?? 0,
                        UpdatedAtUtc: DateTime.UtcNow,
                        LastIntent: stagedProposal.Intent));
                }
            }

            await EmitEventAsync(AiSseEventTypes.Completed, new AiCompletedPayload(
                sessionId,
                stopwatch.ElapsedMilliseconds,
                taskCount,
                storyPoints));
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Phiên streaming SSE {SessionId} đã bị người dùng hủy bỏ.", sessionId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi nghiêm trọng trong luồng xử lý AI Agent decompose stream {SessionId}", sessionId);
            await EmitEventAsync(AiSseEventTypes.Error, new AiErrorPayload("INTERNAL_AGENT_ERROR", "Đã xảy ra lỗi hệ thống trong quá trình phân tách AI. Vui lòng thử lại."));
        }
    }

    /// <summary>
    /// Retrieves a currently staged proposal by sessionId, optionally slicing conversation history to the latest tailLimit turns.
    /// </summary>
    [HttpGet("proposal/{sessionId}")]
    public async Task<IActionResult> GetStagedProposal(string sessionId, [FromQuery] int? tailLimit = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return BadRequest(new { code = "INVALID_SESSION_ID", message = "Mã phiên không được để trống." });
        }

        var ct = HttpContext.RequestAborted;
        var userId = _currentUser.UserId;
        var (proposal, isForbidden) = await LoadScopedProposalAsync(sessionId, userId, ct);
        if (isForbidden)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Phiên hội thoại AI này thuộc về người dùng hoặc tổ chức khác." });
        }

        if (proposal == null)
        {
            return NotFound(new { code = "PROPOSAL_EXPIRED", message = "Phiên đề xuất không tồn tại hoặc đã hết hạn." });
        }

        if (!await _projectAccess.AllowsAsync(proposal.ProjectId, "project.read"))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Không có quyền truy cập." });
        }

        if (proposal.OrganizationId.HasValue && proposal.OrganizationId.Value != Guid.Empty)
        {
            var project = await _planningDb.Projects.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == proposal.ProjectId && !p.IsDeleted, ct);
            if (project == null || project.OrgId != proposal.OrganizationId.Value)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN_ORG_SCOPE", message = "Phiên hội thoại không thuộc tổ chức của dự án này." });
            }
        }

        return Ok(BuildScopedProposalView(proposal, tailLimit));
    }

    /// <summary>
    /// Tải phân trang ngược các lượt hội thoại cũ hơn theo kiểu Messenger (cursor beforeIndex + limit).
    /// </summary>
    [HttpGet("sessions/{sessionId}/messages")]
    public async Task<IActionResult> GetSessionMessages(
        string sessionId,
        [FromQuery] Guid projectId,
        [FromQuery] int? beforeIndex = null,
        [FromQuery] int limit = 12)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return BadRequest(new { code = "INVALID_SESSION_ID", message = "Mã phiên không được để trống." });
        }

        if (projectId == Guid.Empty)
        {
            return BadRequest(new { code = "INVALID_PROJECT_ID", message = "Thiếu mã dự án hợp lệ." });
        }

        if (!await _projectAccess.AllowsAsync(projectId, "project.read"))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Không có quyền truy cập dự án." });
        }

        var ct = HttpContext.RequestAborted;
        var userId = _currentUser.UserId;
        var (proposal, isForbidden) = await LoadScopedProposalAsync(sessionId, userId, ct);
        if (isForbidden)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Phiên hội thoại AI này thuộc về người dùng hoặc tổ chức khác." });
        }

        if (proposal == null)
        {
            return NotFound(new { code = "SESSION_NOT_FOUND", message = "Phiên hội thoại không tồn tại hoặc đã hết hạn." });
        }

        if (proposal.ProjectId != projectId)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN_PROJECT_SCOPE", message = "Phiên hội thoại không thuộc dự án hiện tại." });
        }

        if (proposal.OrganizationId.HasValue && proposal.OrganizationId.Value != Guid.Empty)
        {
            var project = await _planningDb.Projects.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == projectId && !p.IsDeleted, ct);
            if (project == null || project.OrgId != proposal.OrganizationId.Value)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN_ORG_SCOPE", message = "Phiên hội thoại không thuộc tổ chức của dự án này." });
            }
        }

        var history = proposal.ConversationHistory ?? [];
        var totalCount = history.Count;
        var take = Math.Clamp(limit, 1, 50);
        var endExclusive = beforeIndex.HasValue ? Math.Clamp(beforeIndex.Value, 0, totalCount) : totalCount;
        var startIndex = Math.Max(0, endExclusive - take);
        var count = Math.Max(0, endExclusive - startIndex);
        var slice = count > 0 ? history.GetRange(startIndex, count) : [];

        return Ok(new AiConversationMessagesPageDto
        {
            SessionId = proposal.SessionId,
            TotalCount = totalCount,
            OldestLoadedIndex = count > 0 ? startIndex : (totalCount > 0 ? Math.Min(endExclusive, totalCount - 1) : null),
            HasOlderMessages = startIndex > 0,
            Messages = slice
        });
    }

    private static AiSprintProposalDto BuildScopedProposalView(AiSprintProposalDto source, int? tailLimit)
    {
        var history = source.ConversationHistory ?? [];
        var totalTurns = history.Count;

        List<AiConversationTurnDto> slicedHistory;
        int? oldestIdx;
        bool hasOlder;

        if (tailLimit is > 0)
        {
            var cappedLimit = Math.Clamp(tailLimit.Value, 1, 50);
            var skip = Math.Max(0, totalTurns - cappedLimit);
            slicedHistory = history.Skip(skip).ToList();
            oldestIdx = totalTurns > 0 ? skip : null;
            hasOlder = skip > 0;
        }
        else
        {
            slicedHistory = history.ToList();
            oldestIdx = totalTurns > 0 ? 0 : null;
            hasOlder = false;
        }

        return new AiSprintProposalDto
        {
            SessionId = source.SessionId,
            OrganizationId = source.OrganizationId,
            ProjectId = source.ProjectId,
            UserId = source.UserId,
            TargetSprintId = source.TargetSprintId,
            SprintGoal = source.SprintGoal,
            Rationale = source.Rationale,
            Intent = source.Intent,
            AssistantReply = source.AssistantReply,
            RecommendedTarget = source.RecommendedTarget,
            TriggerAction = source.TriggerAction,
            ExportSpec = source.ExportSpec,
            ConversationHistory = slicedHistory,
            IndexedMemories = source.IndexedMemories,
            Tags = source.Tags,
            TotalEstimatedHours = source.TotalEstimatedHours,
            TotalStoryPoints = source.TotalStoryPoints,
            WorkflowName = source.WorkflowName,
            InitialStatus = source.InitialStatus,
            AppliedWorkflowStatuses = source.AppliedWorkflowStatuses,
            AppliedPriorities = source.AppliedPriorities,
            AppliedIssueTypes = source.AppliedIssueTypes,
            AppliedLabels = source.AppliedLabels,
            Tasks = source.Tasks,
            TotalConversationTurns = totalTurns,
            HasOlderMessages = hasOlder,
            OldestLoadedTurnIndex = oldestIdx,
            CreatedAtUtc = source.CreatedAtUtc
        };
    }

    /// <summary>
    /// Regenerates a single task based on user refinement instructions without altering other tasks.
    /// </summary>
    [HttpPost("regenerate-task")]
    public async Task<IActionResult> RegenerateTask([FromBody] AiRegenerateTaskRequest request)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var ct = HttpContext.RequestAborted;

        var userId = _currentUser.UserId;
        if (!userId.HasValue || userId.Value == Guid.Empty)
        {
            return Unauthorized(new { code = "UNAUTHORIZED", message = "Yêu cầu đăng nhập." });
        }

        var (proposal, isForbidden) = await LoadScopedProposalAsync(request.SessionId, userId, ct);
        if (isForbidden)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Phiên hội thoại AI này thuộc về thành viên hoặc tổ chức khác." });
        }

        if (proposal == null)
        {
            return NotFound(new { code = "PROPOSAL_EXPIRED", message = "Phiên đề xuất đã hết hạn. Vui lòng thực hiện phân tách lại." });
        }

        var project = await _planningDb.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == proposal.ProjectId && !p.IsDeleted, ct);
        if (project == null)
        {
            return NotFound(new { code = "PROJECT_NOT_FOUND", message = "Dự án liên quan không tồn tại hoặc đã bị xóa." });
        }

        if (IsScopeMismatch(proposal, userId.Value, project.OrgId))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Phiên hội thoại không khớp phạm vi người dùng hoặc tổ chức." });
        }

        if (!await HasAiWriteAccessAsync(proposal.ProjectId, project.LeadUserId, userId.Value))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Bạn không có quyền tinh chỉnh đề xuất công việc trên dự án này." });
        }

        if (InputGuardrail.ContainsPromptInjectionOrExfiltration(request.Feedback, out _) ||
            InputGuardrail.ContainsUnsafeScript(request.Feedback))
        {
            return BadRequest(new
            {
                code = "SECURITY_GUARDRAIL_BLOCKED",
                message = "Yêu cầu bị từ chối bởi bộ kiểm chuẩn an toàn: không cho phép ghi đè chỉ dẫn bảo mật, truy xuất bí mật hoặc chèn mã độc."
            });
        }

        var targetTask = proposal.Tasks?.FirstOrDefault(t => t.Id == request.TaskId);
        if (targetTask == null)
        {
            return NotFound(new { code = "TASK_NOT_FOUND", message = $"Không tìm thấy Task với Id '{request.TaskId}' trong đề xuất hiện tại." });
        }

        var scope = new ProjectScopeContext(project.OrgId, proposal.ProjectId, userId.Value);
        ProjectScopeGuard.Validate(scope, project.OrgId, proposal.ProjectId);

        var quotaCheck = _tokenTracker?.CheckPreExecutionQuota(userId.Value, proposal.ProjectId, _quotaOptions);
        if (quotaCheck is { Allowed: false })
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new
            {
                code = quotaCheck.ErrorCode ?? "RATE_LIMIT_EXCEEDED",
                message = quotaCheck.Message ?? "Đã vượt giới hạn sử dụng AI cho phép."
            });
        }

        try
        {
            var updatedTask = await _decompositionService.RegenerateSingleTaskAsync(
                proposal,
                request.TaskId,
                request.Feedback,
                scope,
                ct);

            await _stagingService.SaveProposalAsync(request.SessionId, proposal, TimeSpan.FromHours(2), ct);
            await PersistUpdatedSessionAsync(scope, proposal, ct);

            return Ok(new { updatedTask });
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Thao tác làm lại Task không hợp lệ: {Message}", ex.Message);
            return NotFound(new { code = "TASK_NOT_FOUND", message = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi tinh chỉnh lại Task {TaskId} trong phiên {SessionId}", request.TaskId, request.SessionId);
            return StatusCode(StatusCodes.Status500InternalServerError, new { code = "REGENERATE_FAILED", message = "Không thể làm lại task do lỗi hệ thống AI. Vui lòng thử lại." });
        }
    }

    /// <summary>
    /// Regenerates the entire sprint proposal based on user refinement instructions.
    /// </summary>
    [HttpPost("regenerate-all")]
    public async Task<IActionResult> RegenerateAll([FromBody] AiRegenerateAllRequest request)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var ct = HttpContext.RequestAborted;
        var userId = _currentUser.UserId;
        if (!userId.HasValue || userId.Value == Guid.Empty)
        {
            return Unauthorized(new { code = "UNAUTHORIZED", message = "Yêu cầu đăng nhập." });
        }

        var (proposal, isForbidden) = await LoadScopedProposalAsync(request.SessionId, userId, ct);
        if (isForbidden)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Phiên hội thoại AI này thuộc về thành viên hoặc tổ chức khác." });
        }

        if (proposal == null)
        {
            return NotFound(new { code = "PROPOSAL_EXPIRED", message = "Phiên đề xuất đã hết hạn. Vui lòng thực hiện phân tách lại." });
        }

        var project = await _planningDb.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == proposal.ProjectId && !p.IsDeleted, ct);
        if (project == null)
        {
            return NotFound(new { code = "PROJECT_NOT_FOUND", message = "Dự án liên quan không tồn tại hoặc đã bị xóa." });
        }

        if (!await HasAiWriteAccessAsync(proposal.ProjectId, project.LeadUserId, userId.Value))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Bạn không có quyền tinh chỉnh đề xuất công việc trên dự án này." });
        }

        if (InputGuardrail.ContainsPromptInjectionOrExfiltration(request.Feedback, out _) ||
            InputGuardrail.ContainsUnsafeScript(request.Feedback))
        {
            return BadRequest(new
            {
                code = "SECURITY_GUARDRAIL_BLOCKED",
                message = "Yêu cầu bị từ chối bởi bộ kiểm chuẩn an toàn: không cho phép ghi đè chỉ dẫn bảo mật, truy xuất bí mật hoặc chèn mã độc."
            });
        }

        if (IsScopeMismatch(proposal, userId.Value, project.OrgId))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Phiên hội thoại không khớp phạm vi người dùng hoặc tổ chức." });
        }

        var scope = new ProjectScopeContext(project.OrgId, proposal.ProjectId, userId.Value);
        ProjectScopeGuard.Validate(scope, project.OrgId, proposal.ProjectId);

        var quotaCheck = _tokenTracker?.CheckPreExecutionQuota(userId.Value, proposal.ProjectId, _quotaOptions);
        if (quotaCheck is { Allowed: false })
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new
            {
                code = quotaCheck.ErrorCode ?? "RATE_LIMIT_EXCEEDED",
                message = quotaCheck.Message ?? "Đã vượt giới hạn sử dụng AI cho phép."
            });
        }

        var updatedProposal = await _decompositionService.RegenerateFullProposalAsync(
            proposal,
            request.Feedback,
            scope,
            ct);

        updatedProposal.OrganizationId ??= project.OrgId;
        updatedProposal.UserId ??= userId.Value;

        // AI không chỉnh được (FallbackReason): đề xuất cũ trong staging/DB giữ nguyên, chỉ báo lý do về giao diện.
        if (updatedProposal.FallbackReason is null)
        {
            await _stagingService.SaveProposalAsync(request.SessionId, updatedProposal, TimeSpan.FromHours(2), ct);
            await PersistUpdatedSessionAsync(scope, updatedProposal, ct);
        }

        return Ok(updatedProposal);
    }

    /// <summary>
    /// Updates the staged sprint proposal (human-in-the-loop inline edits).
    /// </summary>
    [HttpPut("proposal/{sessionId}")]
    public async Task<IActionResult> UpdateStagedProposal(string sessionId, [FromBody] AiUpdateProposalRequest request)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return BadRequest(new { code = "INVALID_SESSION_ID", message = "Mã phiên không được để trống." });
        }

        var ct = HttpContext.RequestAborted;
        var userId = _currentUser.UserId;
        if (!userId.HasValue || userId.Value == Guid.Empty)
        {
            return Unauthorized(new { code = "UNAUTHORIZED", message = "Yêu cầu đăng nhập." });
        }

        var (proposal, isForbidden) = await LoadScopedProposalAsync(sessionId, userId, ct);
        if (isForbidden)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Phiên hội thoại AI này thuộc về thành viên hoặc tổ chức khác." });
        }

        if (proposal == null)
        {
            return NotFound(new { code = "PROPOSAL_EXPIRED", message = "Phiên đề xuất không tồn tại hoặc đã hết hạn." });
        }

        var project = await _planningDb.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == proposal.ProjectId && !p.IsDeleted, ct);
        if (project == null)
        {
            return NotFound(new { code = "PROJECT_NOT_FOUND", message = "Dự án liên quan không tồn tại hoặc đã bị xóa." });
        }

        if (!await HasAiWriteAccessAsync(proposal.ProjectId, project.LeadUserId, userId.Value))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Bạn không có quyền chỉnh sửa đề xuất AI của dự án này." });
        }

        if (IsScopeMismatch(proposal, userId.Value, project.OrgId))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Phiên hội thoại không khớp phạm vi tổ chức hoặc người dùng." });
        }

        if (request.SprintGoal != null)
        {
            proposal.SprintGoal = InputGuardrail.StripUnsafeHtmlOrScript(request.SprintGoal);
        }
        if (request.Rationale != null)
        {
            proposal.Rationale = InputGuardrail.StripUnsafeHtmlOrScript(request.Rationale);
        }
        if (request.TargetSprintId.HasValue)
        {
            if (request.TargetSprintId.Value != Guid.Empty)
            {
                var sprintExists = await _planningDb.Sprints.AsNoTracking()
                    .AnyAsync(s => s.Id == request.TargetSprintId.Value && s.ProjectId == proposal.ProjectId && s.Status != "Completed", ct);
                if (!sprintExists)
                {
                    return BadRequest(new { code = "INVALID_TARGET_SPRINT", message = "Sprint đích không tồn tại trong dự án này hoặc đã hoàn thành." });
                }
            }
            proposal.TargetSprintId = request.TargetSprintId;
        }

        if (request.Tasks != null)
        {
            var sanitizedTasks = new List<ProposedTaskDto>();
            foreach (var rawTask in request.Tasks)
            {
                var cleanTitle = InputGuardrail.StripUnsafeHtmlOrScript(rawTask.Title);
                if (string.IsNullOrWhiteSpace(cleanTitle)) continue;

                rawTask.Title = cleanTitle.Length > 500 ? cleanTitle[..500] : cleanTitle;
                rawTask.Description = InputGuardrail.StripUnsafeHtmlOrScript(rawTask.Description);
                rawTask.EpicTitle = InputGuardrail.StripUnsafeHtmlOrScript(rawTask.EpicTitle);
                rawTask.AiRationale = InputGuardrail.StripUnsafeHtmlOrScript(rawTask.AiRationale);
                rawTask.StoryPoints = Math.Clamp(rawTask.StoryPoints <= 0 ? 1m : rawTask.StoryPoints, 1m, 13m);
                rawTask.EstimatedHours = Math.Clamp(rawTask.EstimatedHours <= 0 ? rawTask.StoryPoints * 3m : rawTask.EstimatedHours, 0.5m, 120m);
                rawTask.RemainingHours = Math.Clamp(rawTask.RemainingHours <= 0 ? rawTask.EstimatedHours : rawTask.RemainingHours, 0m, 120m);
                rawTask.AcceptanceCriteria = (rawTask.AcceptanceCriteria ?? [])
                    .Select(InputGuardrail.StripUnsafeHtmlOrScript)
                    .Where(ac => !string.IsNullOrWhiteSpace(ac))
                    .ToList();

                if (rawTask.Subtasks != null)
                {
                    var cleanSubs = new List<ProposedSubTaskDto>();
                    foreach (var sub in rawTask.Subtasks)
                    {
                        var cleanSubTitle = InputGuardrail.StripUnsafeHtmlOrScript(sub.Title);
                        if (string.IsNullOrWhiteSpace(cleanSubTitle)) continue;

                        sub.Title = cleanSubTitle.Length > 500 ? cleanSubTitle[..500] : cleanSubTitle;
                        sub.Description = InputGuardrail.StripUnsafeHtmlOrScript(sub.Description);
                        sub.AiRationale = InputGuardrail.StripUnsafeHtmlOrScript(sub.AiRationale);
                        sub.StoryPoints = Math.Clamp(sub.StoryPoints <= 0 ? 1 : sub.StoryPoints, 1, 13);
                        sub.EstimatedHours = Math.Clamp(sub.EstimatedHours <= 0 ? 4m : sub.EstimatedHours, 0.5m, 80m);
                        sub.AcceptanceCriteria = (sub.AcceptanceCriteria ?? [])
                            .Select(InputGuardrail.StripUnsafeHtmlOrScript)
                            .Where(ac => !string.IsNullOrWhiteSpace(ac))
                            .ToList();
                        cleanSubs.Add(sub);
                    }
                    rawTask.Subtasks = cleanSubs;
                }

                sanitizedTasks.Add(rawTask);
            }

            proposal.Tasks = sanitizedTasks;
            proposal.TotalStoryPoints = proposal.Tasks.Sum(t => t.StoryPoints);
            proposal.TotalEstimatedHours = proposal.Tasks.Sum(t => t.EstimatedHours);
        }

        await _stagingService.SaveProposalAsync(sessionId, proposal, TimeSpan.FromHours(2), ct);
        {
            var scope = new ProjectScopeContext(project.OrgId, proposal.ProjectId, userId.Value);
            await PersistUpdatedSessionAsync(scope, proposal, ct);
        }
        return Ok(proposal);
    }

    /// <summary>
    /// Atomically commits the sprint proposal (Sprint Goal, Epics, Tasks, Subtasks, Acceptance Criteria) into the next planned Sprint.
    /// </summary>
    [HttpPost("apply")]
    public async Task<IActionResult> ApplyProposal([FromBody] AiApplySprintProposalRequest request)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var ct = HttpContext.RequestAborted;
        var userId = _currentUser.UserId;
        if (!userId.HasValue || userId.Value == Guid.Empty)
        {
            return Unauthorized(new { code = "UNAUTHORIZED", message = "Yêu cầu đăng nhập." });
        }

        AiSprintProposalDto? stagedProposal = null;
        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            var (loadedProposal, isForbidden) = await LoadScopedProposalAsync(request.SessionId, userId, ct);
            if (isForbidden)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Phiên hội thoại AI này thuộc về thành viên hoặc tổ chức khác." });
            }
            stagedProposal = loadedProposal;
        }

        var projectId = request.ProjectId ?? stagedProposal?.ProjectId ?? Guid.Empty;
        if (projectId == Guid.Empty)
        {
            return BadRequest(new { code = "INVALID_PROJECT_ID", message = "Không xác định được dự án cần áp dụng Sprint." });
        }

        var project = await _planningDb.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId && !p.IsDeleted, ct);
        if (project == null)
        {
            return NotFound(new { code = "PROJECT_NOT_FOUND", message = "Dự án không tồn tại hoặc đã bị xóa." });
        }

        if (stagedProposal != null && IsScopeMismatch(stagedProposal, userId.Value, project.OrgId))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Phiên hội thoại không khớp phạm vi người dùng hoặc tổ chức." });
        }

        var canCommitSprint = await _projectAccess.AllowsAsync(projectId, "sprint.create")
            || await _projectAccess.AllowsAsync(projectId, "project.update")
            || project.LeadUserId == userId.Value;

        var canPushBacklog = canCommitSprint || await _projectAccess.AllowsAsync(projectId, "issue.create");

        if (request.PushToBacklog ? !canPushBacklog : !canCommitSprint)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                code = request.PushToBacklog ? "FORBIDDEN_BACKLOG_PUSH" : "FORBIDDEN_SPRINT_COMMIT",
                message = request.PushToBacklog
                    ? "Bạn không có quyền tạo công việc trong kho Backlog của dự án này."
                    : "Chỉ Giám đốc dự án, Chủ tổ chức hoặc Scrum Master mới có quyền áp dụng kế hoạch vào Sprint."
            });
        }

        if (_commitCoordinator == null)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new { code = "SERVICE_UNAVAILABLE", message = "Dịch vụ commit Sprint chưa sẵn sàng." });
        }

        var lastAction = stagedProposal?.ConversationHistory?.LastOrDefault()?.ActionType;
        if (stagedProposal != null &&
            stagedProposal.Tasks.Count == 0 &&
            (lastAction is "apply_sprint_done" or "push_backlog_done"))
        {
            return Conflict(new
            {
                code = "ALREADY_COMMITTED",
                message = "Đề xuất của phiên này đã được áp dụng vào dự án trước đó. Hãy yêu cầu AI tạo đề xuất mới để tránh trùng lặp."
            });
        }

        if ((request.Tasks == null || request.Tasks.Count == 0) && stagedProposal != null)
        {
            request.Tasks = stagedProposal.Tasks;
        }
        if (string.IsNullOrWhiteSpace(request.SprintGoal) && stagedProposal != null)
        {
            request.SprintGoal = stagedProposal.SprintGoal;
        }
        if (!request.TargetSprintId.HasValue && stagedProposal?.TargetSprintId != null)
        {
            request.TargetSprintId = stagedProposal.TargetSprintId;
        }
        request.ProjectId = projectId;

        var scope = new ProjectScopeContext(project.OrgId, projectId, userId.Value);
        ProjectScopeGuard.Validate(scope, project.OrgId, projectId);

        var result = await _commitCoordinator.ApplySprintProposalAsync(request, scope, ct);
        if (!result.Success)
        {
            return BadRequest(new { code = result.ErrorCode ?? "COMMIT_FAILED", message = result.Message });
        }

        // Đồng bộ lại trạng thái phiên hội thoại trên Redis để không lưu trùng nếu người dùng tiếp tục trò chuyện hoặc mở lại phiên
        if (stagedProposal != null && !string.IsNullOrWhiteSpace(request.SessionId))
        {
            stagedProposal.Tasks = [];
            stagedProposal.TotalStoryPoints = 0;
            stagedProposal.TotalEstimatedHours = 0;
            stagedProposal.TriggerAction = "none";
            stagedProposal.ConversationHistory ??= [];
            stagedProposal.ConversationHistory.Add(new AiConversationTurnDto
            {
                Id = $"assistant_commit_{DateTime.UtcNow.Ticks}",
                Role = "assistant",
                Content = result.Message,
                Intent = request.PushToBacklog ? "push_backlog" : "apply_sprint",
                ActionType = request.PushToBacklog ? "push_backlog_done" : "apply_sprint_done",
                TaskCount = result.CreatedTaskCount,
                TotalStoryPoints = result.TotalStoryPoints,
                CommittedIssues = result.CreatedIssues,
                TimestampUtc = DateTime.UtcNow
            });
            await _stagingService.SaveProposalAsync(request.SessionId, stagedProposal, TimeSpan.FromHours(2), ct);
            await PersistUpdatedSessionAsync(scope, stagedProposal, ct);
        }

        return Ok(result);
    }

    /// <summary>
    /// Thực thi gỡ công việc khỏi Sprint (về Product Backlog) hoặc xóa mềm công việc sau khi người dùng xác nhận trên thẻ.
    /// </summary>
    [HttpPost("remove-tasks/confirm")]
    public async Task<IActionResult> ConfirmTaskRemoval([FromBody] AiConfirmTaskRemovalRequest request)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var ct = HttpContext.RequestAborted;
        var userId = _currentUser.UserId;
        if (!userId.HasValue || userId.Value == Guid.Empty)
        {
            return Unauthorized(new { code = "UNAUTHORIZED", message = "Yêu cầu đăng nhập." });
        }

        if (_commitCoordinator == null)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new { code = "SERVICE_UNAVAILABLE", message = "Dịch vụ xử lý công việc chưa sẵn sàng." });
        }

        var (stagedProposal, isForbiddenSession) = await LoadScopedProposalAsync(request.SessionId, userId, ct);
        if (isForbiddenSession)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Phiên hội thoại AI này thuộc về thành viên hoặc tổ chức khác." });
        }
        if (stagedProposal == null)
        {
            return NotFound(new { code = "SESSION_NOT_FOUND", message = "Không tìm thấy phiên hội thoại AI hoặc kế hoạch xác nhận đã hết hạn." });
        }

        var projectId = request.ProjectId ?? stagedProposal.ProjectId;
        if (projectId == Guid.Empty)
        {
            return BadRequest(new { code = "INVALID_PROJECT_ID", message = "Không xác định được dự án cần thực hiện." });
        }
        if (stagedProposal.ProjectId != Guid.Empty && stagedProposal.ProjectId != projectId)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Phiên hội thoại không thuộc dự án đang thao tác." });
        }

        var project = await _planningDb.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId && !p.IsDeleted, ct);
        if (project == null)
        {
            return NotFound(new { code = "PROJECT_NOT_FOUND", message = "Dự án không tồn tại hoặc đã bị xóa." });
        }

        if (IsScopeMismatch(stagedProposal, userId.Value, project.OrgId))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Phiên hội thoại không khớp phạm vi người dùng hoặc tổ chức." });
        }

        var targetPlan = stagedProposal.ConversationHistory?
            .AsEnumerable()
            .Reverse()
            .Select(t => t.RemovalPlan)
            .FirstOrDefault(p => p != null && (string.IsNullOrWhiteSpace(request.PlanId) || string.Equals(p.PlanId, request.PlanId, StringComparison.Ordinal)));

        if (targetPlan == null && stagedProposal.PendingRemovalPlan != null &&
            (string.IsNullOrWhiteSpace(request.PlanId) || string.Equals(stagedProposal.PendingRemovalPlan.PlanId, request.PlanId, StringComparison.Ordinal)))
        {
            targetPlan = stagedProposal.PendingRemovalPlan;
        }

        if (targetPlan == null)
        {
            return NotFound(new { code = "REMOVAL_PLAN_NOT_FOUND", message = "Không tìm thấy bảng xác nhận gỡ/xóa công việc tương ứng trong phiên này." });
        }

        if (string.Equals(targetPlan.Status, "executed", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(targetPlan.Status, "cancelled", StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(new
            {
                code = "PLAN_ALREADY_PROCESSED",
                message = string.Equals(targetPlan.Status, "cancelled", StringComparison.OrdinalIgnoreCase)
                    ? "Kế hoạch gỡ/xóa công việc này đã được hủy bỏ trước đó. Vui lòng gửi yêu cầu mới nếu muốn thực hiện lại."
                    : "Kế hoạch gỡ/xóa công việc này đã được xác nhận thực thi trước đó."
            });
        }

        var normalizedMode = (request.Mode ?? string.Empty).Trim().ToLowerInvariant();
        if (normalizedMode is not ("detach_to_backlog" or "soft_delete" or "cancel"))
        {
            return BadRequest(new { code = "INVALID_REMOVAL_MODE", message = "Chế độ xác nhận không hợp lệ." });
        }

        var isLead = project.LeadUserId == userId.Value;
        var allowDelete = isLead || await _projectAccess.AllowsAsync(projectId, "issue.delete");
        var allowDetach = isLead
            || await _projectAccess.AllowsAsync(projectId, "issue.update")
            || await _projectAccess.AllowsAsync(projectId, "sprint.create")
            || await _projectAccess.AllowsAsync(projectId, "project.update");

        if (normalizedMode == "soft_delete" && !allowDelete)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN_ISSUE_DELETE", message = "Bạn không có quyền xóa công việc khỏi dự án (yêu cầu quyền issue.delete)." });
        }
        if (normalizedMode == "detach_to_backlog" && !allowDetach)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN_ISSUE_DETACH", message = "Bạn không có quyền gỡ công việc khỏi Sprint trong dự án này." });
        }
        if (normalizedMode == "cancel" && !allowDelete && !allowDetach)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Bạn không có quyền thao tác với kế hoạch công việc này." });
        }

        if (normalizedMode != "cancel")
        {
            var candidateIds = targetPlan.Candidates.Select(c => c.IssueId).ToHashSet();
            if (request.IssueIds == null || request.IssueIds.Count == 0)
            {
                return BadRequest(new { code = "NO_ISSUES_SELECTED", message = "Vui lòng chọn ít nhất một công việc để thực hiện." });
            }
            if (request.IssueIds.Any(id => !candidateIds.Contains(id)))
            {
                return BadRequest(new { code = "INVALID_ISSUE_SELECTION", message = "Danh sách công việc gửi lên không nằm trong bảng xác nhận của phiên này." });
            }
        }

        var scope = new ProjectScopeContext(project.OrgId, projectId, userId.Value);
        ProjectScopeGuard.Validate(scope, project.OrgId, projectId);

        var result = await _commitCoordinator.ExecuteTaskRemovalAsync(request, scope, allowDelete, allowDetach, ct);
        if (!result.Success)
        {
            if (result.ErrorCode is "FORBIDDEN_DELETE" or "FORBIDDEN_DETACH")
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { code = result.ErrorCode, message = result.Message });
            }
            return BadRequest(new { code = result.ErrorCode ?? "REMOVAL_FAILED", message = result.Message });
        }

        var finalStatus = normalizedMode == "cancel" ? "cancelled" : "executed";
        targetPlan.Status = finalStatus;
        targetPlan.ExecutedMode = normalizedMode;
        targetPlan.CompletedMessage = result.Message;

        if (stagedProposal.ConversationHistory != null)
        {
            foreach (var turn in stagedProposal.ConversationHistory)
            {
                if (turn.RemovalPlan != null && string.Equals(turn.RemovalPlan.PlanId, targetPlan.PlanId, StringComparison.Ordinal))
                {
                    turn.RemovalPlan.Status = finalStatus;
                    turn.RemovalPlan.ExecutedMode = normalizedMode;
                    turn.RemovalPlan.CompletedMessage = result.Message;
                }
            }
        }

        if (stagedProposal.PendingRemovalPlan != null &&
            string.Equals(stagedProposal.PendingRemovalPlan.PlanId, targetPlan.PlanId, StringComparison.Ordinal))
        {
            stagedProposal.PendingRemovalPlan.Status = finalStatus;
            stagedProposal.PendingRemovalPlan.ExecutedMode = normalizedMode;
            stagedProposal.PendingRemovalPlan.CompletedMessage = result.Message;
        }
        stagedProposal.TriggerAction = "none";

        stagedProposal.ConversationHistory ??= [];
        stagedProposal.ConversationHistory.Add(new AiConversationTurnDto
        {
            Id = $"assistant_remove_{DateTime.UtcNow.Ticks}",
            Role = "assistant",
            Content = result.Message,
            Intent = "remove_tasks",
            ActionType = normalizedMode == "cancel" ? "remove_tasks_cancelled" : "remove_tasks_done",
            TaskCount = result.TotalAffectedCount,
            TimestampUtc = DateTime.UtcNow
        });

        await _stagingService.SaveProposalAsync(request.SessionId, stagedProposal, TimeSpan.FromHours(2), ct);
        await PersistUpdatedSessionAsync(scope, stagedProposal, ct);

        return Ok(result);
    }

    /// <summary>
    /// Thực thi Trợ Lý AI không qua khung chat dưới dạng SSE stream cho một công việc (Phân rã Sub-task hoặc Đề xuất phân công).
    /// Kết quả chỉ được lưu tạm trên Redis cho tới khi người dùng bấm Xác nhận áp dụng.
    /// </summary>
    [HttpPost("quick-action/stream")]
    public async Task QuickActionStream([FromBody] AiQuickActionRunRequest request)
    {
        var ct = HttpContext.RequestAborted;
        var stopwatch = Stopwatch.StartNew();

        var userId = _currentUser.UserId;
        if (!userId.HasValue || userId.Value == Guid.Empty)
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (request == null || request.ProjectId == Guid.Empty || request.IssueId == Guid.Empty)
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers["Cache-Control"] = "no-cache, no-transform";
        Response.Headers["X-Accel-Buffering"] = "no";
        Response.Headers["Connection"] = "keep-alive";
        HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        async Task EmitEventAsync<T>(string eventType, T data)
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                var json = JsonSerializer.Serialize(data, SseJsonOptions);
                var payload = $"event: {eventType}\ndata: {json}\n\n";
                await Response.WriteAsync(payload, Encoding.UTF8, ct);
                await Response.Body.FlushAsync(ct);
            }
            catch (OperationCanceledException)
            {
                // Client closed SSE connection
            }
        }

        if (_quickActionService == null)
        {
            await EmitEventAsync(AiSseEventTypes.Error, new AiErrorPayload("QUICK_ACTION_UNAVAILABLE", "Dịch vụ Trợ Lý AI nhanh chưa được kích hoạt."));
            return;
        }

        var (accessOk, errorCode, errorMsg, project, _) = await CheckQuickActionRunAccessAsync(request, userId.Value, ct);
        if (!accessOk || project == null)
        {
            await EmitEventAsync(AiSseEventTypes.Error, new AiErrorPayload(errorCode ?? "FORBIDDEN", errorMsg ?? "Không có quyền thực hiện thao tác AI này."));
            return;
        }

        var scope = new ProjectScopeContext(project.OrgId, request.ProjectId, userId.Value);
        ProjectScopeGuard.Validate(scope, project.OrgId, request.ProjectId);

        try
        {
            var plan = await _quickActionService.RunQuickActionAsync(
                request,
                scope,
                onStepProgress: async (idx, total, name, labelVi, pct, detail) =>
                    await EmitEventAsync(AiSseEventTypes.StepProgress, new AiStepProgressPayload(idx, total, name, labelVi, pct, detail)),
                onToolCall: async (toolName, toolArgs, summaryVi, durMs) =>
                {
                    var (actionVerb, targetLabel, detailPreview) = BuildToolTraceMetadata(toolName, toolArgs, summaryVi);
                    await EmitEventAsync(AiSseEventTypes.ToolCall, new AiToolCallPayload(
                        toolName, toolArgs, summaryVi, durMs, actionVerb, targetLabel, detailPreview));
                },
                ct: ct);

            await EmitEventAsync(AiSseEventTypes.ProposalReady, plan);
            await EmitEventAsync(AiSseEventTypes.Completed, new AiCompletedPayload(
                plan.ActionId,
                stopwatch.ElapsedMilliseconds,
                plan.ActionType == "assignee_suggestion" ? plan.AssigneeCandidates.Count : plan.ProposedSubtasks.Count,
                plan.ProposedSubtasks.Sum(s => s.StoryPoints)));
        }
        catch (OperationCanceledException)
        {
            // Cancelled by caller
        }
        catch (InvalidOperationException ex)
        {
            await EmitEventAsync(AiSseEventTypes.Error, new AiErrorPayload("QUICK_ACTION_REJECTED", ex.Message));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[AiAgentController] Lỗi QuickActionStream cho issue {IssueId}", request.IssueId);
            await EmitEventAsync(AiSseEventTypes.Error, new AiErrorPayload("QUICK_ACTION_FAILED", "Đã xảy ra lỗi khi Trợ Lý AI phân tích công việc. Vui lòng thử lại."));
        }
    }

    /// <summary>
    /// Thực thi Trợ Lý AI không qua khung chat (dạng JSON một lượt) và lưu tạm đề xuất trên Redis.
    /// </summary>
    [HttpPost("quick-action/run")]
    public async Task<IActionResult> RunQuickAction([FromBody] AiQuickActionRunRequest request)
    {
        if (request == null || request.ProjectId == Guid.Empty || request.IssueId == Guid.Empty)
        {
            return BadRequest(new { code = "INVALID_REQUEST", message = "Thiếu ProjectId hoặc IssueId hợp lệ." });
        }

        if (_quickActionService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { code = "QUICK_ACTION_UNAVAILABLE", message = "Dịch vụ Trợ Lý AI nhanh chưa sẵn sàng." });
        }

        var ct = HttpContext.RequestAborted;
        var userId = _currentUser.UserId;
        if (!userId.HasValue || userId.Value == Guid.Empty)
        {
            return Unauthorized(new { code = "UNAUTHORIZED", message = "Yêu cầu đăng nhập." });
        }

        var (accessOk, errorCode, errorMsg, project, statusCode) = await CheckQuickActionRunAccessAsync(request, userId.Value, ct);
        if (!accessOk || project == null)
        {
            return StatusCode(statusCode, new { code = errorCode, message = errorMsg });
        }

        var scope = new ProjectScopeContext(project.OrgId, request.ProjectId, userId.Value);
        ProjectScopeGuard.Validate(scope, project.OrgId, request.ProjectId);

        try
        {
            var plan = await _quickActionService.RunQuickActionAsync(request, scope, ct: ct);
            return Ok(plan);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { code = "QUICK_ACTION_REJECTED", message = ex.Message });
        }
    }

    /// <summary>
    /// Xác nhận áp dụng vào hệ thống hoặc hủy bỏ đề xuất AI đang được lưu tạm trên Redis.
    /// </summary>
    [HttpPost("quick-action/confirm")]
    public async Task<IActionResult> ConfirmQuickAction([FromBody] AiQuickActionConfirmRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.ActionId) ||
            !request.ActionId.StartsWith("ai_quick_", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { code = "INVALID_ACTION_ID", message = "ActionId không hợp lệ." });
        }

        if (_commitCoordinator == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { code = "COMMIT_COORDINATOR_UNAVAILABLE", message = "Bộ điều phối lưu trữ chưa sẵn sàng." });
        }

        var ct = HttpContext.RequestAborted;
        var userId = _currentUser.UserId;
        if (!userId.HasValue || userId.Value == Guid.Empty)
        {
            return Unauthorized(new { code = "UNAUTHORIZED", message = "Yêu cầu đăng nhập." });
        }

        var plan = await _stagingService.GetProposalAsync<AiQuickActionPlanDto>(request.ActionId, ct);
        if (plan == null)
        {
            return NotFound(new { code = "QUICK_ACTION_NOT_FOUND", message = "Đề xuất AI tạm lưu trên Redis không tồn tại hoặc đã hết hạn (TTL 2 giờ)." });
        }

        var projectId = request.ProjectId.HasValue && request.ProjectId.Value != Guid.Empty
            ? request.ProjectId.Value
            : plan.ProjectId;

        if (projectId == Guid.Empty || plan.ProjectId != projectId)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN_CROSS_PROJECT", message = "ActionId không thuộc dự án hiện tại." });
        }

        var project = await _planningDb.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId && !p.IsDeleted, ct);
        if (project == null)
        {
            return NotFound(new { code = "PROJECT_NOT_FOUND", message = "Dự án không tồn tại hoặc đã bị xóa." });
        }

        if ((plan.OrganizationId != Guid.Empty && plan.OrganizationId != project.OrgId) ||
            (plan.UserId != Guid.Empty && plan.UserId != userId.Value))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                code = "FORBIDDEN_SESSION_SCOPE",
                message = "Phiên thao tác AI trên Redis thuộc người dùng hoặc tổ chức khác."
            });
        }

        if (!string.Equals(plan.Status, "pending", StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(new
            {
                code = "PLAN_ALREADY_PROCESSED",
                message = string.Equals(plan.Status, "cancelled", StringComparison.OrdinalIgnoreCase)
                    ? "Đề xuất AI này đã được hủy bỏ trước đó."
                    : "Đề xuất AI này đã được xác nhận áp dụng trước đó."
            });
        }

        var isLead = project.LeadUserId == userId.Value;
        var allowUpdate = isLead
            || await _projectAccess.AllowsAsync(projectId, "issue.update")
            || await _projectAccess.AllowsAsync(projectId, "issue.create")
            || await _projectAccess.AllowsAsync(projectId, "sprint.create")
            || await _projectAccess.AllowsAsync(projectId, "project.update");
        var allowAssign = isLead
            || await _projectAccess.AllowsAsync(projectId, "issue.assign")
            || await _projectAccess.AllowsAsync(projectId, "sprint.create")
            || await _projectAccess.AllowsAsync(projectId, "project.update");

        var scope = new ProjectScopeContext(project.OrgId, projectId, userId.Value);
        ProjectScopeGuard.Validate(scope, project.OrgId, projectId);

        var result = await _commitCoordinator.ExecuteQuickActionCommitAsync(
            plan,
            request,
            scope,
            isLead,
            allowUpdate,
            allowAssign,
            ct);

        if (!result.Success)
        {
            if (result.ErrorCode?.StartsWith("FORBIDDEN", StringComparison.Ordinal) == true)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { code = result.ErrorCode, message = result.Message });
            }
            return BadRequest(new { code = result.ErrorCode ?? "QUICK_ACTION_CONFIRM_FAILED", message = result.Message });
        }

        var normalizedMode = (request.Mode ?? string.Empty).Trim().ToLowerInvariant();
        plan.Status = normalizedMode == "cancel" ? "cancelled" : "executed";
        plan.ExecutedMode = normalizedMode;
        plan.ExecutedAtUtc = DateTime.UtcNow;
        plan.CompletedMessage = result.Message;

        await _stagingService.SaveProposalAsync(plan.ActionId, plan, TimeSpan.FromHours(2), ct);
        return Ok(result);
    }

    private async Task<(bool Allowed, string? ErrorCode, string? ErrorMessage, Planning.Domain.Entities.Project? Project, int StatusCode)> CheckQuickActionRunAccessAsync(
        AiQuickActionRunRequest request,
        Guid userId,
        CancellationToken ct)
    {
        var project = await _planningDb.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == request.ProjectId && !p.IsDeleted, ct);
        if (project == null)
        {
            return (false, "PROJECT_NOT_FOUND", "Dự án không tồn tại hoặc đã bị xóa.", null, StatusCodes.Status404NotFound);
        }

        var isLead = project.LeadUserId == userId;
        var normalizedType = (request.ActionType ?? string.Empty).Trim().ToLowerInvariant();
        var isAssign = normalizedType is "assignee_suggestion" or "ai-assign" or "assign";

        var allowed = isLead
            || await _projectAccess.AllowsAsync(project.Id, "issue.update")
            || await _projectAccess.AllowsAsync(project.Id, "issue.create")
            || await _projectAccess.AllowsAsync(project.Id, "sprint.create")
            || await _projectAccess.AllowsAsync(project.Id, "project.update")
            || (isAssign && await _projectAccess.AllowsAsync(project.Id, "issue.assign"));

        if (!allowed)
        {
            return (false, "FORBIDDEN", "Bạn không có quyền sử dụng Trợ Lý AI thao tác trên công việc của dự án này.", project, StatusCodes.Status403Forbidden);
        }

        var quotaCheck = _tokenTracker?.CheckPreExecutionQuota(userId, request.ProjectId, _quotaOptions);
        if (quotaCheck is { Allowed: false })
        {
            return (false, quotaCheck.ErrorCode ?? "RATE_LIMIT_EXCEEDED", quotaCheck.Message ?? "Đã vượt giới hạn sử dụng AI cho phép.", project, StatusCodes.Status429TooManyRequests);
        }

        return (true, null, null, project, StatusCodes.Status200OK);
    }

    /// <summary>
    /// Clears transient staging cache and resets AI session memory.
    /// </summary>
    [HttpPost("clear-cache")]
    public async Task<IActionResult> ClearCache([FromBody] AiClearCacheRequest request)
    {
        var ct = HttpContext.RequestAborted;
        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            await _stagingService.RemoveProposalAsync(request.SessionId, ct);
        }
        return Ok(new { success = true, message = "Đã xóa sạch bộ nhớ đệm cache và làm mới tri thức phiên làm việc." });
    }

    /// <summary>
    /// Retrieves token consumption statistics and KPIs for user / project.
    /// </summary>
    [HttpGet("token-usage")]
    public IActionResult GetTokenUsage([FromQuery] Guid? projectId = null)
    {
        var userId = _currentUser.UserId;
        if (!userId.HasValue || userId.Value == Guid.Empty)
        {
            return Unauthorized(new { code = "UNAUTHORIZED", message = "Yêu cầu đăng nhập." });
        }

        if (_tokenTracker == null)
        {
            return Ok(new AiTokenUsageSummary(0, 0, 0, 0, 0, 100.0, 0.0, new Dictionary<string, int>(), new List<AiUsageRecord>()));
        }

        var summary = projectId.HasValue
            ? _tokenTracker.GetProjectUsageSummary(projectId.Value)
            : _tokenTracker.GetUserUsageSummary(userId.Value);

        return Ok(summary);
    }

    /// <summary>
    /// Retrieves persisted AI conversation sessions strictly scoped to (OrganizationId, ProjectId, UserId).
    /// </summary>
    [HttpGet("sessions")]
    public async Task<IActionResult> GetProjectSessions([FromQuery] Guid projectId)
    {
        if (projectId == Guid.Empty)
        {
            return BadRequest(new { code = "INVALID_PROJECT_ID", message = "Mã dự án không hợp lệ." });
        }

        var ct = HttpContext.RequestAborted;
        var userId = _currentUser.UserId;
        if (!userId.HasValue || userId.Value == Guid.Empty)
        {
            return Unauthorized(new { code = "UNAUTHORIZED", message = "Yêu cầu đăng nhập." });
        }

        var project = await _planningDb.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId && !p.IsDeleted, ct);
        if (project == null)
        {
            return NotFound(new { code = "PROJECT_NOT_FOUND", message = "Dự án không tồn tại hoặc đã bị xóa." });
        }

        if (!await _projectAccess.AllowsAsync(projectId, "project.read"))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Không có quyền truy cập." });
        }

        var scope = new ProjectScopeContext(project.OrgId, projectId, userId.Value);
        ProjectScopeGuard.Validate(scope, project.OrgId, projectId);

        if (_sessionStore != null)
        {
            var dbSessions = await _sessionStore.ListUserProjectSessionsAsync(scope, 25, ct);
            return Ok(dbSessions);
        }

        var fallbackSessions = (_tokenTracker?.GetProjectSessions(projectId, 25) ?? new List<AiSessionSummary>())
            .Where(s => s.CreatedByUserId == userId.Value)
            .ToList();
        return Ok(fallbackSessions);
    }

    /// <summary>
    /// Permanently deletes an older AI conversation session owned by the current user inside the project & organization.
    /// </summary>
    [HttpDelete("sessions/{sessionId}")]
    public async Task<IActionResult> DeleteSession(string sessionId, [FromQuery] Guid projectId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return BadRequest(new { code = "INVALID_SESSION_ID", message = "Mã phiên không được để trống." });
        }

        if (projectId == Guid.Empty)
        {
            return BadRequest(new { code = "INVALID_PROJECT_ID", message = "Mã dự án không hợp lệ." });
        }

        var ct = HttpContext.RequestAborted;
        var userId = _currentUser.UserId;
        if (!userId.HasValue || userId.Value == Guid.Empty)
        {
            return Unauthorized(new { code = "UNAUTHORIZED", message = "Yêu cầu đăng nhập." });
        }

        var project = await _planningDb.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId && !p.IsDeleted, ct);
        if (project == null)
        {
            return NotFound(new { code = "PROJECT_NOT_FOUND", message = "Dự án không tồn tại hoặc đã bị xóa." });
        }

        if (!await HasAiWriteAccessAsync(projectId, project.LeadUserId, userId.Value))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN", message = "Chỉ thành viên có quyền chỉnh sửa công việc hoặc quản lý dự án mới được xóa phiên AI." });
        }

        var scope = new ProjectScopeContext(project.OrgId, projectId, userId.Value);
        ProjectScopeGuard.Validate(scope, project.OrgId, projectId);

        var redisProposal = await _stagingService.GetProposalAsync<AiSprintProposalDto>(sessionId, ct);
        if (redisProposal != null && IsScopeMismatch(redisProposal, userId.Value, project.OrgId))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN_SESSION_OWNER", message = "Không có quyền xóa phiên làm việc của thành viên hoặc tổ chức khác." });
        }

        var foundInDb = false;
        if (_sessionStore != null)
        {
            var (found, forbidden) = await _sessionStore.DeleteSessionAsync(sessionId, scope, ct);
            if (forbidden)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { code = "FORBIDDEN_SESSION_OWNER", message = "Không có quyền xóa phiên làm việc của thành viên hoặc tổ chức khác." });
            }
            foundInDb = found;
        }

        if (!foundInDb && redisProposal == null)
        {
            return NotFound(new { code = "SESSION_NOT_FOUND", message = "Không tìm thấy phiên hội thoại trong dự án này." });
        }

        await _stagingService.RemoveProposalAsync(sessionId, ct);
        return Ok(new { success = true, message = "Đã xóa phiên hội thoại và bộ nhớ chỉ mục liên quan." });
    }

    private async Task<(AiSprintProposalDto? Proposal, bool Forbidden)> LoadScopedProposalAsync(
        string sessionId,
        Guid? userId,
        CancellationToken ct)
    {
        var proposal = await _stagingService.GetProposalAsync<AiSprintProposalDto>(sessionId, ct);
        if (proposal != null)
        {
            if (proposal.UserId.HasValue && proposal.UserId.Value != Guid.Empty &&
                userId.HasValue && proposal.UserId.Value != userId.Value)
            {
                return (null, true);
            }
            return (proposal, false);
        }

        if (_sessionStore != null && userId.HasValue && userId.Value != Guid.Empty)
        {
            var (dbProposal, forbidden) = await _sessionStore.GetProposalWithOwnershipCheckAsync(
                sessionId, userId.Value, Guid.Empty, ct);
            if (dbProposal != null)
            {
                await _stagingService.SaveProposalAsync(sessionId, dbProposal, TimeSpan.FromHours(2), ct);
            }
            return (dbProposal, forbidden);
        }

        return (null, false);
    }

    private static bool IsScopeMismatch(AiSprintProposalDto proposal, Guid currentUserId, Guid projectOrgId)
    {
        if (proposal.UserId.HasValue && proposal.UserId.Value != Guid.Empty && proposal.UserId.Value != currentUserId)
        {
            return true;
        }
        if (proposal.OrganizationId.HasValue && proposal.OrganizationId.Value != Guid.Empty && proposal.OrganizationId.Value != projectOrgId)
        {
            return true;
        }
        return false;
    }

    private async Task<bool> HasAiWriteAccessAsync(Guid projectId, Guid? leadUserId, Guid userId)
    {
        if (leadUserId.HasValue && leadUserId.Value == userId)
        {
            return true;
        }

        return await _projectAccess.AllowsAsync(projectId, "issue.create")
            || await _projectAccess.AllowsAsync(projectId, "sprint.create")
            || await _projectAccess.AllowsAsync(projectId, "project.update");
    }

    private async Task PersistUpdatedSessionAsync(IProjectScopeContext scope, AiSprintProposalDto proposal, CancellationToken ct)
    {
        if (_sessionStore == null) return;
        await _sessionStore.SaveSessionStateAsync(scope, string.Empty, string.Empty, proposal, ct);
    }

    private static (string ActionVerb, string TargetLabel, string? DetailPreview) BuildToolTraceMetadata(
        string toolName,
        object? toolArgs,
        string summaryVi)
    {
        string? rawArgs = null;
        string? argFileName = null;
        string? argAnchorText = null;
        if (toolArgs != null)
        {
            try
            {
                rawArgs = JsonSerializer.Serialize(toolArgs, SseJsonOptions);
                using var doc = JsonDocument.Parse(rawArgs);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("fileName", out var fn) && fn.ValueKind == JsonValueKind.String)
                    {
                        argFileName = fn.GetString();
                    }
                    if (doc.RootElement.TryGetProperty("anchors", out var anc) && anc.ValueKind == JsonValueKind.Array)
                    {
                        var list = anc.EnumerateArray()
                            .Where(x => x.ValueKind == JsonValueKind.String)
                            .Select(x => x.GetString())
                            .Where(x => !string.IsNullOrWhiteSpace(x))
                            .ToList();
                        if (list.Count > 0) argAnchorText = string.Join(", ", list);
                    }
                }
            }
            catch
            {
                // Ignore JSON inspection errors
            }
        }

        var key = (toolName ?? string.Empty).Trim().ToLowerInvariant();
        var (verb, target) = key switch
        {
            "intent_router" => ("Phân tích", "Định tuyến Ý định"),
            "memory_recall" => ("Trỏ trí nhớ", !string.IsNullOrWhiteSpace(argAnchorText) ? argAnchorText! : "Chỉ mục ghi nhớ phiên (#mem-X)"),
            "spec_hub_search" or "spechub_get_latest_docs" => ("Truy vấn MCP", "spec_hub_search"),
            "spec_hub_read_document" => ("Đọc Spec Hub", !string.IsNullOrWhiteSpace(argFileName) ? argFileName! : "spec_hub_read_document"),
            "backlog_get_stories" or "backlog_get_pending_issues" => ("Truy vấn MCP", "backlog_get_stories"),
            "sprint_get_history_and_velocity" or "sprint_get_active_velocity" => ("Truy vấn MCP", "sprint_get_history_and_velocity"),
            "team_get_dev_capacities" or "team_get_member_workloads" => ("Truy vấn MCP", "team_get_dev_capacities"),
            "project_get_active_config" => ("Truy vấn MCP", "project_get_active_config"),
            "project_export_metadata" => ("Truy vấn MCP", "project_export_metadata"),
            "excel_export_scope_resolver" => ("Kiểm chuẩn", "Phạm vi Xuất Excel"),
            "task_removal_resolver" => ("Kiểm chuẩn", "Xác nhận Gỡ / Xóa công việc"),
            "context_reuse" => ("Tận dụng ngữ cảnh", "Phiên hiện hành"),
            "qa_synthesis" or "focused_answer" or "llm_reasoning" or "gemini_reasoner" => ("Suy luận AI", "Mô hình Trợ lý AI"),
            "self_check_critique" or "domain_guardrail_audit" or "domain_guardrail" or "security_guardrail" => ("Kiểm chuẩn", "Bộ kiểm chuẩn & Ngữ cảnh dự án"),
            _ => ("Truy vấn MCP", string.IsNullOrWhiteSpace(toolName) ? "Công cụ hệ thống" : toolName)
        };

        string? detailPreview = null;
        if (!string.IsNullOrWhiteSpace(rawArgs))
        {
            detailPreview = rawArgs.Length > 260 ? $"{rawArgs[..260]}..." : rawArgs;
        }

        return (verb, target, string.IsNullOrWhiteSpace(detailPreview) ? summaryVi : $"{summaryVi} · Tham số: {detailPreview}");
    }
}
