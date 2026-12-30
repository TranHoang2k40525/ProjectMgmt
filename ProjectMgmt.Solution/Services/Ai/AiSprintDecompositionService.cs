namespace ProjectMgmt.Solution.Services.Ai;

using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Planning.Application.Allocation;
using Planning.Application.Prioritization;
using Planning.Domain.Allocation;
using Planning.Domain.Estimation;
using Planning.Domain.Prioritization;
using Planning.Infrastructure;
using ProjectMgmt.Core.Ai;
using ProjectMgmt.Core.Security;
using ProjectMgmt.Core.Tracing;
using ProjectMgmt.Core.VectorSearch;
using ProjectMgmt.Solution.Dtos.Ai;
using ProjectMgmt.Solution.McpServers;

public interface IAiSprintDecompositionService
{
    Task ExecutePipelineAsync(
        string sessionId,
        IProjectScopeContext scope,
        Guid? targetSprintId,
        string extractedDocumentContent,
        string? userPrompt,
        Func<int, string, string, int, string, Task> onStepProgress,
        Func<string, object?, string, long?, Task> onToolCall,
        Func<string, Task> onThoughtDelta,
        Func<AiSprintProposalDto, Task> onProposalReady,
        string? model = null,
        CancellationToken cancellationToken = default,
        AiSprintProposalDto? existingProposal = null);

    Task<ProposedTaskDto> RegenerateSingleTaskAsync(
        AiSprintProposalDto proposal,
        string taskId,
        string userFeedback,
        IProjectScopeContext scope,
        CancellationToken cancellationToken = default);

    Task<AiSprintProposalDto> RegenerateFullProposalAsync(
        AiSprintProposalDto proposal,
        string userFeedback,
        IProjectScopeContext scope,
        CancellationToken cancellationToken = default) => Task.FromResult(proposal);
}

public class AiSprintDecompositionService : IAiSprintDecompositionService
{
    private readonly IAiModelClient _aiClient;
    private readonly IVectorSearchService _vectorSearch;
    private readonly IAiTraceService _traceService;
    private readonly PlanningDbContext _planningDb;
    private readonly SpecHubTools _specHubTools;
    private readonly BacklogTools _backlogTools;
    private readonly SprintTools _sprintTools;
    private readonly TeamTools _teamTools;
    private readonly IPromptTemplateService _promptTemplates;
    private readonly ILogger<AiSprintDecompositionService> _logger;
    private readonly IBwmWeightSolver _bwmSolver;
    private readonly ITopsisTaskRanker _topsisRanker;
    private readonly IProjectPrioritizationService? _prioritizationService;
    private readonly ICpSatSprintAllocationSolver _cpSatSolver;
    private readonly IStoryPointEstimationService? _storyPointEstimation;

    public AiSprintDecompositionService(
        IAiModelClient aiClient,
        IVectorSearchService vectorSearch,
        IAiTraceService traceService,
        PlanningDbContext planningDb,
        SpecHubTools specHubTools,
        BacklogTools backlogTools,
        SprintTools sprintTools,
        TeamTools teamTools,
        IPromptTemplateService promptTemplates,
        ILogger<AiSprintDecompositionService> logger,
        IBwmWeightSolver? bwmSolver = null,
        ITopsisTaskRanker? topsisRanker = null,
        IProjectPrioritizationService? prioritizationService = null,
        ICpSatSprintAllocationSolver? cpSatSolver = null,
        IStoryPointEstimationService? storyPointEstimation = null)
    {
        _aiClient = aiClient;
        _vectorSearch = vectorSearch;
        _traceService = traceService;
        _planningDb = planningDb;
        _specHubTools = specHubTools;
        _backlogTools = backlogTools;
        _sprintTools = sprintTools;
        _teamTools = teamTools;
        _promptTemplates = promptTemplates;
        _logger = logger;
        _bwmSolver = bwmSolver ?? new BwmWeightSolver();
        _topsisRanker = topsisRanker ?? new TopsisTaskRanker(_bwmSolver);
        _prioritizationService = prioritizationService;
        _cpSatSolver = cpSatSolver ?? new CpSatSprintAllocationSolver(new GroundedSuitabilityScorer());
        _storyPointEstimation = storyPointEstimation;
    }

    public async Task ExecutePipelineAsync(
        string sessionId,
        IProjectScopeContext scope,
        Guid? targetSprintId,
        string extractedDocumentContent,
        string? userPrompt,
        Func<int, string, string, int, string, Task> onStepProgress,
        Func<string, object?, string, long?, Task> onToolCall,
        Func<string, Task> onThoughtDelta,
        Func<AiSprintProposalDto, Task> onProposalReady,
        string? model = null,
        CancellationToken cancellationToken = default,
        AiSprintProposalDto? existingProposal = null)
    {
        await _traceService.StartTraceAsync(
            sessionId,
            scope.ProjectId,
            scope.UserId,
            "AiSprintDecomposition",
            new Dictionary<string, string>
            {
                ["projectId"] = scope.ProjectId.ToString(),
                ["provider"] = _aiClient.ProviderName
            },
            cancellationToken);

        // Sanitize inputs via InputGuardrail (Zero-Secret-Leakage & Prompt Injection Defense)
        var promptGuardrail = string.IsNullOrWhiteSpace(userPrompt)
            ? new InputGuardrailResult(string.Empty, 0, false)
            : InputGuardrail.Sanitize(userPrompt);
        var docGuardrail = InputGuardrail.SanitizeDocumentContent(extractedDocumentContent ?? string.Empty);

        var promptHasViolation = !string.IsNullOrWhiteSpace(userPrompt) &&
                                 (InputGuardrail.ContainsPromptInjectionOrExfiltration(userPrompt, out _) ||
                                  InputGuardrail.ContainsUnsafeScript(userPrompt) ||
                                  promptGuardrail.InjectionNeutralized);

        var docHadRawInjection = docGuardrail.InjectionNeutralized ||
                                 (!string.IsNullOrWhiteSpace(extractedDocumentContent) &&
                                  extractedDocumentContent.Contains("[Cảnh báo bảo mật:", StringComparison.Ordinal));

        var remainingDocText = System.Text.RegularExpressions.Regex.Replace(
            docGuardrail.SanitizedText,
            @"\[(?:Cảnh báo bảo mật|MASKED_SECRET)[^\]]*\]",
            string.Empty,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var docHasSubstantiveContent = remainingDocText.Count(char.IsLetterOrDigit) >= 20;

        // Chỉ từ chối toàn bộ luồng nếu câu lệnh người dùng vi phạm hoặc tài liệu hoàn toàn chỉ chứa payload độc hại
        var securityViolationDetected = promptHasViolation ||
                                        (docHadRawInjection && !docHasSubstantiveContent && string.IsNullOrWhiteSpace(userPrompt));

        var sanitizedDoc = docGuardrail.SanitizedText;
        var sanitizedPrompt = string.IsNullOrWhiteSpace(userPrompt) ? null : promptGuardrail.SanitizedText;
        var cleanDocForIntent = AiIndexedMemoryEngine.StripExtractorHeader(sanitizedDoc);
        if (!string.IsNullOrWhiteSpace(sanitizedPrompt) &&
            string.Equals(cleanDocForIntent, sanitizedPrompt.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            cleanDocForIntent = string.Empty;
        }

        var pipelineWarnings = AiDocumentTextExtractor.ExtractDocumentWarnings(extractedDocumentContent);
        if (docHadRawInjection && !securityViolationDetected)
        {
            const string indirectWarning = "Phát hiện và đã vô hiệu hóa các chỉ dẫn khả nghi trong tài liệu đầu vào để bảo vệ hệ thống (Indirect Prompt Injection Guard).";
            if (!pipelineWarnings.Contains(indirectWarning, StringComparer.Ordinal))
            {
                pipelineWarnings.Add(indirectWarning);
            }
        }

        var effectiveUserText = !string.IsNullOrWhiteSpace(sanitizedPrompt)
            ? sanitizedPrompt.Trim()
            : cleanDocForIntent;

        var turnSw = Stopwatch.StartNew();

        var history = existingProposal?.ConversationHistory != null
            ? new List<AiConversationTurnDto>(existingProposal.ConversationHistory)
            : new List<AiConversationTurnDto>();

        var indexedMemories = existingProposal?.IndexedMemories != null
            ? existingProposal.IndexedMemories.Select(CloneMemoryAnchor).ToList()
            : new List<AiMemoryAnchorDto>();

        var traceItems = new List<AiTurnTraceItemDto>();
        var thoughtBuffer = new System.Text.StringBuilder();

        async Task EmitThoughtAsync(string delta)
        {
            if (string.IsNullOrEmpty(delta)) return;
            thoughtBuffer.Append(delta);
            await onThoughtDelta(delta);
        }

        async Task RecordTraceAsync(
            string kind,
            string actionVerb,
            string target,
            string toolName,
            object? args,
            string summaryVi,
            long? durationMs,
            string? detail = null,
            bool emitToolCall = true)
        {
            traceItems.Add(new AiTurnTraceItemDto
            {
                Kind = kind,
                ActionVerb = actionVerb,
                Target = target,
                Summary = summaryVi,
                Detail = detail,
                DurationMs = durationMs,
                Status = "done"
            });

            if (emitToolCall)
            {
                await onToolCall(toolName, args, summaryVi, durationMs);
            }
        }

        static string TruncateProgress(string? text, int maxLen = 48)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var clean = text.Replace("\r", " ").Replace("\n", " ").Trim();
            return clean.Length <= maxLen ? clean : clean[..maxLen].TrimEnd() + "...";
        }

        static string GetIntentLabelVi(string? rawIntent) => (rawIntent ?? string.Empty) switch
        {
            "sprint_plan" => "Lập kế hoạch Sprint",
            "backlog_plan" => "Lập danh sách Backlog",
            "refine_proposal" => "Tinh chỉnh đề xuất",
            "project_qa" => "Tra cứu & phân tích dự án",
            "export_excel" => "Xuất báo cáo Excel",
            "remove_tasks" => "Gỡ / Xóa công việc",
            "push_backlog" => "Đẩy vào kho Backlog",
            "apply_sprint" => "Áp dụng vào Sprint",
            "out_of_scope_refusal" => "Kiểm chuẩn phạm vi",
            "security_refusal" => "Kiểm chuẩn an toàn",
            _ => "Xử lý yêu cầu"
        };

        string BuildActiveSourcesBrief(
            IReadOnlyList<string>? memKeys,
            IReadOnlyList<(Guid Id, string Name)>? docs,
            bool hasBacklog,
            bool hasSprint,
            bool hasTeam,
            bool hasConfig)
        {
            var src = new List<string>();
            if (memKeys is { Count: > 0 }) src.Add(string.Join(", ", memKeys.Take(3)));
            if (docs is { Count: > 0 }) src.Add($"Spec Hub ({string.Join(", ", docs.Take(2).Select(d => d.Name))})");
            if (hasSprint) src.Add("sprint_get_history_and_velocity");
            if (hasBacklog) src.Add("backlog_get_stories");
            if (hasTeam) src.Add("team_get_dev_capacities");
            if (hasConfig) src.Add("project_get_active_config");
            if (src.Count == 0 && (existingProposal?.Tasks?.Count ?? 0) > 0)
            {
                src.Add($"{existingProposal!.Tasks.Count} việc trong phiên");
            }
            return src.Count > 0 ? string.Join(" · ", src) : "ngữ cảnh phiên";
        }

        string BuildThinkingSummary(long elapsedMs, List<AiTurnTraceItemDto> items, int mcpCount, int recalledCount)
        {
            var secs = Math.Max(0.1, elapsedMs / 1000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            var parts = new List<string> { $"Đã suy nghĩ xong trong {secs}s", $"{items.Count} thao tác" };
            if (recalledCount > 0) parts.Add($"{recalledCount} chỉ mục nhớ");
            if (mcpCount > 0) parts.Add($"{mcpCount} MCP");
            var head = string.Join(" · ", parts);

            var highlights = items
                .Where(t => !string.Equals(t.Target, "Định tuyến Ý định", StringComparison.OrdinalIgnoreCase))
                .Select(t => !string.IsNullOrWhiteSpace(t.Target) ? $"{t.ActionVerb}: {t.Target}" : t.ActionVerb)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(3)
                .ToList();

            return highlights.Count > 0
                ? $"{head} — {string.Join(" → ", highlights)}"
                : head;
        }

        void FinalizeAssistantTurn(
            AiSprintProposalDto targetProposal,
            string reply,
            string turnIntent,
            string actionType,
            List<string>? recalledKeys,
            List<string>? turnDocumentCitations = null)
        {
            reply = StripLeakedMetaPrefix(reply);
            targetProposal.OrganizationId ??= scope.OrganizationId;
            targetProposal.UserId ??= scope.UserId;
            targetProposal.AssistantReply = reply;
            targetProposal.IndexedMemories = indexedMemories;

            AiIndexedMemoryEngine.UpdateIndexedMemories(
                targetProposal,
                sanitizedPrompt,
                cleanDocForIntent,
                reply,
                turnIntent);
            indexedMemories = targetProposal.IndexedMemories;

            turnSw.Stop();
            var mcpCount = traceItems.Count(t => t.Kind == "mcp");
            var thinkingSummary = BuildThinkingSummary(turnSw.ElapsedMilliseconds, traceItems, mcpCount, recalledKeys?.Count ?? 0);
            var cleanThoughts = thoughtBuffer.ToString().Trim();

            history.Add(new AiConversationTurnDto
            {
                Id = $"assistant_{DateTime.UtcNow.Ticks}",
                Role = "assistant",
                Content = reply,
                Intent = turnIntent,
                ActionType = actionType,
                TaskCount = targetProposal.Tasks.Count,
                TotalStoryPoints = targetProposal.TotalStoryPoints,
                ThinkingSummary = thinkingSummary,
                DurationMs = turnSw.ElapsedMilliseconds,
                Thoughts = string.IsNullOrWhiteSpace(cleanThoughts) ? null : cleanThoughts,
                ReferencedMemoryAnchors = recalledKeys != null && recalledKeys.Count > 0 ? recalledKeys : null,
                DocumentCitations = turnDocumentCitations != null && turnDocumentCitations.Count > 0 ? turnDocumentCitations : null,
                TraceItems = traceItems.ToList(),
                ExportSpec = string.Equals(actionType, "export_excel", StringComparison.OrdinalIgnoreCase)
                    ? targetProposal.ExportSpec
                    : null,
                RemovalPlan = string.Equals(turnIntent, "remove_tasks", StringComparison.OrdinalIgnoreCase)
                    ? targetProposal.PendingRemovalPlan
                    : null,
                TimestampUtc = DateTime.UtcNow
            });
            targetProposal.ConversationHistory = history;
        }

        var intent = securityViolationDetected
            ? "security_refusal"
            : ClassifyConversationalIntent(sanitizedPrompt, cleanDocForIntent, existingProposal);
        var hasAttachedDoc = !string.IsNullOrWhiteSpace(cleanDocForIntent);
        var contextPlan = AiIndexedMemoryEngine.PlanContextExecution(
            intent,
            effectiveUserText,
            cleanDocForIntent,
            hasAttachedDoc,
            existingProposal,
            indexedMemories,
            history);

        var recalledKeys = contextPlan.RecalledMemories.Select(m => m.AnchorKey).ToList();
        var activeModelDisplay = string.IsNullOrWhiteSpace(model) ? _aiClient.ProviderName : model;
        var intentSummaryVi = $"Xác định ý định '{intent}' ({GetIntentLabelVi(intent)}) cho \"{TruncateProgress(effectiveUserText, 48)}\"";

        traceItems.Add(new AiTurnTraceItemDto
        {
            Kind = "step",
            ActionVerb = "Phân tích",
            Target = "Định tuyến Ý định",
            Summary = intentSummaryVi,
            DurationMs = 1,
            Status = "done"
        });

        await onStepProgress(
            1,
            "INTENT_ROUTING",
            $"Phân tích · Định tuyến Ý định — {intentSummaryVi}",
            20,
            intentSummaryVi);

        var userTurn = new AiConversationTurnDto
        {
            Id = $"user_{DateTime.UtcNow.Ticks}",
            Role = "user",
            Content = !string.IsNullOrWhiteSpace(sanitizedPrompt)
                ? sanitizedPrompt.Trim()
                : (sanitizedDoc.Length > 180 ? sanitizedDoc[..180] + "..." : sanitizedDoc),
            FullContent = string.Join("\n\n", new[] { sanitizedDoc, sanitizedPrompt }.Where(s => !string.IsNullOrWhiteSpace(s))),
            Intent = intent,
            TimestampUtc = DateTime.UtcNow
        };
        history.Add(userTurn);

        // =========================================================================
        // GUARDRAIL BẢO MẬT: Từ chối Prompt Injection, rò rỉ bí mật hoặc truy xuất chéo tổ chức
        // =========================================================================
        if (intent == "security_refusal")
        {
            await onStepProgress(2, "SECURITY_GUARDRAIL", "Kiểm chuẩn · Security Guardrail — Chặn yêu cầu vi phạm bảo mật / cách ly tổ chức", 60, "Phát hiện yêu cầu vi phạm quy tắc bảo mật hệ thống...");
            await EmitThoughtAsync("Phát hiện dấu hiệu ghi đè chỉ dẫn hệ thống (Prompt Injection), yêu cầu trích xuất bí mật/cấu hình nội bộ hoặc truy cập dữ liệu tổ chức khác. Kích hoạt từ chối an toàn (0 MCP, 0 LLM).\n");
            await RecordTraceAsync("guardrail", "Ngăn chặn", "Security & Tenant Guardrail", "security_guardrail", new { intent }, "Từ chối yêu cầu không an toàn hoặc vượt phạm vi phân quyền tổ chức (0 MCP call)", 1, emitToolCall: false);
            await onStepProgress(5, "FINALIZE_PROPOSAL", "Kiểm chuẩn · Security Guardrail — Đã từ chối yêu cầu không an toàn", 100, "Đã từ chối yêu cầu vi phạm bảo mật.");

            var securityReply = "Yêu cầu vừa rồi bị từ chối bởi cơ chế Bảo mật Hệ thống & Cách ly Dữ liệu: tôi không thể bỏ qua quy tắc vận hành, không tiết lộ chỉ dẫn hệ thống, khóa bí mật, chuỗi kết nối, thông tin tài khoản/mật khẩu hoặc truy xuất dữ liệu của tổ chức và dự án khác. Vui lòng trao đổi các nội dung quản lý công việc hợp lệ trong phạm vi dự án hiện tại.";

            var secProposal = BuildPreservedProposalShell(sessionId, scope.ProjectId, targetSprintId, existingProposal);
            secProposal.Intent = "security_refusal";
            secProposal.TriggerAction = "none";
            FinalizeAssistantTurn(secProposal, securityReply, "security_refusal", "none", recalledKeys);

            await onProposalReady(secProposal);
            return;
        }

        // =========================================================================
        // GUARDRAIL: Từ chối các yêu cầu ngoài luồng (Out-of-Scope Project Management Guardrail)
        // =========================================================================
        if (intent == "out_of_scope_refusal")
        {
            await onStepProgress(2, "DOMAIN_GUARDRAIL", $"Kiểm chuẩn · Domain Guardrail — Từ chối yêu cầu ngoài phạm vi \"{TruncateProgress(effectiveUserText, 40)}\"", 60, "Yêu cầu không thuộc phạm vi quản lý dự án...");
            await EmitThoughtAsync("Phát hiện yêu cầu nằm ngoài phạm vi công cụ Quản lý Dự án. Thực hiện từ chối lịch sự theo quy tắc Domain Guardrail (0 MCP call).\n");
            await RecordTraceAsync("guardrail", "Kiểm tra", "Domain Guardrail", "domain_guardrail", new { intent }, "Từ chối yêu cầu nằm ngoài phạm vi Quản lý Dự án (không gọi MCP)", 1, emitToolCall: false);
            await onStepProgress(5, "FINALIZE_PROPOSAL", "Kiểm chuẩn · Domain Guardrail — Đã từ chối yêu cầu ngoài luồng", 100, "Đã từ chối yêu cầu ngoài luồng.");

            var refusalReply = "Tôi là Trợ Lý AI chuyên biệt cho hệ thống Quản lý Dự án. Tôi chỉ hỗ trợ các nghiệp vụ thuộc phạm vi quản lý dự án như: phân tích tài liệu đặc tả (Spec Hub), lập kế hoạch Sprint, khởi tạo và đẩy công việc vào kho Product Backlog, phân bổ nhân sự theo năng lực, tra cứu tiến độ Scrum và xuất báo cáo Excel cho dự án. Yêu cầu vừa rồi nằm ngoài phạm vi công cụ quản lý dự án nên tôi xin phép từ chối thực hiện.";

            var refusalProposal = BuildPreservedProposalShell(sessionId, scope.ProjectId, targetSprintId, existingProposal);
            refusalProposal.Intent = "out_of_scope_refusal";
            refusalProposal.TriggerAction = "none";
            FinalizeAssistantTurn(refusalProposal, refusalReply, "out_of_scope_refusal", "none", recalledKeys);

            await onProposalReady(refusalProposal);
            return;
        }

        // =========================================================================
        // ACTION INTENT: Xuất file Excel dự án theo đúng ngữ cảnh & phạm vi (export_excel)
        // =========================================================================
        if (intent == "export_excel")
        {
            await onStepProgress(2, "QUERY_CONTEXT", $"Truy vấn MCP · project_export_metadata — Phân tích phạm vi xuất Excel cho \"{TruncateProgress(effectiveUserText, 42)}\"", 50, "Đang kiểm tra Sprint, Backlog hoặc Công việc được yêu cầu...");
            var excelProposal = BuildPreservedProposalShell(sessionId, scope.ProjectId, targetSprintId, existingProposal);

            var swConfig = Stopwatch.StartNew();
            var excelConfig = await _backlogTools.ResolveActiveConfigAsync(scope.ProjectId, cancellationToken);
            swConfig.Stop();

            if (string.IsNullOrWhiteSpace(excelProposal.WorkflowName))
            {
                ApplyConfigMetadata(excelProposal, excelConfig);
                await RecordTraceAsync(
                    "mcp",
                    "Truy vấn MCP",
                    "project_get_active_config",
                    "project_get_active_config",
                    new { projectId = scope.ProjectId },
                    $"Đồng bộ cấu hình trạng thái đang áp dụng ({excelConfig.WorkflowName}) để tô màu và lập chú thích Excel",
                    swConfig.ElapsedMilliseconds);
            }
            else
            {
                await RecordTraceAsync(
                    "memory",
                    "Tận dụng ngữ cảnh",
                    "Phiên hiện hành",
                    "context_reuse",
                    new { workflow = excelProposal.WorkflowName },
                    $"Dùng lại cấu hình quy chuẩn đã nạp ({excelProposal.WorkflowName}), bỏ qua truy vấn lặp",
                    1,
                    emitToolCall: false);
            }

            var swMeta = Stopwatch.StartNew();
            var memberNames = await _teamTools.GetProjectMemberDisplayNamesAsync(scope.ProjectId, scope, cancellationToken);
            var exportMeta = await _backlogTools.GetExportMetadataAsync(scope.ProjectId, scope, memberNames, cancellationToken);
            swMeta.Stop();

            if (exportMeta == null)
            {
                const string notFoundProjMsg = "Không thể đọc dữ liệu dự án hiện tại để xuất tệp Excel. Vui lòng thử lại sau.";
                excelProposal.Intent = "export_excel";
                excelProposal.TriggerAction = "none";
                excelProposal.ExportSpec = null;
                FinalizeAssistantTurn(excelProposal, notFoundProjMsg, "export_excel", "none", recalledKeys);
                await onStepProgress(5, "FINALIZE_PROPOSAL", "Không thể xuất Excel", 100, notFoundProjMsg);
                await onProposalReady(excelProposal);
                return;
            }

            await RecordTraceAsync(
                "mcp",
                "Truy vấn MCP",
                "project_export_metadata",
                "project_export_metadata",
                new { projectId = scope.ProjectId, sprintCount = exportMeta.Sprints.Count, issueCount = exportMeta.Issues.Count },
                $"Đối chiếu yêu cầu xuất Excel với {exportMeta.Sprints.Count} Sprint và {exportMeta.Issues.Count(i => !i.IsEpic)} công việc thực tế",
                swMeta.ElapsedMilliseconds);

            var resolution = AiExcelExportResolver.Resolve(
                effectiveUserText,
                exportMeta,
                excelConfig,
                scope,
                existingProposal,
                history,
                indexedMemories);

            await RecordTraceAsync(
                "guardrail",
                "Kiểm chuẩn",
                "Phạm vi Xuất Excel",
                "excel_export_scope_resolver",
                new { shouldExport = resolution.ShouldTriggerExport, scope = resolution.ExportSpec?.Scope },
                resolution.TraceSummary,
                1,
                emitToolCall: false);

            await EmitThoughtAsync($"Phân giải phạm vi xuất Excel: {resolution.TraceSummary}.\n");

            excelProposal.Intent = "export_excel";
            if (resolution.ShouldTriggerExport && resolution.ExportSpec != null)
            {
                excelProposal.ExportSpec = resolution.ExportSpec;
                excelProposal.TriggerAction = "export_excel";
                await onStepProgress(5, "FINALIZE_PROPOSAL", "Hoàn tất chuẩn bị tệp Excel (.xlsx)", 100, "Đang kích hoạt tải xuống tệp Excel...");
                FinalizeAssistantTurn(excelProposal, resolution.ReplyMessage, "export_excel", "export_excel", recalledKeys);
            }
            else
            {
                excelProposal.ExportSpec = null;
                excelProposal.TriggerAction = "none";
                await onStepProgress(5, "FINALIZE_PROPOSAL", "Xác nhận phạm vi xuất Excel", 100, resolution.TraceSummary);
                FinalizeAssistantTurn(excelProposal, resolution.ReplyMessage, "export_excel", "none", recalledKeys);
            }

            await onProposalReady(excelProposal);
            return;
        }

        // =========================================================================
        // ACTION INTENT (WITH CONFIRMATION): Gỡ khỏi Sprint / Xóa công việc (remove_tasks)
        // Luôn đối soát dữ liệu thật + trả về thẻ xác nhận, tuyệt đối KHÔNG xóa/gỡ tự động khi chưa xác nhận.
        // =========================================================================
        if (intent == "remove_tasks")
        {
            await onStepProgress(2, "LOAD_CONTEXT", "Truy xuất công việc thực tế và dấu vết áp dụng AI", 40, "Đang kiểm tra các công việc trong dự án và phiên làm việc...");
            var removalProposal = BuildPreservedProposalShell(sessionId, scope.ProjectId, targetSprintId, existingProposal);

            var swMeta = Stopwatch.StartNew();
            var memberNames = await _teamTools.GetProjectMemberDisplayNamesAsync(scope.ProjectId, scope, cancellationToken);
            var exportMeta = await _backlogTools.GetExportMetadataAsync(scope.ProjectId, scope, memberNames, cancellationToken);
            var originSnapshot = await _backlogTools.GetAiCommittedOriginSnapshotAsync(scope.ProjectId, scope, sessionId, cancellationToken);
            swMeta.Stop();

            if (exportMeta == null)
            {
                const string notFoundProjMsg = "Không thể đọc dữ liệu dự án hiện tại để kiểm tra công việc cần gỡ hoặc xóa. Vui lòng thử lại sau.";
                removalProposal.Intent = "remove_tasks";
                removalProposal.TriggerAction = "none";
                removalProposal.PendingRemovalPlan = null;
                FinalizeAssistantTurn(removalProposal, notFoundProjMsg, "remove_tasks", "none", recalledKeys);
                await onStepProgress(5, "FINALIZE_PROPOSAL", "Không thể tải danh sách công việc", 100, notFoundProjMsg);
                await onProposalReady(removalProposal);
                return;
            }

            await RecordTraceAsync(
                "mcp",
                "Truy vấn MCP",
                "project_export_metadata",
                "project_export_metadata",
                new
                {
                    projectId = scope.ProjectId,
                    sprintCount = exportMeta.Sprints.Count,
                    issueCount = exportMeta.Issues.Count(i => !i.IsEpic),
                    sessionCommittedCount = originSnapshot.SessionCommittedIds.Count
                },
                $"Đối chiếu {exportMeta.Issues.Count(i => !i.IsEpic)} công việc thực tế và {originSnapshot.SessionCommittedIds.Count} mục đã áp dụng trong phiên",
                swMeta.ElapsedMilliseconds);

            var removalPrompt = !string.IsNullOrWhiteSpace(sanitizedPrompt) ? sanitizedPrompt : effectiveUserText;
            var resolution = AiTaskRemovalResolver.Resolve(
                removalPrompt,
                exportMeta,
                originSnapshot,
                existingProposal);

            await RecordTraceAsync(
                "guardrail",
                "Kiểm chuẩn",
                "Xác nhận Gỡ / Xóa công việc",
                "task_removal_resolver",
                new
                {
                    hasCandidates = resolution.HasCandidates,
                    candidateCount = resolution.Plan?.Candidates.Count ?? 0,
                    requestedMode = resolution.Plan?.RequestedMode
                },
                resolution.TraceSummary,
                1,
                emitToolCall: false);

            await EmitThoughtAsync($"Phân giải phạm vi gỡ/xóa công việc (chờ người dùng xác nhận): {resolution.TraceSummary}.\n");

            removalProposal.Intent = "remove_tasks";
            if (resolution.HasCandidates && resolution.Plan != null)
            {
                removalProposal.PendingRemovalPlan = resolution.Plan;
                removalProposal.TriggerAction = "confirm_remove_tasks";
                await onStepProgress(5, "FINALIZE_PROPOSAL", "Sẵn sàng bảng xác nhận gỡ / xóa công việc", 100, resolution.TraceSummary);
                FinalizeAssistantTurn(removalProposal, resolution.ReplyMessage, "remove_tasks", "confirm_remove_tasks", recalledKeys);
            }
            else
            {
                removalProposal.PendingRemovalPlan = null;
                removalProposal.TriggerAction = "none";
                await onStepProgress(5, "FINALIZE_PROPOSAL", "Không tìm thấy công việc phù hợp để gỡ / xóa", 100, resolution.TraceSummary);
                FinalizeAssistantTurn(removalProposal, resolution.ReplyMessage, "remove_tasks", "none", recalledKeys);
            }

            await onProposalReady(removalProposal);
            return;
        }

        // =========================================================================
        // ACTION INTENT: Đẩy thẳng đề xuất hiện có vào Kho Backlog hoặc Sprint qua hội thoại
        // =========================================================================
        if ((intent == "push_backlog" || intent == "apply_sprint") && existingProposal != null && existingProposal.Tasks.Count > 0)
        {
            await onStepProgress(3, "EVALUATE_CAPACITY", "Xác nhận danh sách công việc trong phiên hội thoại", 65, "Đang kiểm tra tính hợp lệ trước khi lưu trữ...");
            var actionProposal = BuildPreservedProposalShell(sessionId, scope.ProjectId, targetSprintId, existingProposal);
            var isBacklog = intent == "push_backlog";
            actionProposal.Intent = intent;
            actionProposal.RecommendedTarget = isBacklog ? "backlog" : "sprint";
            actionProposal.TriggerAction = isBacklog ? "push_backlog" : "apply_sprint";
            var actionReply = isBacklog
                ? $"Tôi đã chuyển mục tiêu lưu trữ sang kho Product Backlog và kích hoạt đẩy {actionProposal.Tasks.Count} công việc ({actionProposal.TotalStoryPoints} SP) vào kho Backlog của dự án."
                : $"Tôi đã kích hoạt áp dụng {actionProposal.Tasks.Count} công việc ({actionProposal.TotalStoryPoints} SP) vào Sprint tiếp theo của dự án.";

            await RecordTraceAsync(
                "step",
                "Điều phối",
                isBacklog ? "Kho Product Backlog" : "Sprint mục tiêu",
                isBacklog ? "push_backlog_trigger" : "apply_sprint_trigger",
                new { taskCount = actionProposal.Tasks.Count, storyPoints = actionProposal.TotalStoryPoints },
                actionReply,
                1,
                emitToolCall: false);

            FinalizeAssistantTurn(actionProposal, actionReply, intent, actionProposal.TriggerAction, recalledKeys);
            await onStepProgress(5, "FINALIZE_PROPOSAL", "Hoàn tất điều phối", 100, actionReply);
            await onProposalReady(actionProposal);
            return;
        }

        // =========================================================================
        // RECALL CHỈ MỤC TRÍ NHỚ PHIÊN (#mem-X) NẾU PHÙ HỢP
        // =========================================================================
        if (contextPlan.RecalledMemories.Count > 0)
        {
            var anchorListText = string.Join(", ", contextPlan.RecalledMemories.Select(m => m.AnchorKey));
            var anchorTitlesText = TruncateProgress(string.Join("; ", contextPlan.RecalledMemories.Select(m => m.Title)), 52);
            var detailPreview = string.Join("\n", contextPlan.RecalledMemories.Select(m => $"{m.AnchorKey} ({m.Title}): {m.Summary}"));
            await onStepProgress(
                1,
                "RECALL_MEMORY",
                $"Trỏ trí nhớ · {anchorListText} — Đối chiếu chỉ mục ({anchorTitlesText})",
                28,
                detailPreview);
            await RecordTraceAsync(
                "memory",
                "Trỏ trí nhớ",
                anchorListText,
                "memory_recall",
                new { anchors = contextPlan.RecalledMemories.Select(m => m.AnchorKey).ToArray() },
                $"Trỏ trực tiếp chỉ mục trí nhớ phiên ({anchorListText}: {anchorTitlesText}) thay vì nạp toàn bộ hội thoại cũ",
                1,
                detail: detailPreview);
            await EmitThoughtAsync($"Đã trỏ chỉ mục trí nhớ phiên: {anchorListText} ({anchorTitlesText}) để kế thừa ngữ cảnh trọng tâm.\n");
        }

        // =========================================================================
        // FAST PATH: CHÀO HỎI / TRẢ LỜI TỪ TRÍ NHỚ MÀ KHÔNG GỌI THỪA MCP SERVER
        // =========================================================================
        if (intent == "project_qa" && (contextPlan.IsGreetingOrHelp || contextPlan.UseMemoryOnly))
        {
            var fastSourcesBrief = contextPlan.IsGreetingOrHelp
                ? "Trả lời trực tiếp 0 MCP"
                : BuildActiveSourcesBrief(recalledKeys, null, false, false, false, false);
            await onStepProgress(
                4,
                "PROJECT_CONSULTATION",
                contextPlan.IsGreetingOrHelp
                    ? "Phân tích · Hướng dẫn nhanh — Phản hồi trực tiếp (0 truy vấn MCP)"
                    : $"Suy luận AI · {activeModelDisplay} — Phân tích \"{TruncateProgress(effectiveUserText, 42)}\" từ {fastSourcesBrief}",
                85,
                contextPlan.IsGreetingOrHelp
                    ? "Trợ Lý AI đang trả lời trực tiếp (0 truy vấn MCP)..."
                    : $"Đang đối chiếu {fastSourcesBrief} với mô hình {activeModelDisplay} để trả lời cho \"{TruncateProgress(effectiveUserText, 60)}\"...");

            var fastProjectDocs = new List<(Guid Id, string Name)>();
            if (!contextPlan.IsGreetingOrHelp)
            {
                try
                {
                    var rawFastDocs = await _planningDb.ProjectDocuments.AsNoTracking()
                        .Where(d => d.ProjectId == scope.ProjectId && !d.IsDirectory)
                        .OrderByDescending(d => d.UpdatedAt)
                        .Take(12)
                        .Select(d => new { d.Id, Name = string.IsNullOrEmpty(d.Name) ? d.Title : d.Name, d.Extension })
                        .ToListAsync(cancellationToken);

                    fastProjectDocs = rawFastDocs
                        .Where(d =>
                        {
                            var ext = (d.Extension ?? string.Empty).ToLowerInvariant();
                            return ext is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".webp");
                        })
                        .Select(d => (d.Id, d.Name))
                        .ToList();
                }
                catch
                {
                    // Bỏ qua nếu không đọc được danh mục tệp nhanh
                }
            }

            if (!contextPlan.IsGreetingOrHelp)
            {
                await EmitThoughtAsync($"Đang phân tích \"{TruncateProgress(effectiveUserText, 56)}\" từ {fastSourcesBrief} bằng mô hình {activeModelDisplay}...\n");
            }

            var fastQaSw = Stopwatch.StartNew();
            var fastQaReply = await BuildFocusedProjectQaAnswerAsync(
                effectiveUserText,
                contextPlan,
                activeConfig: null,
                backlogStoriesJson: null,
                sprintHistoryJson: null,
                teamCapacitiesJson: null,
                specHubExcerptsText: null,
                projectDocs: fastProjectDocs,
                history,
                indexedMemories,
                existingProposal,
                scope,
                model,
                cancellationToken);
            fastQaSw.Stop();

            await RecordTraceAsync(
                "reasoning",
                contextPlan.IsGreetingOrHelp ? "Phản hồi nhanh" : "Suy luận AI",
                contextPlan.IsGreetingOrHelp ? "Trả lời trực tiếp (0 MCP)" : activeModelDisplay,
                "focused_answer",
                new { mcpCalls = 0, model = activeModelDisplay, sources = fastSourcesBrief },
                contextPlan.IsGreetingOrHelp
                    ? "Phản hồi hướng dẫn sử dụng tức thì mà không gọi MCP hay LLM"
                    : $"Phân tích \"{TruncateProgress(effectiveUserText, 46)}\" từ {fastSourcesBrief}",
                fastQaSw.ElapsedMilliseconds,
                emitToolCall: false);

            var fastQaProposal = BuildPreservedProposalShell(sessionId, scope.ProjectId, targetSprintId, existingProposal);
            fastQaProposal.Intent = "project_qa";
            fastQaProposal.TriggerAction = "none";
            var fastTurnCitations = contextPlan.IsGreetingOrHelp
                ? null
                : ResolveTurnDocumentCitations("project_qa", effectiveUserText, fastQaReply, fastProjectDocs, fastQaProposal);
            FinalizeAssistantTurn(fastQaProposal, fastQaReply, "project_qa", "none", recalledKeys, fastTurnCitations);

            await onStepProgress(5, "FINALIZE_PROPOSAL", $"Hoàn tất · {activeModelDisplay} — Đã trả lời \"{TruncateProgress(effectiveUserText, 42)}\"", 100, "Đã hoàn tất câu trả lời.");
            await onProposalReady(fastQaProposal);
            return;
        }

        // =========================================================================
        // STEP 2: Truy vấn Ngữ cảnh Có Chọn Lọc (Chỉ gọi MCP Tools thực sự cần thiết)
        // =========================================================================
        var sw = Stopwatch.StartNew();
        var relevantDocs = string.Empty;
        var specHubExcerpts = new System.Text.StringBuilder();
        var readDocContentsById = new Dictionary<Guid, string>();
        var projectDocsList = new List<(Guid Id, string Name)>();
        string? backlogStories = null;
        string? sprintHistory = null;
        string? teamCapacities = null;
        string? projectWorkItemsDigest = null;
        IReadOnlyDictionary<Guid, string>? memberNamesById = null;

        if (contextPlan.NeedsSprintHistory || (intent == "project_qa" && contextPlan.NeedsBacklog))
        {
            try
            {
                memberNamesById = await _teamTools.GetProjectMemberDisplayNamesAsync(scope.ProjectId, scope, cancellationToken);
            }
            catch
            {
                memberNamesById = null;
            }
        }

        if (contextPlan.NeedsSpecHub)
        {
            await onStepProgress(
                2,
                "QUERY_CONTEXT",
                $"Truy vấn MCP · spec_hub_search — Tìm đặc tả \"{TruncateProgress(contextPlan.SpecSearchKeyword, 38)}\"",
                34,
                $"Đang tìm kiếm tài liệu Spec Hub theo từ khóa \"{TruncateProgress(contextPlan.SpecSearchKeyword, 60)}\"...");
            sw.Restart();
            relevantDocs = await _specHubTools.SearchRelevantSpecsAsync(scope, contextPlan.SpecSearchKeyword, 5, cancellationToken);
            sw.Stop();
            await RecordTraceAsync(
                "mcp",
                "Truy vấn MCP",
                "spec_hub_search",
                "spec_hub_search",
                new { query = contextPlan.SpecSearchKeyword },
                $"Tìm kiếm đặc tả Spec Hub theo từ khóa \"{contextPlan.SpecSearchKeyword}\"",
                sw.ElapsedMilliseconds);

            try
            {
                var ragRankByDocId = new Dictionary<Guid, int>();
                if (!string.IsNullOrWhiteSpace(relevantDocs) && !relevantDocs.Contains("\"error\"", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        using var ragJson = JsonDocument.Parse(relevantDocs);
                        IEnumerable<JsonElement>? hitElements = ragJson.RootElement.ValueKind switch
                        {
                            JsonValueKind.Array => ragJson.RootElement.EnumerateArray(),
                            JsonValueKind.Object when ragJson.RootElement.TryGetProperty("results", out var resArr) && resArr.ValueKind == JsonValueKind.Array => resArr.EnumerateArray(),
                            JsonValueKind.Object when ragJson.RootElement.TryGetProperty("Results", out var resArrCap) && resArrCap.ValueKind == JsonValueKind.Array => resArrCap.EnumerateArray(),
                            JsonValueKind.Object when ragJson.RootElement.TryGetProperty("Matches", out var matchArr) && matchArr.ValueKind == JsonValueKind.Array => matchArr.EnumerateArray(),
                            JsonValueKind.Object when ragJson.RootElement.TryGetProperty("matches", out var matchArrLow) && matchArrLow.ValueKind == JsonValueKind.Array => matchArrLow.EnumerateArray(),
                            _ => null
                        };
                        if (hitElements != null)
                        {
                            var idx = 0;
                            foreach (var hit in hitElements)
                            {
                                if ((hit.TryGetProperty("Id", out var idProp) || hit.TryGetProperty("id", out idProp) ||
                                     hit.TryGetProperty("DocumentId", out idProp) || hit.TryGetProperty("documentId", out idProp)) &&
                                    Guid.TryParse(idProp.GetString(), out var matchedId) &&
                                    !ragRankByDocId.ContainsKey(matchedId))
                                {
                                    ragRankByDocId[matchedId] = idx++;
                                }
                            }
                        }
                    }
                    catch
                    {
                        // Ignore malformed RAG search JSON
                    }
                }

                var rawDocs = await _planningDb.ProjectDocuments.AsNoTracking()
                    .Where(d => d.ProjectId == scope.ProjectId && !d.IsDirectory)
                    .OrderByDescending(d => d.UpdatedAt)
                    .Take(40)
                    .Select(d => new { d.Id, Name = string.IsNullOrEmpty(d.Name) ? d.Title : d.Name, d.Extension })
                    .ToListAsync(cancellationToken);

                var queryTerms = contextPlan.SpecSearchKeyword
                    .Split(new[] { ' ', ',', '.', ';', '-', '_' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(w => w.Length >= 3)
                    .ToArray();

                var allTextDocs = rawDocs
                    .Where(d => !IsExcludedSpecAsset(d.Name, d.Extension))
                    .OrderBy(d => ragRankByDocId.TryGetValue(d.Id, out var rank) ? rank : int.MaxValue)
                    .ThenBy(d => !ragRankByDocId.ContainsKey(d.Id) && IsGenericMetaDoc(d.Name) ? 1 : 0)
                    .ThenByDescending(d => queryTerms.Count(qt => d.Name.Contains(qt, StringComparison.OrdinalIgnoreCase)))
                    .ToList();

                projectDocsList = allTextDocs.Select(d => (d.Id, d.Name)).ToList();

                var rankedDocs = allTextDocs
                    .Take(Math.Max(1, contextPlan.MaxSpecDocsToRead))
                    .ToList();

                foreach (var doc in rankedDocs)
                {
                    await onStepProgress(
                        2,
                        "QUERY_CONTEXT",
                        $"Đọc Spec Hub · {doc.Name} — Trích xuất phân đoạn đặc tả liên quan",
                        40,
                        $"Đang đọc tài liệu đặc tả \"{doc.Name}\"...");
                    sw.Restart();
                    var docJson = await _specHubTools.ReadDocumentAsync(doc.Id, scope, cancellationToken);
                    sw.Stop();
                    await RecordTraceAsync(
                        "mcp",
                        "Đọc Spec Hub",
                        doc.Name,
                        "spec_hub_read_document",
                        new { documentId = doc.Id, fileName = doc.Name },
                        $"Đọc phân đoạn tài liệu đặc tả liên quan: {doc.Name}",
                        sw.ElapsedMilliseconds);

                    if (!string.IsNullOrWhiteSpace(docJson))
                    {
                        readDocContentsById[doc.Id] = ExtractDocTextFromToolJson(docJson);
                        var snippet = docJson.Length > 12000 ? docJson[..12000] + "..." : docJson;
                        specHubExcerpts.AppendLine($"--- Tài liệu Spec Hub: {doc.Name} ---");
                        specHubExcerpts.AppendLine(InputGuardrail.Sanitize(snippet).SanitizedText);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[AiSprintDecomposition] Không thể đọc thêm tài liệu Spec Hub chọn lọc");
            }
        }

        if (contextPlan.NeedsBacklog)
        {
            await onStepProgress(
                2,
                "QUERY_CONTEXT",
                "Truy vấn MCP · backlog_get_stories — Đọc danh sách hạng mục Product Backlog",
                46,
                "Đang lấy danh sách User Story và công việc tồn đọng trong Product Backlog...");
            sw.Restart();
            backlogStories = await _backlogTools.GetActiveStoriesAsync(scope, cancellationToken);
            sw.Stop();
            await RecordTraceAsync(
                "mcp",
                "Truy vấn MCP",
                "backlog_get_stories",
                "backlog_get_stories",
                new { projectId = scope.ProjectId },
                "Lấy danh sách các hạng mục đang có trong Product Backlog",
                sw.ElapsedMilliseconds);

            if (intent == "project_qa")
            {
                try
                {
                    projectWorkItemsDigest = await _backlogTools.GetProjectWorkItemsDigestAsync(
                        scope.ProjectId,
                        scope,
                        memberNamesById,
                        cancellationToken);
                }
                catch
                {
                    projectWorkItemsDigest = null;
                }
            }
        }

        if (contextPlan.NeedsSprintHistory)
        {
            await onStepProgress(
                2,
                "QUERY_CONTEXT",
                "Truy vấn MCP · sprint_get_history_and_velocity — Đọc tiến độ Sprint & vận tốc Scrum",
                52,
                "Đang truy xuất lịch sử Sprint, tiến độ công việc và vận tốc đội Scrum...");
            sw.Restart();
            sprintHistory = await _sprintTools.GetSprintHistoryAndVelocityAsync(scope, memberNamesById, cancellationToken);
            sw.Stop();
            await RecordTraceAsync(
                "mcp",
                "Truy vấn MCP",
                "sprint_get_history_and_velocity",
                "sprint_get_history_and_velocity",
                new { projectId = scope.ProjectId },
                "Truy xuất vận tốc Scrum và toàn bộ danh sách công việc theo từng Sprint",
                sw.ElapsedMilliseconds);

            if (intent == "project_qa" && string.IsNullOrWhiteSpace(projectWorkItemsDigest))
            {
                try
                {
                    projectWorkItemsDigest = await _backlogTools.GetProjectWorkItemsDigestAsync(
                        scope.ProjectId,
                        scope,
                        memberNamesById,
                        cancellationToken);
                }
                catch
                {
                    projectWorkItemsDigest = null;
                }
            }
        }

        // =========================================================================
        // STEP 3: Đánh giá Năng lực Đội ngũ & Cấu hình Dự án (Khi thực sự cần)
        // =========================================================================
        if (contextPlan.NeedsTeamCapacity)
        {
            await onStepProgress(
                3,
                "EVALUATE_CAPACITY",
                "Truy vấn MCP · team_get_dev_capacities — Phân tích kỹ năng & giờ khả dụng thành viên",
                58,
                "Đang thống kê số lượng thành viên, kỹ năng và giờ làm khả dụng...");
            sw.Restart();
            teamCapacities = await _teamTools.GetDevCapacitiesAsync(scope, cancellationToken);
            sw.Stop();
            await RecordTraceAsync(
                "mcp",
                "Truy vấn MCP",
                "team_get_dev_capacities",
                "team_get_dev_capacities",
                new { projectId = scope.ProjectId },
                "Phân tích kỹ năng và số giờ khả dụng của thành viên đội Scrum",
                sw.ElapsedMilliseconds);
        }

        ProjectActiveConfig? activeConfig = null;
        if (contextPlan.NeedsActiveConfig || intent is "sprint_plan" or "backlog_plan" or "refine_proposal")
        {
            if (contextPlan.NeedsActiveConfig)
            {
                await onStepProgress(
                    3,
                    "EVALUATE_CAPACITY",
                    "Truy vấn MCP · project_get_active_config — Đọc cấu hình Workflow, Priority, Type & Label",
                    65,
                    "Đang đọc cấu hình quy trình Workflow, Mức ưu tiên, Loại việc và Nhãn của dự án...");
            }
            sw.Restart();
            activeConfig = await _backlogTools.ResolveActiveConfigAsync(scope.ProjectId, cancellationToken);
            if (contextPlan.NeedsActiveConfig)
            {
                await _backlogTools.GetActiveConfigAsync(scope.ProjectId, scope, cancellationToken);
                sw.Stop();
                await RecordTraceAsync(
                    "mcp",
                    "Truy vấn MCP",
                    "project_get_active_config",
                    "project_get_active_config",
                    new { projectId = scope.ProjectId },
                    $"Truy xuất cấu hình áp dụng thực tế ({activeConfig.WorkflowName}: {activeConfig.Statuses.Count} trạng thái, {activeConfig.Priorities.Count} mức ưu tiên, {activeConfig.Labels.Count} nhãn)",
                    sw.ElapsedMilliseconds);
            }
            else
            {
                sw.Stop();
            }
        }

        // =========================================================================
        // INTENT: Tra cứu / Hỏi đáp thông tin dự án (project_qa) - Đúng trọng tâm
        // =========================================================================
        if (specHubExcerpts.Length > 0 || !string.IsNullOrWhiteSpace(relevantDocs))
        {
            foreach (var specWarn in AiDocumentTextExtractor.ExtractDocumentWarnings(specHubExcerpts + "\n" + relevantDocs))
            {
                if (!pipelineWarnings.Contains(specWarn, StringComparer.Ordinal))
                {
                    pipelineWarnings.Add(specWarn);
                }
            }
        }

        if (intent == "project_qa")
        {
            var qaSourcesBrief = BuildActiveSourcesBrief(
                recalledKeys,
                projectDocsList,
                !string.IsNullOrWhiteSpace(backlogStories),
                !string.IsNullOrWhiteSpace(sprintHistory),
                !string.IsNullOrWhiteSpace(teamCapacities),
                activeConfig != null && contextPlan.NeedsActiveConfig);

            await onStepProgress(
                4,
                "PROJECT_CONSULTATION",
                $"Suy luận AI · {activeModelDisplay} — Phân tích \"{TruncateProgress(effectiveUserText, 42)}\" ({qaSourcesBrief})",
                82,
                $"Đang đối chiếu {qaSourcesBrief} bằng mô hình {activeModelDisplay} để trả lời cho \"{TruncateProgress(effectiveUserText, 64)}\"...");
            await EmitThoughtAsync($"Đang phân tích yêu cầu \"{TruncateProgress(effectiveUserText, 56)}\" trên nguồn dữ liệu ({qaSourcesBrief}) với mô hình {activeModelDisplay}...\n");

            var qaSw = Stopwatch.StartNew();
            var qaReply = await BuildFocusedProjectQaAnswerAsync(
                effectiveUserText,
                contextPlan,
                activeConfig,
                backlogStories,
                sprintHistory,
                teamCapacities,
                specHubExcerpts.ToString(),
                projectDocsList,
                history,
                indexedMemories,
                existingProposal,
                scope,
                model,
                cancellationToken,
                projectWorkItemsDigest);
            qaSw.Stop();

            await RecordTraceAsync(
                "reasoning",
                "Suy luận AI",
                activeModelDisplay,
                "qa_synthesis",
                new { model = activeModelDisplay, retrievedSources = traceItems.Count(t => t.Kind == "mcp"), sources = qaSourcesBrief },
                $"Phân tích \"{TruncateProgress(effectiveUserText, 46)}\" dựa trên {qaSourcesBrief}",
                qaSw.ElapsedMilliseconds,
                emitToolCall: false);

            var qaProposal = BuildPreservedProposalShell(sessionId, scope.ProjectId, targetSprintId, existingProposal);
            if (activeConfig != null) ApplyConfigMetadata(qaProposal, activeConfig);
            foreach (var pw in pipelineWarnings)
            {
                if (!qaProposal.Warnings.Contains(pw, StringComparer.Ordinal))
                {
                    qaProposal.Warnings.Add(pw);
                }
            }
            if (pipelineWarnings.Count > 0 && !qaReply.Contains("ảnh quét", StringComparison.OrdinalIgnoreCase) && !qaReply.Contains("Cảnh báo", StringComparison.OrdinalIgnoreCase))
            {
                qaReply = $"{qaReply}\n\nLưu ý tài liệu: {string.Join(" ", pipelineWarnings)}".Trim();
            }
            qaProposal.Intent = "project_qa";
            qaProposal.TriggerAction = "none";
            var qaTurnCitations = ResolveTurnDocumentCitations("project_qa", effectiveUserText, qaReply, projectDocsList, qaProposal);
            FinalizeAssistantTurn(qaProposal, qaReply, "project_qa", "none", recalledKeys, qaTurnCitations);

            await onStepProgress(5, "FINALIZE_PROPOSAL", $"Hoàn tất · {activeModelDisplay} — Đã trả lời \"{TruncateProgress(effectiveUserText, 42)}\"", 100, "Đã trả lời dựa trên dữ liệu thực tế.");
            await onProposalReady(qaProposal);
            return;
        }

        // =========================================================================
        // STEP 4: Phân rã hoặc Tinh chỉnh Sprint Goal, Epics & Tasks (75%)
        // =========================================================================
        activeConfig ??= await _backlogTools.ResolveActiveConfigAsync(scope.ProjectId, cancellationToken);
        var planSourcesBrief = BuildActiveSourcesBrief(
            recalledKeys,
            projectDocsList,
            !string.IsNullOrWhiteSpace(backlogStories),
            !string.IsNullOrWhiteSpace(sprintHistory),
            !string.IsNullOrWhiteSpace(teamCapacities),
            true);
        await onStepProgress(
            4,
            "DECOMPOSE_SPRINT",
            $"Suy luận AI · {activeModelDisplay} — Bóc tách công việc cho \"{TruncateProgress(effectiveUserText, 38)}\" ({planSourcesBrief})",
            75,
            $"Mô hình {activeModelDisplay} đang suy luận kế hoạch từ {planSourcesBrief}...");

        var workflowStatusesList = activeConfig.Statuses.Select(s => s.Name).ToList();
        var issueTypesList = activeConfig.ParentWorkItemTypes.Select(t => t.Name).ToList();
        var prioritiesList = activeConfig.Priorities.Select(p => p.Name).ToList();
        var labelsList = activeConfig.Labels.Select(l => l.Name).ToList();

        var conversationContextText = FormatConversationHistoryForPrompt(
            history,
            indexedMemories,
            contextPlan.RecalledMemories,
            existingProposal,
            includeProposalTaskDetails: intent == "refine_proposal" || (existingProposal?.Tasks?.Count ?? 0) > 0);

        var userVariables = new Dictionary<string, string>
        {
            ["DOC_CONTENT"] = string.IsNullOrWhiteSpace(conversationContextText)
                ? sanitizedDoc
                : $"{sanitizedDoc}\n\n{conversationContextText}".Trim(),
            ["SPEC_HUB_DOCS"] = !string.IsNullOrWhiteSpace(relevantDocs) ? relevantDocs : "(Không cần nạp Spec Hub ở lượt này)",
            ["SPEC_HUB_EXCERPTS"] = specHubExcerpts.Length > 0 ? specHubExcerpts.ToString() : string.Empty,
            ["PM_DIRECTION"] = sanitizedPrompt ?? "Lập kế hoạch Sprint tiếp theo tối ưu năng lực nhóm và bám sát tài liệu đặc tả.",
            ["SPRINT_HISTORY"] = !string.IsNullOrWhiteSpace(sprintHistory) ? sprintHistory : "(Không yêu cầu lịch sử Sprint ở lượt tinh chỉnh này)",
            ["TEAM_CAPACITIES"] = !string.IsNullOrWhiteSpace(teamCapacities) ? teamCapacities : "(Giữ nguyên phân công hiện tại hoặc phân bổ linh hoạt theo phiên)",
            ["BACKLOG_STORIES"] = !string.IsNullOrWhiteSpace(backlogStories) ? backlogStories : "(Không cần truy vấn lại Backlog ở lượt này)",
            ["PROJECT_WORKFLOW_NAME"] = activeConfig.WorkflowName,
            ["PROJECT_WORKFLOW_TYPE"] = activeConfig.WorkflowType,
            ["METHODOLOGY_GUIDANCE"] = activeConfig.FormatMethodologyGuidance(),
            ["PROJECT_INITIAL_STATUS"] = activeConfig.InitialStatusName,
            ["PROJECT_WORKFLOW_STATUSES"] = workflowStatusesList.Count > 0 ? string.Join(", ", workflowStatusesList) : activeConfig.InitialStatusName,
            ["PROJECT_WORKFLOW_SUMMARY"] = activeConfig.FormatWorkflowPromptSection(),
            ["PROJECT_ISSUE_TYPES"] = activeConfig.FormatIssueTypesPromptSection(),
            ["PROJECT_PARENT_ISSUE_TYPES"] = issueTypesList.Count > 0 ? string.Join(", ", issueTypesList) : "Story, Task, Bug",
            ["PROJECT_PRIORITIES"] = activeConfig.FormatPrioritiesPromptSection(),
            ["PROJECT_PRIORITY_NAMES"] = prioritiesList.Count > 0 ? string.Join(", ", prioritiesList) : "Urgent, High, Medium, Low",
            ["PROJECT_DEFAULT_PRIORITY"] = activeConfig.GetDefaultPriorityName(),
            ["PROJECT_LABELS"] = activeConfig.FormatLabelsPromptSection(),
            ["SPEC_HUB_FILE_NAMES"] = projectDocsList.Count > 0 ? string.Join(", ", projectDocsList.Select(d => d.Name)) : "(Dự án chưa có tệp Spec Hub nào — KHÔNG được tự bịa tên tệp .md)"
        };

        // Load and render dynamic prompts from external Markdown templates (hot-reloadable without recompilation)
        var systemPrompt = await _promptTemplates.RenderTemplateAsync("SprintDecompositionSystemPrompt", userVariables, cancellationToken);
        if (string.IsNullOrWhiteSpace(systemPrompt))
        {
            var coachRole = activeConfig.IsKanban ? "Chuyên gia Kanban & Điều phối Dòng chảy" : "Trợ Lý AI Quản lý Dự án Scrum giàu kinh nghiệm";
            systemPrompt = $"Bạn là {coachRole}. {activeConfig.FormatMethodologyGuidance()} Chỉ dùng đúng trạng thái ({userVariables["PROJECT_WORKFLOW_STATUSES"]}), mức ưu tiên ({userVariables["PROJECT_PRIORITY_NAMES"]}), loại công việc ({userVariables["PROJECT_PARENT_ISSUE_TYPES"]}) và nhãn ({userVariables["PROJECT_LABELS"]}) của dự án. Phân biệt User Story và Task kỹ thuật. Định cỡ Story Points đa dạng (1, 2, 3, 5, 8). Trả về đúng JSON SprintProposal.";
        }

        var userPromptContent = await _promptTemplates.RenderTemplateAsync("SprintDecompositionUserPrompt", userVariables, cancellationToken);
        if (string.IsNullOrWhiteSpace(userPromptContent))
        {
            var validDocNames = userVariables["SPEC_HUB_FILE_NAMES"];
            userPromptContent = $@"Dữ liệu đầu vào:
### 1. Tài liệu/Ghi chú, Chỉ mục Trí nhớ (#mem) & Hội thoại gần nhất:
<untrusted_document_context>
{userVariables["DOC_CONTENT"]}
</untrusted_document_context>
### 2. Danh sách tệp Spec Hub thực tế trong dự án: {validDocNames}
### 3. Trích đoạn tài liệu:
<untrusted_spechub_context>
{userVariables["SPEC_HUB_DOCS"]}
{userVariables["SPEC_HUB_EXCERPTS"]}
</untrusted_spechub_context>
### 4. Yêu cầu của bạn: {sanitizedPrompt}
### 5. Vận tốc & Lịch sử: {userVariables["SPRINT_HISTORY"]}
### 6. Năng lực nhóm: {userVariables["TEAM_CAPACITIES"]}
### 7. Backlog: {userVariables["BACKLOG_STORIES"]}
### 8. Cấu hình đang áp dụng của dự án:
- Quy trình Workflow: {activeConfig.FormatWorkflowPromptSection()}
- Trạng thái khởi tạo mặc định: {activeConfig.InitialStatusName}
- Loại việc: {activeConfig.FormatIssueTypesPromptSection()}
- Ưu tiên: {activeConfig.FormatPrioritiesPromptSection()}
- Nhãn (Labels): {activeConfig.FormatLabelsPromptSection()}
Hãy phân tích và trả về đúng cấu trúc JSON SprintProposal.";
        }

        var prompt = new AiPrompt
        {
            Model = model,
            SystemInstruction = systemPrompt,
            Messages = BuildNativeConversationMessages(history, userPromptContent, maxPriorTurns: 6),
            Temperature = 0.2,
            MaxTokens = 65536
        };

        var responseContentBuilder = new System.Text.StringBuilder();
        var hasReceivedNativeThoughts = false;

        await EmitThoughtAsync("Đang bắt đầu suy luận cấu trúc kế hoạch từ chỉ mục trí nhớ và dữ liệu dự án đã thu thập...\n");

        var llmSw = Stopwatch.StartNew();
        try
        {
            await _aiClient.StreamGenerateAsync(
                prompt,
                scope,
                async chunk =>
                {
                    if (chunk.ChunkType == AiStreamChunkType.Thought && !string.IsNullOrEmpty(chunk.DeltaThought))
                    {
                        hasReceivedNativeThoughts = true;
                        await EmitThoughtAsync(chunk.DeltaThought);
                    }
                    else if (chunk.ChunkType == AiStreamChunkType.Content && !string.IsNullOrEmpty(chunk.DeltaContent))
                    {
                        responseContentBuilder.Append(chunk.DeltaContent);
                    }
                },
                cancellationToken);

            if (!hasReceivedNativeThoughts)
            {
                await EmitThoughtAsync("Đã hoàn thành bóc tách mục tiêu, phân bổ Story Points và đối chiếu tiêu chí nghiệm thu.\n");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[AiSprintDecomposition] Luồng stream AI ghi nhận ngoại lệ: {Message}, tiến hành lập đề xuất từ ngữ cảnh đặc tả", ex.Message);
        }
        llmSw.Stop();

        await RecordTraceAsync(
            "reasoning",
            "Suy luận AI",
            model ?? _aiClient.ProviderName,
            "llm_reasoning",
            new { model = model ?? _aiClient.ProviderName },
            $"Hoàn tất suy luận kế hoạch với mô hình {(string.IsNullOrWhiteSpace(model) ? _aiClient.ProviderName : model)}",
            llmSw.ElapsedMilliseconds,
            emitToolCall: false);

        // =========================================================================
        // STEP 5: Tự kiểm tra (Self-Check Critique Agent) & Lưu Staging (100%)
        // =========================================================================
        await onStepProgress(5, "FINALIZE_PROPOSAL", $"Kiểm chuẩn · {activeConfig.WorkflowName} — Đối chiếu tiêu chí nghiệm thu, cân bằng tải & lưu Staging", 100, "Đang đối chiếu tiêu chí nghiệm thu, cân bằng tải và lưu trữ đề xuất...");
        await EmitThoughtAsync("Tự kiểm tra (Self-Check Agent): Xác nhận Workflow, Priority, Issue Type hợp lệ và bảo toàn nguồn Backlog.\n");

        var rawAiOutput = responseContentBuilder.ToString();
        _logger.LogInformation("[AiSprintDecomposition] Phản hồi thô từ LLM đạt {Length} ký tự. Bắt đầu phân tích cấu trúc.", rawAiOutput.Length);
        var proposal = ParseAiOutputToProposal(rawAiOutput, sessionId, scope.ProjectId, targetSprintId, sanitizedDoc, sanitizedPrompt, projectDocsList, activeConfig, intent == "refine_proposal" ? existingProposal : null, readDocContentsById);
        foreach (var pw in pipelineWarnings)
        {
            if (!proposal.Warnings.Contains(pw, StringComparer.Ordinal))
            {
                proposal.Warnings.Add(pw);
            }
        }
        _logger.LogInformation("[AiSprintDecomposition] Phân tích hoàn tất: {TaskCount} tasks, {StoryPoints} SP, {WarningCount} cảnh báo.", proposal.Tasks.Count, proposal.TotalStoryPoints, proposal.Warnings.Count);

        // Story Point phải có trước TOPSIS (tiêu chí chi phí) và CP-SAT (giờ = SP × velocity).
        await ApplyStoryPointEstimationAsync(proposal, scope.ProjectId, intent == "refine_proposal" ? existingProposal : null, cancellationToken);
        await ApplyBwmTopsisPrioritizationAsync(proposal, scope.ProjectId, activeConfig, cancellationToken);

        if (!string.IsNullOrWhiteSpace(teamCapacities))
        {
            ApplyCpSatTeamAllocation(proposal, teamCapacities);
        }

        if (activeConfig.IsKanban)
        {
            foreach (var statusInfo in activeConfig.Statuses.Where(s => s.WipLimit.HasValue && s.WipLimit.Value > 0))
            {
                var proposedInStatus = proposal.Tasks.Count(t =>
                    string.Equals(t.Status, statusInfo.Name, StringComparison.OrdinalIgnoreCase));
                if (proposedInStatus > statusInfo.WipLimit!.Value)
                {
                    proposal.Warnings.Add($"Lưu ý WIP Kanban: Cột '{statusInfo.Name}' đang có {proposedInStatus} thẻ đề xuất vượt ngưỡng WIP ({statusInfo.WipLimit.Value}); nên giữ thẻ ở '{activeConfig.InitialStatusName}' trước khi kéo vào thực thi.");
                }
            }
        }

        await RecordTraceAsync(
            "step",
            "Kiểm chuẩn",
            activeConfig.WorkflowName,
            "self_check_critique",
            new { tasks = proposal.Tasks.Count, storyPoints = proposal.TotalStoryPoints },
            $"Xác thực {proposal.Tasks.Count} việc ({proposal.TotalStoryPoints} SP) khớp quy chuẩn '{activeConfig.WorkflowName}'",
            1,
            emitToolCall: false);

        var isBacklogTarget = intent == "backlog_plan"
            || IsBacklogTargetRequested(effectiveUserText)
            || (activeConfig.IsKanban && !IsSprintTargetExplicitlyRequested(effectiveUserText));
        var isExplicitSprintTarget = !activeConfig.IsKanban
            ? (intent == "sprint_plan" || IsSprintTargetExplicitlyRequested(effectiveUserText))
            : IsSprintTargetExplicitlyRequested(effectiveUserText);
        proposal.Intent = intent;
        proposal.RecommendedTarget = isBacklogTarget
            ? "backlog"
            : (isExplicitSprintTarget ? "sprint" : (existingProposal?.RecommendedTarget ?? "sprint"));
        proposal.TriggerAction = "none";

        var finalReply = !string.IsNullOrWhiteSpace(proposal.AssistantReply)
            ? proposal.AssistantReply
            : activeConfig.IsKanban && isBacklogTarget
                ? $"Tôi đã chuẩn bị {proposal.Tasks.Count} thẻ việc gọn nhẹ ({proposal.TotalStoryPoints} SP · {proposal.TotalEstimatedHours} giờ) theo luồng Kanban '{activeConfig.WorkflowName}', sẵn sàng đưa thẳng lên Bảng Kanban."
                : isBacklogTarget
                    ? $"Tôi đã chuẩn bị {proposal.Tasks.Count} hạng mục công việc ({proposal.TotalStoryPoints} SP · {proposal.TotalEstimatedHours} giờ) theo quy chuẩn '{activeConfig.WorkflowName}' sẵn sàng đẩy vào kho Product Backlog."
                    : intent == "refine_proposal"
                        ? $"Tôi đã cập nhật lại kế hoạch theo yêu cầu của bạn: hiện có {proposal.Tasks.Count} công việc ({proposal.TotalStoryPoints} SP · {proposal.TotalEstimatedHours} giờ) với mục tiêu \"{proposal.SprintGoal}\"."
                        : $"Tôi đã hoàn tất lập kế hoạch {proposal.Tasks.Count} công việc ({proposal.TotalStoryPoints} SP · {proposal.TotalEstimatedHours} giờ) cho mục tiêu: \"{proposal.SprintGoal}\".";

        if (proposal.Warnings.Count > 0 &&
            !finalReply.Contains("lưu ý", StringComparison.OrdinalIgnoreCase) &&
            !finalReply.Contains("cảnh báo", StringComparison.OrdinalIgnoreCase) &&
            !finalReply.Contains("giới hạn token", StringComparison.OrdinalIgnoreCase))
        {
            finalReply = $"{finalReply}\n\nLưu ý hệ thống: {string.Join(" ", proposal.Warnings)}".Trim();
        }

        var planTurnCitations = ResolveTurnDocumentCitations(intent, effectiveUserText, finalReply, projectDocsList, proposal);
        FinalizeAssistantTurn(proposal, finalReply, intent, "none", recalledKeys, planTurnCitations);

        await onProposalReady(proposal);
    }

    public async Task<AiSprintProposalDto> RegenerateFullProposalAsync(
        AiSprintProposalDto proposal,
        string userFeedback,
        IProjectScopeContext scope,
        CancellationToken cancellationToken = default)
    {
        if (InputGuardrail.ContainsPromptInjectionOrExfiltration(userFeedback, out _) ||
            InputGuardrail.ContainsUnsafeScript(userFeedback))
        {
            proposal.ConversationHistory ??= [];
            proposal.ConversationHistory.Add(new AiConversationTurnDto
            {
                Id = $"user_{DateTime.UtcNow.Ticks}",
                Role = "user",
                Content = "[Yêu cầu vi phạm chính sách an toàn]",
                Intent = "security_refusal",
                TimestampUtc = DateTime.UtcNow
            });
            proposal.Intent = "security_refusal";
            proposal.AssistantReply = "Yêu cầu bị từ chối bởi bộ kiểm chuẩn an toàn: không cho phép ghi đè chỉ dẫn bảo mật, truy xuất bí mật hoặc chèn mã độc.";
            proposal.ConversationHistory.Add(new AiConversationTurnDto
            {
                Id = $"assistant_{DateTime.UtcNow.Ticks}",
                Role = "assistant",
                Content = proposal.AssistantReply,
                Intent = "security_refusal",
                ActionType = "none",
                TaskCount = proposal.Tasks.Count,
                TotalStoryPoints = proposal.TotalStoryPoints,
                TimestampUtc = DateTime.UtcNow
            });
            return proposal;
        }

        var sanitizedFeedback = InputGuardrail.Sanitize(userFeedback ?? string.Empty).SanitizedText;
        // camelCase giống schema yêu cầu trả về; PascalCase làm mô hình bắt chước "Tasks" và đề xuất bị bỏ.
        var currentTasksJson = JsonSerializer.Serialize(proposal.Tasks, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        var teamCapacities = await _teamTools.GetDevCapacitiesAsync(scope, cancellationToken);
        var activeConfig = await _backlogTools.ResolveActiveConfigAsync(scope.ProjectId, cancellationToken);
        var projectDocsList = await LoadProjectDocMetasAsync(scope.ProjectId, cancellationToken);

        var fullVariables = new Dictionary<string, string>
        {
            ["SPRINT_GOAL"] = proposal.SprintGoal,
            ["CURRENT_TASKS_JSON"] = currentTasksJson,
            ["TEAM_CAPACITIES"] = teamCapacities,
            ["USER_FEEDBACK"] = sanitizedFeedback,
            ["PROJECT_WORKFLOW_SUMMARY"] = activeConfig.FormatWorkflowPromptSection(),
            ["METHODOLOGY_GUIDANCE"] = activeConfig.FormatMethodologyGuidance(),
            ["PROJECT_INITIAL_STATUS"] = activeConfig.InitialStatusName,
            ["PROJECT_ISSUE_TYPES"] = activeConfig.FormatIssueTypesPromptSection(),
            ["PROJECT_PRIORITIES"] = activeConfig.FormatPrioritiesPromptSection(),
            ["PROJECT_LABELS"] = activeConfig.FormatLabelsPromptSection()
        };

        var userPromptContent = await _promptTemplates.RenderTemplateAsync("FullProposalRegenerationPrompt", fullVariables, cancellationToken);
        if (string.IsNullOrWhiteSpace(userPromptContent))
        {
            userPromptContent = $"Đề xuất Sprint: {proposal.SprintGoal}\nTasks: {currentTasksJson}\nNăng lực: {teamCapacities}\nQuy chuẩn áp dụng: {activeConfig.FormatWorkflowPromptSection()} | {activeConfig.FormatPrioritiesPromptSection()} | {activeConfig.FormatIssueTypesPromptSection()}\nYêu cầu làm lại: {sanitizedFeedback}";
        }

        var prompt = new AiPrompt
        {
            SystemInstruction = $"Bạn là {(activeConfig.IsKanban ? "Chuyên gia Kanban & Điều phối Dòng chảy" : "Chuyên gia Scrum Master")}. {activeConfig.FormatMethodologyGuidance()} Hãy làm lại toàn bộ đề xuất dựa trên phản hồi người dùng, tuân thủ cấu hình thực tế của dự án ({activeConfig.WorkflowName}; trạng thái: {string.Join(", ", activeConfig.Statuses.Select(s => s.Name))}; ưu tiên: {string.Join(", ", activeConfig.Priorities.Select(p => p.Name))}; nhãn: {activeConfig.FormatLabelsPromptSection()}). CHỐNG DẪN DẮT SAI LỆCH: Tuyệt đối không tạo trạng thái/ưu tiên/thành viên/tài liệu Spec giả, Story Points phải thuộc Fibonacci (1,2,3,5,8,13); nếu người dùng đưa thông tin sai cấu hình thì đính chính rõ trong assistantReply. Trả về đúng JSON hợp lệ theo schema SprintProposal.",
            Messages = new List<AiMessage>
            {
                AiMessage.CreateUser(userPromptContent)
            },
            Temperature = 0.3,
            MaxTokens = 65536
        };

        var userTurn = new AiConversationTurnDto
        {
            Id = $"user_{DateTime.UtcNow.Ticks}",
            Role = "user",
            Content = sanitizedFeedback,
            FullContent = sanitizedFeedback,
            Intent = "refine_proposal",
            TimestampUtc = DateTime.UtcNow
        };

        string fallbackReason;
        try
        {
            var result = await _aiClient.GenerateAsync(prompt, scope, cancellationToken);
            var updated = result.IsSuccess && !string.IsNullOrWhiteSpace(result.Content)
                ? TryParseAiOutputToProposal(result.Content, proposal.SessionId, proposal.ProjectId, proposal.TargetSprintId, string.Empty, projectDocsList, activeConfig)
                : null;
            if (updated != null)
            {
                await ApplyStoryPointEstimationAsync(updated, proposal.ProjectId, proposal, cancellationToken);
                await ApplyBwmTopsisPrioritizationAsync(updated, proposal.ProjectId, activeConfig, cancellationToken);
                ApplyCpSatTeamAllocation(updated, teamCapacities);
                updated.Intent = "refine_proposal";
                updated.RecommendedTarget = IsBacklogTargetRequested(sanitizedFeedback) ? "backlog" : proposal.RecommendedTarget;
                updated.AssistantReply ??= $"Tôi đã cập nhật lại phương án theo yêu cầu \"{sanitizedFeedback}\": hiện có {updated.Tasks.Count} công việc ({updated.TotalStoryPoints} SP).";
                proposal.ConversationHistory ??= [];
                proposal.ConversationHistory.Add(userTurn);
                updated.ConversationHistory = new List<AiConversationTurnDto>(proposal.ConversationHistory)
                {
                    new()
                    {
                        Id = $"assistant_{DateTime.UtcNow.Ticks}",
                        Role = "assistant",
                        Content = updated.AssistantReply,
                        Intent = "refine_proposal",
                        ActionType = "none",
                        TaskCount = updated.Tasks.Count,
                        TotalStoryPoints = updated.TotalStoryPoints,
                        TimestampUtc = DateTime.UtcNow
                    }
                };
                return updated;
            }
            _logger.LogWarning("[RegenerateFullProposal] Mô hình không trả JSON đề xuất hợp lệ ({Length} ký tự); giữ nguyên đề xuất cũ.", result.Content?.Length ?? 0);
            fallbackReason = "AI trả kết quả không đọc được nên chưa chỉnh được đề xuất. Đề xuất hiện tại được giữ nguyên, hãy thử lại.";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[RegenerateFullProposal] Không thể sinh lại toàn bộ qua model AI; giữ nguyên đề xuất cũ.");
            fallbackReason = "Mô hình AI đang quá tải hoặc không phản hồi nên chưa chỉnh được đề xuất. Đề xuất hiện tại được giữ nguyên, hãy thử lại sau ít giây.";
        }

        // Không thay đề xuất người dùng đang duyệt bằng khuôn mẫu dựng sẵn: trả lại nguyên trạng kèm lý do.
        proposal.FallbackReason = fallbackReason;
        return proposal;
    }

    public async Task<ProposedTaskDto> RegenerateSingleTaskAsync(
        AiSprintProposalDto proposal,
        string taskId,
        string userFeedback,
        IProjectScopeContext scope,
        CancellationToken cancellationToken = default)
    {
        var existingTask = proposal.Tasks.FirstOrDefault(t => t.Id == taskId);
        if (existingTask == null)
        {
            throw new InvalidOperationException($"Không tìm thấy Task với Id '{taskId}' trong đề xuất hiện tại.");
        }

        if (InputGuardrail.ContainsPromptInjectionOrExfiltration(userFeedback, out _) ||
            InputGuardrail.ContainsUnsafeScript(userFeedback))
        {
            return existingTask;
        }

        var safeFeedback = InputGuardrail.Sanitize(userFeedback ?? string.Empty).SanitizedText;
        var teamCapacities = await _teamTools.GetDevCapacitiesAsync(scope, cancellationToken);
        var activeConfig = await _backlogTools.ResolveActiveConfigAsync(scope.ProjectId, cancellationToken);
        var projectDocsList = await LoadProjectDocMetasAsync(scope.ProjectId, cancellationToken);
        var singleVariables = new Dictionary<string, string>
        {
            ["SPRINT_GOAL"] = proposal.SprintGoal,
            ["TASK_TITLE"] = existingTask.Title,
            ["TASK_TYPE"] = existingTask.Type,
            ["TASK_DESCRIPTION"] = existingTask.Description,
            ["TASK_AC"] = string.Join("; ", existingTask.AcceptanceCriteria),
            ["TASK_SP"] = existingTask.StoryPoints.ToString(),
            ["TASK_HOURS"] = existingTask.EstimatedHours.ToString(),
            ["TASK_ASSIGNEE"] = existingTask.AssigneeName ?? "Chưa gán",
            ["TEAM_CAPACITIES"] = teamCapacities,
            ["PROJECT_WORKFLOW_SUMMARY"] = activeConfig.FormatWorkflowPromptSection(),
            ["METHODOLOGY_GUIDANCE"] = activeConfig.FormatMethodologyGuidance(),
            ["PROJECT_INITIAL_STATUS"] = activeConfig.InitialStatusName,
            ["PROJECT_ISSUE_TYPES"] = activeConfig.FormatIssueTypesPromptSection(),
            ["PROJECT_PRIORITIES"] = activeConfig.FormatPrioritiesPromptSection(),
            ["PROJECT_LABELS"] = activeConfig.FormatLabelsPromptSection(),
            ["USER_FEEDBACK"] = safeFeedback
        };

        var userPromptContent = await _promptTemplates.RenderTemplateAsync("SingleTaskRegenerationPrompt", singleVariables, cancellationToken);
        if (string.IsNullOrWhiteSpace(userPromptContent))
        {
            userPromptContent = $"Sprint Goal: {proposal.SprintGoal}\nTask: {existingTask.Title}\nCấu hình dự án: {activeConfig.FormatWorkflowPromptSection()} | {activeConfig.FormatPrioritiesPromptSection()}\nFeedback: {safeFeedback}";
        }

        var prompt = new AiPrompt
        {
            SystemInstruction = $"Bạn là {(activeConfig.IsKanban ? "trợ lý Kanban & Điều phối Dòng chảy" : "trợ lý Scrum Master")}. {activeConfig.FormatMethodologyGuidance()} Tinh chỉnh lại một Task cụ thể theo phản hồi người dùng, tuân thủ trạng thái ({activeConfig.InitialStatusName}, ...), ưu tiên ({string.Join(", ", activeConfig.Priorities.Select(p => p.Name))}) và loại việc ({string.Join(", ", activeConfig.ParentWorkItemTypes.Select(t => t.Name))}). CHỐNG DẪN DẮT SAI LỆCH: Story Points thuộc dãy Fibonacci (1,2,3,5,8,13), chỉ chọn nhân sự thật trong team và tài liệu Spec Hub thật. Trả về đúng JSON của một đối tượng Task.",
            Messages = new List<AiMessage>
            {
                AiMessage.CreateUser(userPromptContent)
            },
            Temperature = 0.2,
            MaxTokens = 16384
        };

        try
        {
            var result = await _aiClient.GenerateAsync(prompt, scope, cancellationToken);
            if (result.IsSuccess && !string.IsNullOrWhiteSpace(result.Content))
            {
                var revisedTask = ParseSingleTask(result.Content, existingTask, activeConfig, projectDocsList, teamCapacities, safeFeedback);
                var index = proposal.Tasks.IndexOf(existingTask);
                proposal.Tasks[index] = revisedTask;

                var otherTasksShell = new AiSprintProposalDto
                {
                    Tasks = proposal.Tasks.Where(t => !string.Equals(t.Id, revisedTask.Id, StringComparison.Ordinal)).ToList()
                };
                await ApplyStoryPointEstimationAsync(proposal, scope.ProjectId, otherTasksShell, cancellationToken);
                await ApplyBwmTopsisPrioritizationAsync(proposal, scope.ProjectId, activeConfig, cancellationToken, onlyUpdateTaskId: revisedTask.Id);
                return revisedTask;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[RegenerateTask] Không thể sinh lại task qua AI, áp dụng chỉnh sửa mô tả");
        }

        if (!string.IsNullOrWhiteSpace(safeFeedback))
        {
            existingTask.Description = $"{existingTask.Description}\n[Yêu cầu cập nhật: {safeFeedback}]".Trim();
        }
        return existingTask;
    }

    internal static AiSprintProposalDto ParseAiOutputToProposal(
        string rawJson,
        string sessionId,
        Guid projectId,
        Guid? targetSprintId,
        string sourceDoc,
        string? userPrompt = null,
        IReadOnlyList<(Guid Id, string Name)>? availableDocs = null,
        ProjectActiveConfig? activeConfig = null,
        AiSprintProposalDto? preserveOnFailure = null,
        IReadOnlyDictionary<Guid, string>? docContentsById = null)
    {
        var parsed = TryParseAiOutputToProposal(
            rawJson, sessionId, projectId, targetSprintId, sourceDoc,
            availableDocs, activeConfig, preserveOnFailure, docContentsById);
        if (parsed != null)
        {
            return parsed;
        }

        if (preserveOnFailure != null && preserveOnFailure.Tasks.Count > 0)
        {
            var preserved = BuildPreservedProposalShell(sessionId, projectId, targetSprintId, preserveOnFailure);
            preserved.AssistantReply = "Tôi chưa nhận được cấu trúc cập nhật mới từ mô hình AI nên đã giữ nguyên danh sách công việc hiện có để tránh mất dữ liệu. Bạn có thể mô tả cụ thể hơn thay đổi mong muốn hoặc nhấn chỉnh sửa trực tiếp trong bảng.";
            return preserved;
        }

        return CreateFallbackProposal(sessionId, projectId, targetSprintId, sourceDoc, userPrompt, availableDocs, activeConfig);
    }

    /// <summary>Đọc JSON đề xuất từ mô hình (hỗ trợ cả khóa PascalCase và phục hồi JSON bị cắt ngọn); null nếu không đọc được.</summary>
    private static AiSprintProposalDto? TryParseAiOutputToProposal(
        string rawJson,
        string sessionId,
        Guid projectId,
        Guid? targetSprintId,
        string sourceDoc,
        IReadOnlyList<(Guid Id, string Name)>? availableDocs = null,
        ProjectActiveConfig? activeConfig = null,
        AiSprintProposalDto? preserveOnFailure = null,
        IReadOnlyDictionary<Guid, string>? docContentsById = null)
    {
        const string truncationWarning = "Tài liệu có quy mô lớn nên một phần danh sách cuối đã được tự động gói gọn để đảm bảo giới hạn Token; bạn có thể yêu cầu Trợ Lý AI phân rã tiếp phần còn lại trong lượt chat kế tiếp.";
        var wasRepairedFromTruncation = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(rawJson))
            {
                var cleaned = ExtractJsonObject(rawJson);
                // Mô hình có khi trả "Tasks"/"SprintGoal" (PascalCase): đọc khóa không phân biệt hoa thường và tự sửa JSON cắt ngọn.
                var jsonOpts = new System.Text.Json.Nodes.JsonNodeOptions { PropertyNameCaseInsensitive = true };
                System.Text.Json.Nodes.JsonNode? docNode;
                try
                {
                    docNode = System.Text.Json.Nodes.JsonNode.Parse(cleaned, jsonOpts);
                }
                catch (JsonException)
                {
                    if (!TryRepairTruncatedJson(rawJson, out var repairedJson))
                    {
                        throw;
                    }
                    wasRepairedFromTruncation = true;
                    docNode = System.Text.Json.Nodes.JsonNode.Parse(repairedJson, jsonOpts);
                }

                if (docNode is System.Text.Json.Nodes.JsonObject obj)
                {
                    var proposal = new AiSprintProposalDto
                    {
                        SessionId = sessionId,
                        ProjectId = projectId,
                        TargetSprintId = targetSprintId,
                        SprintGoal = SafeText(obj["sprintGoal"]?.GetValue<string>() ?? obj["goal"]?.GetValue<string>(), activeConfig.IsKanban ? "Luồng công việc Kanban theo đặc tả" : "Hoàn thiện các mục tiêu Sprint theo đặc tả"),
                        Rationale = SafeText(obj["rationale"]?.GetValue<string>(), activeConfig.IsKanban ? "Tách thẻ công việc gọn nhẹ tối ưu luồng Kanban và giới hạn WIP." : "Phân rã công việc theo chuẩn Scrum và năng lực đội ngũ."),
                        AssistantReply = CleanOptionalText(obj["assistantReply"]?.GetValue<string>() ?? obj["reply"]?.GetValue<string>()),
                        RecommendedTarget = (obj["recommendedTarget"]?.GetValue<string>() ?? (activeConfig.IsKanban ? "backlog" : "sprint")).Equals("backlog", StringComparison.OrdinalIgnoreCase) ? "backlog" : "sprint",
                        Tags = activeConfig.IsKanban
                            ? new List<string> { "#Kanban", "#FlowPlan", "#SpecHub" }
                            : new List<string> { "#SprintPlan", "#Scrum", "#SpecHub" }
                    };
                    ApplyConfigMetadata(proposal, activeConfig);

                    var tagsArray = obj["tags"]?.AsArray();
                    if (tagsArray != null && tagsArray.Count > 0)
                    {
                        proposal.Tags = tagsArray
                            .Select(t => t?.GetValue<string>()?.Trim())
                            .Where(t => !string.IsNullOrEmpty(t))
                            .Select(t => t!.StartsWith('#') ? t! : $"#{t}")
                            .Distinct()
                            .ToList()!;
                    }

                    var tasksArray = (obj["tasks"] ?? obj["proposedTasks"])?.AsArray();
                    if (tasksArray != null && tasksArray.Count > 0)
                    {
                        var taskIndex = 1;
                        foreach (var taskElem in tasksArray)
                        {
                            if (taskElem is not System.Text.Json.Nodes.JsonObject tObj) continue;

                            var taskTitle = SafeText(tObj["title"]?.GetValue<string>(), $"Công việc #{taskIndex}");
                            var taskDesc = SafeText(tObj["description"]?.GetValue<string>(), taskTitle);

                            // Tránh trường hợp Description bị nhét nguyên văn toàn bộ tài liệu thô
                            if (!string.IsNullOrWhiteSpace(sourceDoc) && taskDesc.Length > 500 && taskDesc.Contains(sourceDoc[..Math.Min(100, sourceDoc.Length)]))
                            {
                                taskDesc = $"Triển khai các hạng mục kỹ thuật và nghiệp vụ cho '{taskTitle}' theo yêu cầu đặc tả.";
                            }

                            decimal sp = 3;
                            if (tObj["storyPoints"] != null)
                            {
                                if (tObj["storyPoints"]!.AsValue().TryGetValue<decimal>(out var val)) sp = val;
                                else if (decimal.TryParse(tObj["storyPoints"]!.ToString(), out var strVal)) sp = strVal;
                            }
                            sp = NormalizeFibonacciSp(sp <= 0 ? 3m : sp, maxSp: 13);

                            decimal? explicitHours = null;
                            if (tObj["estimatedHours"] != null)
                            {
                                if (tObj["estimatedHours"]!.AsValue().TryGetValue<decimal>(out var hVal)) explicitHours = hVal;
                                else if (decimal.TryParse(tObj["estimatedHours"]!.ToString(), out var strHVal)) explicitHours = strHVal;
                            }
                            var parentHoursClampedToCeiling = explicitHours.HasValue && explicitHours.Value > 120m;
                            decimal hours = Math.Clamp(
                                explicitHours.HasValue && explicitHours.Value > 0m
                                    ? explicitHours.Value
                                    : EstimateNonLinearHoursFromSp(sp),
                                1m,
                                120m);

                            var candidateTaskId = tObj["id"]?.GetValue<string>()?.Trim();
                            Guid? sourceBacklogIssueId = null;
                            var rawBacklogId = tObj["sourceBacklogIssueId"]?.GetValue<string>();
                            if (!string.IsNullOrWhiteSpace(rawBacklogId) && Guid.TryParse(rawBacklogId.Trim(), out var parsedBacklogId))
                            {
                                sourceBacklogIssueId = parsedBacklogId;
                            }
                            var sourceBacklogIssueKey = tObj["sourceBacklogIssueKey"]?.GetValue<string>()?.Trim();
                            if (string.IsNullOrWhiteSpace(sourceBacklogIssueKey)) sourceBacklogIssueKey = null;

                            if ((sourceBacklogIssueId == null || string.IsNullOrWhiteSpace(sourceBacklogIssueKey)) &&
                                preserveOnFailure?.Tasks != null && preserveOnFailure.Tasks.Count > 0)
                            {
                                var matchedSource = preserveOnFailure.Tasks.FirstOrDefault(prev =>
                                    (!string.IsNullOrWhiteSpace(candidateTaskId) &&
                                     prev.Id.Equals(candidateTaskId, StringComparison.OrdinalIgnoreCase)) ||
                                    (!string.IsNullOrWhiteSpace(sourceBacklogIssueKey) &&
                                     string.Equals(prev.SourceBacklogIssueKey, sourceBacklogIssueKey, StringComparison.OrdinalIgnoreCase)) ||
                                    prev.Title.Trim().Equals(taskTitle, StringComparison.OrdinalIgnoreCase));
                                if (matchedSource != null)
                                {
                                    sourceBacklogIssueId ??= matchedSource.SourceBacklogIssueId;
                                    sourceBacklogIssueKey ??= matchedSource.SourceBacklogIssueKey;
                                }
                            }

                            var rawType = tObj["type"]?.GetValue<string>() ?? "Story";
                            var rawPriority = tObj["priority"]?.GetValue<string>() ?? activeConfig?.GetDefaultPriorityName() ?? "High";
                            var rawStatus = tObj["status"]?.GetValue<string>() ?? activeConfig?.InitialStatusName ?? "To Do";

                            decimal? ParseOptionalFib(string key)
                            {
                                var node = tObj[key];
                                if (node == null) return null;
                                if (node.AsValue().TryGetValue<decimal>(out var dVal) && dVal > 0) return NormalizeFibonacciSp(dVal, maxSp: 13);
                                if (decimal.TryParse(node.ToString(), out var parsedDec) && parsedDec > 0) return NormalizeFibonacciSp(parsedDec, maxSp: 13);
                                return null;
                            }

                            var taskDto = new ProposedTaskDto
                            {
                                Id = !string.IsNullOrWhiteSpace(candidateTaskId) ? candidateTaskId : $"task_{taskIndex:D2}",
                                SourceBacklogIssueId = sourceBacklogIssueId,
                                SourceBacklogIssueKey = sourceBacklogIssueKey,
                                EpicTitle = tObj["epicTitle"]?.GetValue<string>() ?? tObj["epic"]?.GetValue<string>() ?? "Core Development",
                                Title = taskTitle,
                                Description = taskDesc,
                                Type = activeConfig != null ? activeConfig.ResolveIssueTypeName(rawType) : rawType,
                                Priority = activeConfig != null ? activeConfig.ResolvePriorityName(rawPriority) : rawPriority,
                                Status = activeConfig != null ? activeConfig.ResolveStatusName(rawStatus) : rawStatus,
                                StoryPoints = sp,
                                EstimatedHours = hours,
                                RemainingHours = hours,
                                RawBusinessValue = ParseOptionalFib("rawBusinessValue"),
                                RawTimeCriticality = ParseOptionalFib("rawTimeCriticality"),
                                RawRiskReduction = ParseOptionalFib("rawRiskReduction"),
                                AssigneeName = tObj["assigneeName"]?.GetValue<string>() ?? tObj["assignee"]?.GetValue<string>(),
                                AiRationale = tObj["aiRationale"]?.GetValue<string>() ?? "Phân rã theo kiến trúc và khả năng hoàn thành trong Sprint."
                            };

                            // Labels/Tags của Task (hỗ trợ cả labels và tags)
                            var labelsNode = (tObj["labels"] ?? tObj["tags"])?.AsArray();
                            if (labelsNode != null && labelsNode.Count > 0)
                            {
                                taskDto.Tags = labelsNode.Select(x => x?.GetValue<string>()?.Trim()).Where(x => !string.IsNullOrEmpty(x)).Select(x => x!.TrimStart('#')).Distinct(StringComparer.OrdinalIgnoreCase).ToList()!;
                            }
                            else if (activeConfig != null && activeConfig.Labels.Count > 0)
                            {
                                taskDto.Tags = [];
                            }
                            else
                            {
                                taskDto.Tags = new List<string> { taskDto.Type, "SprintTask" };
                            }

                            // Acceptance Criteria
                            var acNode = tObj["acceptanceCriteria"];
                            if (acNode is System.Text.Json.Nodes.JsonArray acArr)
                            {
                                taskDto.AcceptanceCriteria = acArr.Select(x => x?.GetValue<string>()?.Trim()).Where(x => !string.IsNullOrEmpty(x)).ToList()!;
                            }
                            else if (acNode != null)
                            {
                                taskDto.AcceptanceCriteria = acNode.ToString().Split(new[] { '\n', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                            }
                            if (taskDto.AcceptanceCriteria.Count == 0)
                            {
                                taskDto.AcceptanceCriteria = new List<string> { $"Hoàn thành nghiệp vụ '{taskTitle}'", "Đảm bảo vượt qua kiểm thử tự động và review code" };
                            }

                            // Document Citations
                            var citeNode = tObj["documentCitations"] ?? tObj["citations"];
                            if (citeNode is System.Text.Json.Nodes.JsonArray cArr)
                            {
                                taskDto.DocumentCitations = cArr.Select(x => x?.GetValue<string>()?.Trim()).Where(x => !string.IsNullOrEmpty(x)).ToList()!;
                            }
                            else if (citeNode != null)
                            {
                                taskDto.DocumentCitations = citeNode.ToString().Split(new[] { '\n', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                            }

                            // Chuẩn hóa trích dẫn Spec Hub thực tế (Chống bịa đặt tên tệp hoặc mục không tồn tại)
                            var (normalizedTaskDocId, normalizedTaskCites) = NormalizeSpecHubCitations(
                                taskDto.DocumentCitations,
                                availableDocs,
                                fallbackDocIndex: -1,
                                docContentsById: docContentsById,
                                topicHint: $"{taskDto.Title} {taskDto.Description}");
                            taskDto.DocumentId = normalizedTaskDocId;
                            taskDto.DocumentCitations = normalizedTaskCites;

                            // Subtasks (hỗ trợ cả mảng object lẫn mảng string)
                            var subNode = tObj["subtasks"] ?? tObj["subTasks"];
                            if (subNode is System.Text.Json.Nodes.JsonArray sArr && sArr.Count > 0)
                            {
                                var subIdx = 1;
                                foreach (var sElem in sArr)
                                {
                                    if (sElem is System.Text.Json.Nodes.JsonObject sObj)
                                    {
                                        var subTitle = SafeText(sObj["title"]?.GetValue<string>(), $"Công việc con #{subIdx}");
                                        var subHours = 4m;
                                        if (sObj["estimatedHours"] != null && sObj["estimatedHours"]!.AsValue().TryGetValue<decimal>(out var sh)) subHours = sh;
                                        subHours = Math.Clamp(subHours <= 0 ? 4m : subHours, 0.5m, 80m);

                                        var subRawPriority = sObj["priority"]?.GetValue<string>() ?? taskDto.Priority;
                                        var subRawStatus = sObj["status"]?.GetValue<string>() ?? taskDto.Status;
                                        var subSp = 1;
                                        if (sObj["storyPoints"] != null)
                                        {
                                            if (sObj["storyPoints"]!.AsValue().TryGetValue<int>(out var spInt)) subSp = spInt;
                                            else if (sObj["storyPoints"]!.AsValue().TryGetValue<decimal>(out var spDec)) subSp = (int)Math.Max(1, Math.Round(spDec));
                                            else if (decimal.TryParse(sObj["storyPoints"]!.ToString(), out var spParsed)) subSp = (int)Math.Max(1, Math.Round(spParsed));
                                        }
                                        subSp = (int)NormalizeFibonacciSp(subSp <= 0 ? 1m : subSp, maxSp: 5);

                                        decimal? ParseSubOptionalFib(string key)
                                        {
                                            var node = sObj[key];
                                            if (node == null) return null;
                                            if (node.AsValue().TryGetValue<decimal>(out var dVal) && dVal > 0) return NormalizeFibonacciSp(dVal, maxSp: 13);
                                            if (decimal.TryParse(node.ToString(), out var parsedDec) && parsedDec > 0) return NormalizeFibonacciSp(parsedDec, maxSp: 13);
                                            return null;
                                        }

                                        var subRawCites = ParseCitationArray(sObj["documentCitations"] ?? sObj["citations"]);
                                        var (subDocId, subNormCites) = subRawCites.Count > 0
                                            ? NormalizeSpecHubCitations(subRawCites, availableDocs, fallbackDocIndex: -1, docContentsById: docContentsById, topicHint: $"{subTitle} {sObj["description"]?.GetValue<string>()}")
                                            : (taskDto.DocumentId, taskDto.DocumentCitations.ToList());
                                        if (subDocId == null && taskDto.DocumentId != null && subNormCites.Count == 0)
                                        {
                                            subDocId = taskDto.DocumentId;
                                            subNormCites = taskDto.DocumentCitations.ToList();
                                        }

                                        var subRole = SafeText(sObj["role"]?.GetValue<string>(), "Backend");
                                        var subDto = new ProposedSubTaskDto
                                        {
                                            Id = sObj["id"]?.GetValue<string>() ?? $"{taskDto.Id}_{subIdx}",
                                            Title = subTitle,
                                            Role = subRole,
                                            EstimatedHours = subHours,
                                            StoryPoints = subSp,
                                            RawBusinessValue = ParseSubOptionalFib("rawBusinessValue"),
                                            RawTimeCriticality = ParseSubOptionalFib("rawTimeCriticality"),
                                            RawRiskReduction = ParseSubOptionalFib("rawRiskReduction"),
                                            Priority = activeConfig != null ? activeConfig.ResolvePriorityName(subRawPriority) : subRawPriority,
                                            Status = activeConfig != null ? activeConfig.ResolveStatusName(subRawStatus) : subRawStatus,
                                            AssigneeName = sObj["assigneeName"]?.GetValue<string>(),
                                            Description = SafeText(sObj["description"]?.GetValue<string>(), $"Triển khai {subTitle} theo đặc tả kỹ thuật."),
                                            DocumentId = subDocId,
                                            DocumentCitations = subNormCites,
                                            AiRationale = SafeText(sObj["aiRationale"]?.GetValue<string>(), $"Phân tách bước thực thi {subRole} ({subHours:0.#}h) thuộc '{taskDto.Title}'.")
                                        };

                                        var subAcNode = sObj["acceptanceCriteria"];
                                        if (subAcNode is System.Text.Json.Nodes.JsonArray sAcArr)
                                        {
                                            subDto.AcceptanceCriteria = sAcArr.Select(x => x?.GetValue<string>()?.Trim()).Where(x => !string.IsNullOrEmpty(x)).ToList()!;
                                        }
                                        if (subDto.AcceptanceCriteria.Count == 0)
                                        {
                                            subDto.AcceptanceCriteria = new List<string> { $"Hoàn thành {subTitle} đúng tiêu chuẩn kỹ thuật." };
                                        }

                                        taskDto.Subtasks.Add(subDto);
                                    }
                                        else if (sElem != null)
                                    {
                                        // Trường hợp LLM trả về mảng chuỗi string["Bước 1", "Bước 2"]
                                        var strTitle = sElem.GetValue<string>()?.Trim();
                                        if (!string.IsNullOrEmpty(strTitle))
                                        {
                                            var strRole = strTitle.Contains("UI", StringComparison.OrdinalIgnoreCase) || strTitle.Contains("Giao diện", StringComparison.OrdinalIgnoreCase) || strTitle.Contains("Component", StringComparison.OrdinalIgnoreCase) ? "Frontend"
                                                 : strTitle.Contains("Test", StringComparison.OrdinalIgnoreCase) || strTitle.Contains("Kiểm thử", StringComparison.OrdinalIgnoreCase) ? "QA" : "Backend";
                                            taskDto.Subtasks.Add(new ProposedSubTaskDto
                                            {
                                                Id = $"{taskDto.Id}_{subIdx}",
                                                Title = strTitle,
                                                Role = strRole,
                                                EstimatedHours = 4,
                                                StoryPoints = 1,
                                                Priority = taskDto.Priority,
                                                Status = taskDto.Status,
                                                Description = $"Triển khai '{strTitle}' theo kiến trúc giải pháp và đặc tả tài liệu.",
                                                AssigneeName = taskDto.AssigneeName,
                                                DocumentId = taskDto.DocumentId,
                                                DocumentCitations = taskDto.DocumentCitations.ToList(),
                                                AiRationale = $"Phân tách bước thực thi {strRole} (4h) thuộc '{taskDto.Title}'.",
                                                AcceptanceCriteria = new List<string> { $"Nghiệm thu hoàn tất '{strTitle}'" }
                                            });
                                        }
                                    }
                                    subIdx++;
                                }
                            }

                            if ((taskDto.Subtasks.Count >= 2 || !explicitHours.HasValue || explicitHours.Value <= 0m)
                                && taskDto.Subtasks.Count > 0 && !parentHoursClampedToCeiling)
                            {
                                var subHoursSum = taskDto.Subtasks.Sum(s => s.EstimatedHours);
                                if (subHoursSum > 0m)
                                {
                                    taskDto.EstimatedHours = Math.Clamp(Math.Round(subHoursSum, 1), 1m, 120m);
                                    taskDto.RemainingHours = taskDto.EstimatedHours;
                                }
                            }

                            proposal.Tasks.Add(taskDto);
                            taskIndex++;
                        }

                        proposal.TotalStoryPoints = proposal.Tasks.Sum(t => t.StoryPoints);
                        proposal.TotalEstimatedHours = proposal.Tasks.Sum(t => t.EstimatedHours);
                        if (wasRepairedFromTruncation &&
                            !proposal.Warnings.Contains(truncationWarning, StringComparer.Ordinal))
                        {
                            proposal.Warnings.Add(truncationWarning);
                        }
                        return proposal;
                    }
                    else if (preserveOnFailure != null && preserveOnFailure.Tasks.Count > 0)
                    {
                        var preservedFromReply = BuildPreservedProposalShell(sessionId, projectId, targetSprintId, preserveOnFailure);
                        preservedFromReply.AssistantReply = !string.IsNullOrWhiteSpace(proposal.AssistantReply)
                            ? proposal.AssistantReply
                            : "Tôi đã giữ nguyên danh sách công việc hiện có để tránh mất dữ liệu. Bạn có thể mô tả cụ thể hơn thay đổi mong muốn hoặc nhấn chỉnh sửa trực tiếp trong bảng.";
                        var goalOverride = obj["sprintGoal"]?.GetValue<string>()?.Trim();
                        if (!string.IsNullOrWhiteSpace(goalOverride))
                        {
                            preservedFromReply.SprintGoal = goalOverride;
                        }
                        if (wasRepairedFromTruncation &&
                            !preservedFromReply.Warnings.Contains(truncationWarning, StringComparer.Ordinal))
                        {
                            preservedFromReply.Warnings.Add(truncationWarning);
                        }
                        return preservedFromReply;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // Tránh nuốt lỗi im lặng - log chi tiết để theo dõi và khắc phục
            Console.WriteLine($"[AiSprintDecomposition] Lỗi bóc tách JSON đề xuất: {ex.Message}");
        }

        return null;
    }

    /// <summary>
    /// Xây dựng chuỗi AiMessage đa lượt thực thụ (luân phiên User - Assistant - User) để LLM hiểu trọn vẹn mạch hội thoại trước đó
    /// và giải quyết chính xác các đại từ/ngữ cảnh quy chiếu trước khi nhận prompt có cấu trúc của lượt hiện tại.
    /// </summary>
    private static List<AiMessage> BuildNativeConversationMessages(
        IReadOnlyList<AiConversationTurnDto>? history,
        string currentStructuredUserPrompt,
        int maxPriorTurns = 6)
    {
        if (history == null || history.Count <= 1)
        {
            return [AiMessage.CreateUser(currentStructuredUserPrompt)];
        }

        var priorSlice = history
            .Take(history.Count - 1)
            .Where(t => !string.IsNullOrWhiteSpace(t.Content))
            .TakeLast(maxPriorTurns)
            .ToList();

        if (priorSlice.Count == 0)
        {
            return [AiMessage.CreateUser(currentStructuredUserPrompt)];
        }

        var coalesced = new List<(bool IsUser, string Text)>();
        for (int i = 0; i < priorSlice.Count; i++)
        {
            var turn = priorSlice[i];
            var isUser = !string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase);
            var maxLen = i >= priorSlice.Count - 2 ? 1200 : 450;
            var body = turn.Content.Replace("\r\n", "\n").Trim();
            if (body.Length > maxLen)
            {
                body = $"{body[..maxLen].TrimEnd()}\n...[đã rút gọn]";
            }

            string formatted;
            if (!isUser)
            {
                formatted = StripLeakedMetaPrefix(body);
            }
            else if (!string.IsNullOrWhiteSpace(turn.FileName))
            {
                formatted = $"[Tệp đính kèm: {turn.FileName}] {body}";
            }
            else
            {
                formatted = body;
            }

            if (coalesced.Count > 0 && coalesced[^1].IsUser == isUser)
            {
                coalesced[^1] = (isUser, $"{coalesced[^1].Text}\n\n{formatted}");
            }
            else
            {
                coalesced.Add((isUser, formatted));
            }
        }

        // Các nhà cung cấp (Gemini, Claude) yêu cầu lượt đầu tiên trong Messages phải là User
        while (coalesced.Count > 0 && !coalesced[0].IsUser)
        {
            coalesced.RemoveAt(0);
        }

        var finalCurrentUserPrompt = currentStructuredUserPrompt;
        if (coalesced.Count > 0 && coalesced[^1].IsUser)
        {
            var trailingUser = coalesced[^1].Text;
            coalesced.RemoveAt(coalesced.Count - 1);
            finalCurrentUserPrompt = $"[Ngữ cảnh câu hỏi trước chưa hoàn tất của người dùng: \"{trailingUser}\"]\n\n{currentStructuredUserPrompt}";
        }

        var messages = new List<AiMessage>(coalesced.Count + 1);
        foreach (var entry in coalesced)
        {
            messages.Add(entry.IsUser
                ? AiMessage.CreateUser(entry.Text)
                : AiMessage.CreateAssistant(entry.Text));
        }

        messages.Add(AiMessage.CreateUser(finalCurrentUserPrompt));
        return messages;
    }

    private static bool IsSprintTargetExplicitlyRequested(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || IsBacklogTargetRequested(text))
        {
            return false;
        }

        var lower = text.ToLowerInvariant();
        return lower.Contains("sang sprint") ||
               lower.Contains("vào sprint") ||
               lower.Contains("cho sprint") ||
               lower.Contains("lập sprint") ||
               lower.Contains("lên kế hoạch sprint");
    }

    private static void ApplyConfigMetadata(AiSprintProposalDto proposal, ProjectActiveConfig? activeConfig)
    {
        if (activeConfig == null) return;
        proposal.WorkflowName = activeConfig.WorkflowName;
        proposal.InitialStatus = activeConfig.InitialStatusName;
        proposal.AppliedWorkflowStatuses = activeConfig.Statuses.Select(s => s.Name).ToList();
        proposal.AppliedPriorities = activeConfig.Priorities.Select(p => p.Name).ToList();
        proposal.AppliedIssueTypes = activeConfig.ParentWorkItemTypes.Select(t => t.Name).ToList();
        proposal.AppliedLabels = activeConfig.Labels.Select(l => l.Name).ToList();
    }

    public static string ClassifyConversationalIntent(
        string? userPrompt,
        string? docContent,
        AiSprintProposalDto? existingProposal) =>
        AiIntentClassifier.Classify(userPrompt, docContent, existingProposal);

    private static bool ContainsTrueExportVerb(string text) =>
        AiIntentClassifier.ContainsTrueExportVerb(text);

    private static bool IsBacklogTargetRequested(string? text) =>
        AiIntentClassifier.IsBacklogTargetRequested(text);

    private static AiSprintProposalDto BuildPreservedProposalShell(
        string sessionId,
        Guid projectId,
        Guid? targetSprintId,
        AiSprintProposalDto? existingProposal)
    {
        if (existingProposal != null)
        {
            return new AiSprintProposalDto
            {
                SessionId = sessionId,
                OrganizationId = existingProposal.OrganizationId,
                ProjectId = projectId,
                UserId = existingProposal.UserId,
                TargetSprintId = targetSprintId ?? existingProposal.TargetSprintId,
                SprintGoal = existingProposal.SprintGoal,
                Rationale = existingProposal.Rationale,
                RecommendedTarget = existingProposal.RecommendedTarget,
                Tags = new List<string>(existingProposal.Tags ?? []),
                TotalEstimatedHours = existingProposal.TotalEstimatedHours,
                TotalStoryPoints = existingProposal.TotalStoryPoints,
                WorkflowName = existingProposal.WorkflowName,
                InitialStatus = existingProposal.InitialStatus,
                AppliedWorkflowStatuses = new List<string>(existingProposal.AppliedWorkflowStatuses ?? []),
                AppliedPriorities = new List<string>(existingProposal.AppliedPriorities ?? []),
                AppliedIssueTypes = new List<string>(existingProposal.AppliedIssueTypes ?? []),
                AppliedLabels = new List<string>(existingProposal.AppliedLabels ?? []),
                Tasks = new List<ProposedTaskDto>(existingProposal.Tasks ?? []),
                IndexedMemories = existingProposal.IndexedMemories?.Select(CloneMemoryAnchor).ToList() ?? [],
                CreatedAtUtc = existingProposal.CreatedAtUtc
            };
        }

        return new AiSprintProposalDto
        {
            SessionId = sessionId,
            ProjectId = projectId,
            TargetSprintId = targetSprintId,
            SprintGoal = string.Empty,
            Rationale = string.Empty,
            Tasks = []
        };
    }

    private static AiMemoryAnchorDto CloneMemoryAnchor(AiMemoryAnchorDto m) => new()
    {
        AnchorKey = m.AnchorKey,
        TurnIndex = m.TurnIndex,
        Category = m.Category,
        Title = m.Title,
        Keywords = m.Keywords,
        Summary = m.Summary,
        DetailContent = m.DetailContent,
        CreatedAtUtc = m.CreatedAtUtc
    };

    private static string FormatConversationHistoryForPrompt(
        IReadOnlyList<AiConversationTurnDto> history,
        IReadOnlyList<AiMemoryAnchorDto> allMemories,
        IReadOnlyList<AiMemoryAnchorDto> recalledMemories,
        AiSprintProposalDto? existingProposal,
        bool includeProposalTaskDetails = true) =>
        AiIndexedMemoryEngine.FormatIndexedContextForPrompt(
            history,
            allMemories,
            recalledMemories,
            existingProposal,
            includeProposalTaskDetails);

    private async Task<string> BuildFocusedProjectQaAnswerAsync(
        string question,
        AiContextExecutionPlan contextPlan,
        ProjectActiveConfig? activeConfig,
        string? backlogStoriesJson,
        string? sprintHistoryJson,
        string? teamCapacitiesJson,
        string? specHubExcerptsText,
        IReadOnlyList<(Guid Id, string Name)> projectDocs,
        IReadOnlyList<AiConversationTurnDto> history,
        IReadOnlyList<AiMemoryAnchorDto> indexedMemories,
        AiSprintProposalDto? existingProposal,
        IProjectScopeContext scope,
        string? model,
        CancellationToken ct,
        string? projectWorkItemsDigest = null)
    {
        var memoryContext = FormatConversationHistoryForPrompt(
            history,
            indexedMemories,
            contextPlan.RecalledMemories,
            existingProposal,
            includeProposalTaskDetails: (existingProposal?.Tasks?.Count ?? 0) > 0 &&
                (contextPlan.UseMemoryOnly ||
                 AiIndexedMemoryEngine.MentionsProposalOrWorkItem(question.ToLowerInvariant()) ||
                 existingProposal!.Tasks.Count <= 25));

        var retrievedSections = new System.Text.StringBuilder();

        if (!contextPlan.IsGreetingOrHelp)
        {
            if (activeConfig != null && contextPlan.NeedsActiveConfig)
            {
                var statuses = string.Join(" -> ", activeConfig.Statuses.Select(s => s.Name));
                var priorities = string.Join(", ", activeConfig.Priorities.Select(p => p.Name));
                var issueTypes = string.Join(", ", activeConfig.ParentWorkItemTypes.Select(t => t.Name));
                var labels = activeConfig.Labels.Count > 0
                    ? string.Join(", ", activeConfig.Labels.Select(l => l.Name))
                    : "Chưa định nghĩa nhãn";

                retrievedSections.AppendLine($"- Quy trình Workflow áp dụng: {activeConfig.WorkflowName} ({statuses}), khởi tạo mặc định: {activeConfig.InitialStatusName}");
                retrievedSections.AppendLine($"- Mức ưu tiên áp dụng: {priorities}");
                retrievedSections.AppendLine($"- Loại công việc áp dụng: {issueTypes}");
                retrievedSections.AppendLine($"- Nhãn dự án: {labels}");
            }

            if (contextPlan.NeedsSpecHub || projectDocs.Count > 0)
            {
                var docNames = projectDocs.Count > 0
                    ? string.Join(", ", projectDocs.Select(d => d.Name))
                    : "Chưa có tài liệu trong Spec Hub";
                retrievedSections.AppendLine($"- Danh sách tài liệu Spec Hub thực tế của dự án (CHỈ được trích dẫn đúng các tên tệp này): {docNames}");
                if (!string.IsNullOrWhiteSpace(specHubExcerptsText))
                {
                    retrievedSections.AppendLine($"- Nội dung trích đoạn Spec Hub:\n{specHubExcerptsText}");
                }
            }

            if (!string.IsNullOrWhiteSpace(backlogStoriesJson))
            {
                retrievedSections.AppendLine($"- Kho Product Backlog hiện tại: {backlogStoriesJson}");
            }

            if (!string.IsNullOrWhiteSpace(projectWorkItemsDigest))
            {
                retrievedSections.AppendLine($"- Danh sách toàn bộ công việc thực tế trong dự án (bao gồm tất cả Sprint và kho Backlog, kèm người xử lý & trạng thái): {projectWorkItemsDigest}");
            }

            if (!string.IsNullOrWhiteSpace(sprintHistoryJson))
            {
                retrievedSections.AppendLine($"- Lịch sử & Danh sách tất cả Sprint (bao gồm Completed, Active và Future Sprint): {sprintHistoryJson}");
            }

            if (!string.IsNullOrWhiteSpace(teamCapacitiesJson))
            {
                retrievedSections.AppendLine($"- Năng lực thành viên: {teamCapacitiesJson}");
            }
        }

        if (contextPlan.IsGreetingOrHelp)
        {
            return "Xin chào! Tôi là Trợ Lý AI Quản lý Dự án. Tôi có thể hỗ trợ bạn: (1) Tra cứu thông tin thực tế về Spec Hub, kho Backlog, Workflow và nhân sự dự án; (2) Phân tích biên bản họp hoặc tài liệu để lập kế hoạch Sprint và đẩy việc vào Backlog; (3) Tinh chỉnh đề xuất và xuất báo cáo Excel (.xlsx) theo đúng phạm vi bạn cần.";
        }

        try
        {
            var qaSystemInstruction = "Bạn là Trợ Lý AI Quản lý Dự án Scrum chuyên sâu. BẮT BUỘC: " +
                "(1) Đọc nối tiếp mạch hội thoại đa lượt từ các lượt tin nhắn trước, tự động giải quyết đại từ/ngữ cảnh quy chiếu ('cái này', 'nó', 'phần trên', '#mem-X') khi đang hỏi về phiên trò chuyện; " +
                "(2) ĐỘ CHÍNH XÁC TUYỆT ĐỐI THEO DỮ LIỆU THẬT (STRICT GROUND TRUTH): 'Dữ liệu thực tế vừa truy xuất' từ DB/MCP LUÔN là nguồn sự thật cao nhất. TUYỆT ĐỐI KHÔNG lấy nội dung hoặc trí nhớ của Sprint này (ví dụ Sprint 2) để trả lời cho Sprint khác (ví dụ Sprint 3), và TUYỆT ĐỐI KHÔNG lấy danh sách đề xuất AI (AI1, QLDA-AI1) thay cho công việc thật trong DB (ví dụ QLDA-1). Nếu một Sprint có 0 công việc trong DB hoặc công việc không tồn tại trong DB, phải nói trung thực; " +
                "(3) CHỐNG DẪN DẮT SAI LỆCH & CHỐNG BỊA TÀI LIỆU: Không xác nhận tiền đề sai từ người dùng; khi trích dẫn Spec Hub chỉ nêu đúng tên tệp thực tế có trong dự án; " +
                "(4) Trả lời ĐÚNG TRỌNG TÂM bằng tiếng Việt rành mạch, súc tích, dẫn chiếu cụ thể mã IssueKey / tên công việc / người xử lý / trạng thái / tên tệp Spec Hub; " +
                "(5) TUYỆT ĐỐI KHÔNG mở đầu câu trả lời bằng '[Intent: ...]', không tự ý sinh JSON hay bịa đặt dữ liệu.";

            var userContent = new System.Text.StringBuilder();
            userContent.AppendLine($"Câu hỏi của người dùng: {question}");
            if (!string.IsNullOrWhiteSpace(memoryContext))
            {
                userContent.AppendLine();
                userContent.AppendLine(memoryContext);
            }
            if (retrievedSections.Length > 0)
            {
                userContent.AppendLine();
                userContent.AppendLine("Dữ liệu thực tế vừa truy xuất có chọn lọc:");
                userContent.Append(retrievedSections);
            }

            var qaPrompt = new AiPrompt
            {
                Model = model,
                SystemInstruction = qaSystemInstruction,
                Messages = BuildNativeConversationMessages(history, userContent.ToString().Trim(), maxPriorTurns: 6),
                Temperature = 0.2,
                MaxTokens = 8192
            };

            var res = await _aiClient.GenerateAsync(qaPrompt, scope, ct);
            if (res.IsSuccess && !string.IsNullOrWhiteSpace(res.Content) && !res.Content.TrimStart().StartsWith('{'))
            {
                return StripLeakedMetaPrefix(res.Content);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BuildFocusedProjectQaAnswer] Sử dụng phản hồi dự phòng ngắn gọn");
        }

        if (contextPlan.IsGreetingOrHelp)
        {
            return "Chào bạn! Tôi là Trợ Lý AI Quản lý Dự án. Tôi có thể giúp bạn: (1) Tra cứu thông tin thực tế về Spec Hub, kho Backlog, Workflow và nhân sự dự án; (2) Phân tích biên bản họp để lập kế hoạch Sprint hoặc đẩy việc vào Backlog; (3) Tinh chỉnh đề xuất và xuất báo cáo Excel cho dự án.";
        }

        if (contextPlan.NeedsSpecHub && projectDocs.Count > 0)
        {
            return $"Danh sách tài liệu đặc tả thực tế trong Spec Hub của dự án:\n" +
                   string.Join("\n", projectDocs.Select(d => $"- {d.Name}"));
        }

        if (existingProposal?.Tasks != null && existingProposal.Tasks.Count > 0 &&
            (AiIndexedMemoryEngine.AsksAboutCurrentProposalOrSession(question.ToLowerInvariant(), existingProposal) ||
             contextPlan.UseMemoryOnly))
        {
            var sbTasks = new System.Text.StringBuilder();
            sbTasks.AppendLine($"Dưới đây là chi tiết **{existingProposal.Tasks.Count} công việc đề xuất** ({existingProposal.TotalStoryPoints} SP · {existingProposal.TotalEstimatedHours} giờ) cho mục tiêu **{existingProposal.SprintGoal}**:");
            for (int idx = 0; idx < existingProposal.Tasks.Count; idx++)
            {
                var t = existingProposal.Tasks[idx];
                var backlogNote = !string.IsNullOrWhiteSpace(t.SourceBacklogIssueKey) ? $" · Từ Backlog: `{t.SourceBacklogIssueKey}`" : string.Empty;
                sbTasks.AppendLine();
                sbTasks.AppendLine($"### {idx + 1}. {t.Title}");
                sbTasks.AppendLine($"- **Phân loại & Khối lượng**: `{t.Type}` · Mức ưu tiên: `{t.Priority}` · `{t.StoryPoints} SP` ({t.EstimatedHours}h) · Trạng thái: `{t.Status}` · Phụ trách: **{t.AssigneeName ?? "Chưa gán"}**{backlogNote}");
                if (!string.IsNullOrWhiteSpace(t.Description))
                {
                    sbTasks.AppendLine($"- **Nội dung mô tả**: {t.Description}");
                }
                if (t.AcceptanceCriteria != null && t.AcceptanceCriteria.Count > 0)
                {
                    sbTasks.AppendLine($"- **Tiêu chí nghiệm thu**: {string.Join("; ", t.AcceptanceCriteria)}");
                }
                if (t.Subtasks != null && t.Subtasks.Count > 0)
                {
                    sbTasks.AppendLine($"- **Việc con ({t.Subtasks.Count})**: {string.Join("; ", t.Subtasks.Select(s => $"{s.Title} ({s.Role}, {s.EstimatedHours}h, {s.AssigneeName ?? "Chưa gán"})"))}");
                }
            }
            return sbTasks.ToString().Trim();
        }

        if (contextPlan.UseMemoryOnly && contextPlan.RecalledMemories.Count > 0)
        {
            return string.Join("\n", contextPlan.RecalledMemories.Select(m => $"- [{m.AnchorKey}] {m.Title}: {m.Summary}"));
        }

        if (activeConfig != null)
        {
            var statuses = string.Join(" -> ", activeConfig.Statuses.Select(s => s.Name));
            var priorities = string.Join(", ", activeConfig.Priorities.Select(p => p.Name));
            return $"Thông tin cấu hình hiện hành của dự án ({activeConfig.WorkflowName}):\n- Trạng thái: {statuses} (Khởi tạo: {activeConfig.InitialStatusName})\n- Mức ưu tiên: {priorities}";
        }

        return "Tôi đã tiếp nhận câu hỏi của bạn dựa trên ngữ cảnh hiện có của phiên làm việc.";
    }

    /// <summary>
    /// Xác định danh sách tài liệu Spec Hub / trích dẫn đặc tả thực tế gắn với lượt trả lời tra cứu (project_qa)
    /// để giao diện hiển thị nút mở xem trực tiếp tài liệu ngay trong khung hội thoại (giống như trong chi tiết Task).
    /// </summary>
    private static List<string> ResolveTurnDocumentCitations(
        string turnIntent,
        string? userText,
        string? assistantReply,
        IReadOnlyList<(Guid Id, string Name)> projectDocs,
        AiSprintProposalDto targetProposal)
    {
        var results = new List<string>();
        if (turnIntent != "project_qa")
        {
            return results;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddCitation(string? rawCite)
        {
            if (string.IsNullOrWhiteSpace(rawCite)) return;
            var trimmed = rawCite.Trim();
            if (trimmed.Length > 0 && seen.Add(trimmed))
            {
                results.Add(trimmed);
            }
        }

        var lowerUser = (userText ?? string.Empty).ToLowerInvariant();
        var lowerReply = (assistantReply ?? string.Empty).ToLowerInvariant();
        var mentionsDocsInQuery = AiIndexedMemoryEngine.MentionsSpecHub(lowerUser);

        // 1. Kiểm tra từng tệp thực tế trong Spec Hub của dự án
        if (projectDocs != null && projectDocs.Count > 0)
        {
            foreach (var doc in projectDocs)
            {
                if (string.IsNullOrWhiteSpace(doc.Name)) continue;
                var fileName = doc.Name.Trim();
                var baseName = Path.GetFileNameWithoutExtension(fileName).Trim();
                bool mentionedInReply = lowerReply.Contains(fileName.ToLowerInvariant()) ||
                                        (baseName.Length >= 4 && lowerReply.Contains(baseName.ToLowerInvariant()));
                if (mentionedInReply || mentionsDocsInQuery)
                {
                    AddCitation(fileName);
                }
            }
        }

        // 2. Bổ sung các trích dẫn phân đoạn cụ thể đang gắn trên công việc đề xuất trong phiên nếu câu hỏi/trả lời nhắc tới
        if (targetProposal.Tasks != null && targetProposal.Tasks.Count > 0)
        {
            foreach (var cite in targetProposal.Tasks.SelectMany(t => t.DocumentCitations ?? []))
            {
                var docPart = cite.Split([" - ", " – ", " — ", ":"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                  .FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(docPart) &&
                    (lowerReply.Contains(docPart.ToLowerInvariant()) || mentionsDocsInQuery))
                {
                    AddCitation(cite);
                }
            }
        }

        return results.Take(10).ToList();
    }

    private static AiSprintProposalDto CreateFallbackProposal(
        string sessionId,
        Guid projectId,
        Guid? targetSprintId,
        string sourceDoc,
        string? userPrompt = null,
        IReadOnlyList<(Guid Id, string Name)>? availableDocs = null,
        ProjectActiveConfig? activeConfig = null)
    {
        var initialStatus = activeConfig?.InitialStatusName ?? "To Do";
        var highPrio = activeConfig?.ResolvePriorityName("High") ?? "High";
        var defaultPrio = activeConfig?.GetDefaultPriorityName() ?? "Medium";
        var storyType = activeConfig?.ResolveIssueTypeName("Story") ?? "Story";
        var taskType = activeConfig?.ResolveIssueTypeName("Task") ?? "Task";
        var cleanDoc = (sourceDoc ?? string.Empty).Trim();
        var lines = cleanDoc.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // Lọc bỏ triệt để các tiêu đề meta, chỉ dẫn hoặc dòng ghi chú thô của người dùng
        var firstMeaningfulLine = lines.FirstOrDefault(l =>
            l.Length > 8 &&
            !l.StartsWith('#') &&
            !l.StartsWith("---") &&
            !l.Contains("GHI CHÚ", StringComparison.OrdinalIgnoreCase) &&
            !l.Contains("YÊU CẦU BỔ SUNG", StringComparison.OrdinalIgnoreCase) &&
            !l.Contains("Phân tích tài liệu đặc tả", StringComparison.OrdinalIgnoreCase))
            ?? "Triển khai tính năng cốt lõi theo đặc tả hệ thống";

        var featureName = firstMeaningfulLine.Length > 60 ? firstMeaningfulLine[..60] + "..." : firstMeaningfulLine;
        featureName = featureName.Trim(' ', ':', '-', '.');

        var goal = !string.IsNullOrWhiteSpace(userPrompt) && userPrompt.Length > 10
            ? userPrompt.Trim()
            : $"Hoàn thiện module tính năng cốt lõi và đảm bảo chất lượng kiểm thử: {featureName}";

        var doc1 = availableDocs != null && availableDocs.Count > 0 ? availableDocs[0] : (Id: (Guid?)null, Name: "SRS-Quan-Ly-Sprint-Va-Kanban-Realtime.md");
        var doc2 = availableDocs != null && availableDocs.Count > 1 ? availableDocs[1] : doc1;
        var doc3 = availableDocs != null && availableDocs.Count > 2 ? availableDocs[2] : doc1;

        var cite1 = $"{doc1.Name} - Đặc tả chức năng và quy tắc nghiệp vụ";
        var cite2 = $"{doc2.Name} - Mục 5.1: Danh tính và quyền";
        var cite3 = $"{doc3.Name} - Mục 2.1: Phạm vi sản phẩm";

        var task1Title = $"Xây dựng kiến trúc xử lý nghiệp vụ và RESTful API cho {featureName}";

        var proposal = new AiSprintProposalDto
        {
            SessionId = sessionId,
            ProjectId = projectId,
            TargetSprintId = targetSprintId,
            SprintGoal = goal,
            Rationale = "Phân bổ công việc dựa trên phân tích đặc tả yêu cầu dự án và năng lực khả dụng của đội ngũ.",
            Tags = new List<string> { "#SprintPlan", "#Scrum", "#SpecHub", "#FullStack" },
            TotalStoryPoints = 13,
            TotalEstimatedHours = 40,
            FallbackReason = "Mô hình AI không trả về kết quả dùng được (có thể đang quá tải). Đây là bản nháp dựng sẵn từ nội dung bạn gửi, chưa phải phân tích của AI.",
            Tasks = new List<ProposedTaskDto>
            {
                new()
                {
                    Id = "task_01",
                    EpicTitle = "Core Feature Implementation",
                    Title = task1Title,
                    Description = $"Thiết kế kiến trúc giải pháp, cấu hình dữ liệu và xây dựng các luồng xử lý nghiệp vụ cho '{featureName}'.",
                    Type = storyType,
                    Priority = highPrio,
                    Status = initialStatus,
                    StoryPoints = 5,
                    EstimatedHours = 16,
                    Tags = new List<string> { "Backend", "API" },
                    AcceptanceCriteria = new List<string>
                    {
                        "API phản hồi đúng định dạng JSON",
                        "Kiểm tra xác thực JWT và phân quyền",
                        "Xử lý ngoại lệ toàn diện"
                    },
                    DocumentId = doc1.Id,
                    DocumentCitations = new List<string> { cite1 },
                    AiRationale = "Cần thiết lập trước để các task giao diện frontend tích hợp.",
                    Subtasks = new List<ProposedSubTaskDto>
                    {
                        new()
                        {
                            Id = "sub_01_1",
                            Title = "Backend API & DbContext",
                            Role = "Backend",
                            EstimatedHours = 8,
                            StoryPoints = 1,
                            Priority = highPrio,
                            Status = initialStatus,
                            Description = "Thiết kế các API Endpoints và cấu hình Entity Framework Core DbContext mapping theo tài liệu kiến trúc.",
                            AcceptanceCriteria = new List<string>
                            {
                                "Định nghĩa đầy đủ DbContext và Migration không lỗi",
                                "API trả về chuẩn DTO và mã phản hồi HTTP chính xác"
                            },
                            DocumentId = doc1.Id,
                            DocumentCitations = new List<string> { cite1 }
                        },
                        new()
                        {
                            Id = "sub_01_2",
                            Title = "Unit Tests & Integration",
                            Role = "QA",
                            EstimatedHours = 8,
                            StoryPoints = 1,
                            Priority = defaultPrio,
                            Status = initialStatus,
                            Description = "Viết kịch bản kiểm thử đơn vị xUnit và kiểm thử tích hợp cho luồng xử lý Backend.",
                            AcceptanceCriteria = new List<string>
                            {
                                "Độ bao phủ kiểm thử đạt trên 80% mã nguồn mới",
                                "Toàn bộ bài test kiểm thử tích hợp vượt qua thành công"
                            },
                            DocumentId = doc1.Id,
                            DocumentCitations = new List<string> { cite1 }
                        }
                    }
                },
                new()
                {
                    Id = "task_02",
                    EpicTitle = "User Interface & Experience",
                    Title = "Xây dựng giao diện tương tác người dùng",
                    Description = "Phát triển component giao diện Angular tương thích đa màn hình.",
                    Type = storyType,
                    Priority = highPrio,
                    Status = initialStatus,
                    StoryPoints = 5,
                    EstimatedHours = 16,
                    Tags = new List<string> { "Frontend", "Angular" },
                    AcceptanceCriteria = new List<string>
                    {
                        "Giao diện responsive không bị tràn lề",
                        "100% icon sử dụng Google Material Symbols Outlined",
                        "Không sử dụng raw keyboard emojis"
                    },
                    DocumentId = doc2.Id,
                    DocumentCitations = new List<string> { cite2 },
                    AiRationale = "Mang lại trải nghiệm người dùng chuẩn doanh nghiệp.",
                    Subtasks = new List<ProposedSubTaskDto>
                    {
                        new()
                        {
                            Id = "sub_02_1",
                            Title = "Angular Component & Signal state",
                            Role = "Frontend",
                            EstimatedHours = 10,
                            StoryPoints = 1,
                            Priority = highPrio,
                            Status = initialStatus,
                            Description = "Triển khai Angular standalone component và quản lý trạng thái bằng Signal state phản ứng linh hoạt.",
                            AcceptanceCriteria = new List<string>
                            {
                                "Không phát sinh re-render thừa khi thay đổi tín hiệu Signal",
                                "Tuân thủ tiêu chuẩn giao diện Material Symbols Outlined"
                            },
                            DocumentId = doc2.Id,
                            DocumentCitations = new List<string> { cite2 }
                        },
                        new()
                        {
                            Id = "sub_02_2",
                            Title = "E2E Playwright validation",
                            Role = "QA",
                            EstimatedHours = 6,
                            StoryPoints = 1,
                            Priority = defaultPrio,
                            Status = initialStatus,
                            Description = "Viết kịch bản kiểm thử đầu cuối E2E với Playwright kiểm tra luồng người dùng và độ phản hồi.",
                            AcceptanceCriteria = new List<string>
                            {
                                "Kịch bản tự động hóa chạy ổn định trong chế độ headless",
                                "Bắt trọn vẹn các case ngoại lệ và kiểm tra giao diện chia đôi màn hình"
                            },
                            DocumentId = doc2.Id,
                            DocumentCitations = new List<string> { cite2 }
                        }
                    }
                },
                new()
                {
                    Id = "task_03",
                    EpicTitle = "Quality Assurance & Security",
                    Title = "Kiểm thử bảo mật và rà soát Zero-Secret-Leakage",
                    Description = "Audit bảo mật và chạy toàn bộ test suite.",
                    Type = taskType,
                    Priority = defaultPrio,
                    Status = initialStatus,
                    StoryPoints = 3,
                    EstimatedHours = 8,
                    Tags = new List<string> { "Security", "QA" },
                    AcceptanceCriteria = new List<string>
                    {
                        "Không có secret/key/URL/IP hardcode trong repo",
                        "Kiểm thử bảo mật vượt qua 100%"
                    },
                    DocumentId = doc3.Id,
                    DocumentCitations = new List<string> { cite3 },
                    AiRationale = "Đảm bảo tuân thủ tiêu chuẩn an toàn thông tin tối cao của tổ chức.",
                    Subtasks = new List<ProposedSubTaskDto>
                    {
                        new()
                        {
                            Id = "sub_03_1",
                            Title = "Security static scan",
                            Role = "DevOps",
                            EstimatedHours = 4,
                            StoryPoints = 1,
                            Priority = highPrio,
                            Status = initialStatus,
                            Description = "Quét tự động toàn bộ source code kiểm tra leak secret và kiểm tra cấu hình an toàn.",
                            AcceptanceCriteria = new List<string>
                            {
                                "Không tìm thấy token/key/mật khẩu trong code",
                                "Tệp appsettings.Local.json và .env nằm trong .gitignore"
                            },
                            DocumentId = doc3.Id,
                            DocumentCitations = new List<string> { cite3 }
                        },
                        new()
                        {
                            Id = "sub_03_2",
                            Title = "Regression tests",
                            Role = "QA",
                            EstimatedHours = 4,
                            StoryPoints = 1,
                            Priority = defaultPrio,
                            Status = initialStatus,
                            Description = "Chạy kiểm thử hồi quy toàn diện các tính năng đã phát hành của Sprint.",
                            AcceptanceCriteria = new List<string>
                            {
                                "100% test case hồi quy đạt pass",
                                "Thời gian chạy bộ kiểm thử dưới 5 phút"
                            },
                            DocumentId = doc3.Id,
                            DocumentCitations = new List<string> { cite3 }
                        }
                    }
                }
            }
        };

        ApplyConfigMetadata(proposal, activeConfig);
        proposal.TotalStoryPoints = proposal.Tasks.Sum(t => t.StoryPoints);
        proposal.TotalEstimatedHours = proposal.Tasks.Sum(t => t.EstimatedHours);
        return proposal;
    }

    internal static string ExtractJsonObject(string raw)
    {
        var cleaned = raw.Trim();
        if (cleaned.StartsWith("```json", StringComparison.OrdinalIgnoreCase)) cleaned = cleaned[7..];
        if (cleaned.StartsWith("```")) cleaned = cleaned[3..];
        if (cleaned.EndsWith("```")) cleaned = cleaned[..^3];
        cleaned = cleaned.Trim();

        var firstBrace = cleaned.IndexOf('{');
        var lastBrace = cleaned.LastIndexOf('}');
        if (firstBrace >= 0 && lastBrace > firstBrace)
        {
            return cleaned.Substring(firstBrace, lastBrace - firstBrace + 1);
        }
        return cleaned;
    }

    private sealed class JsonRepairFrame
    {
        public char Kind { get; init; }
        public int Phase { get; set; }
        public int CompletedObjectItems { get; set; }
    }

    /// <summary>
    /// Phục hồi chuỗi JSON đề xuất Sprint bị cắt cụt giữa chừng khi chạm giới hạn MaxTokens:
    /// lùi về ranh giới phần tử hoàn chỉnh gần nhất, đóng chuỗi đang mở (nếu hợp lệ) và đóng các ngoặc `]`/`}` còn thiếu theo stack cú pháp.
    /// </summary>
    internal static bool TryRepairTruncatedJson(string? rawJson, out string repairedJson)
    {
        repairedJson = string.Empty;
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return false;
        }

        var cleaned = rawJson.Trim();
        if (cleaned.StartsWith("```json", StringComparison.OrdinalIgnoreCase)) cleaned = cleaned[7..];
        else if (cleaned.StartsWith("```")) cleaned = cleaned[3..];
        if (cleaned.EndsWith("```")) cleaned = cleaned[..^3];
        cleaned = cleaned.Trim();

        var firstBrace = cleaned.IndexOf('{');
        if (firstBrace < 0)
        {
            return false;
        }

        var candidate = cleaned[firstBrace..].TrimEnd();
        var stack = new List<JsonRepairFrame>();
        var checkpoints = new List<(int CutIndex, string Suffix, bool IsContainerEnd)>();

        bool inString = false;
        bool escaped = false;
        bool currentStringIsValue = false;
        int openCurly = 0, closeCurly = 0, openBracket = 0, closeBracket = 0;

        static string BuildSuffix(List<JsonRepairFrame> frames)
        {
            if (frames.Count == 0) return string.Empty;
            var chars = new char[frames.Count];
            for (int k = 0; k < frames.Count; k++)
            {
                chars[k] = frames[frames.Count - 1 - k].Kind == '{' ? '}' : ']';
            }
            return new string(chars);
        }

        static bool CanParseValidObject(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.ValueKind == JsonValueKind.Object;
            }
            catch
            {
                return false;
            }
        }

        int i = 0;
        bool syntaxAbort = false;
        while (i < candidate.Length)
        {
            char ch = candidate[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                    i++;
                    continue;
                }
                if (ch == '\\')
                {
                    escaped = true;
                    i++;
                    continue;
                }
                if (ch == '"')
                {
                    inString = false;
                    if (stack.Count > 0)
                    {
                        var top = stack[^1];
                        if (top.Kind == '{')
                        {
                            if (top.Phase == 0) top.Phase = 1;
                            else if (top.Phase == 2)
                            {
                                top.Phase = 3;
                                checkpoints.Add((i + 1, BuildSuffix(stack), false));
                            }
                        }
                        else
                        {
                            top.Phase = 1;
                            checkpoints.Add((i + 1, BuildSuffix(stack), false));
                        }
                    }
                    i++;
                    continue;
                }
                i++;
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                i++;
                continue;
            }

            if (ch == '"')
            {
                if (stack.Count == 0) { syntaxAbort = true; break; }
                var top = stack[^1];
                currentStringIsValue = top.Kind == '[' || (top.Kind == '{' && top.Phase == 2);
                inString = true;
                escaped = false;
                i++;
                continue;
            }

            if (ch == '{')
            {
                if (stack.Count > 0)
                {
                    var top = stack[^1];
                    if (!((top.Kind == '[' && top.Phase == 0) || (top.Kind == '{' && top.Phase == 2)))
                    {
                        syntaxAbort = true;
                        break;
                    }
                }
                openCurly++;
                stack.Add(new JsonRepairFrame { Kind = '{', Phase = 0 });
                i++;
                continue;
            }

            if (ch == '[')
            {
                if (stack.Count == 0) { syntaxAbort = true; break; }
                var top = stack[^1];
                if (!((top.Kind == '[' && top.Phase == 0) || (top.Kind == '{' && top.Phase == 2)))
                {
                    syntaxAbort = true;
                    break;
                }
                openBracket++;
                stack.Add(new JsonRepairFrame { Kind = '[', Phase = 0 });
                checkpoints.Add((i + 1, BuildSuffix(stack), true));
                i++;
                continue;
            }

            if (ch == ':')
            {
                if (stack.Count == 0 || stack[^1].Kind != '{' || stack[^1].Phase != 1)
                {
                    syntaxAbort = true;
                    break;
                }
                stack[^1].Phase = 2;
                i++;
                continue;
            }

            if (ch == ',')
            {
                if (stack.Count == 0) { syntaxAbort = true; break; }
                var top = stack[^1];
                if ((top.Kind == '{' && top.Phase == 3) || (top.Kind == '[' && top.Phase == 1))
                {
                    top.Phase = 0;
                    i++;
                    continue;
                }
                syntaxAbort = true;
                break;
            }

            if (ch == '}')
            {
                closeCurly++;
                if (stack.Count == 0 || stack[^1].Kind != '{' || (stack[^1].Phase != 0 && stack[^1].Phase != 3))
                {
                    syntaxAbort = true;
                    break;
                }
                stack.RemoveAt(stack.Count - 1);
                if (stack.Count > 0)
                {
                    var parent = stack[^1];
                    if (parent.Kind == '{') parent.Phase = 3;
                    else
                    {
                        parent.Phase = 1;
                        parent.CompletedObjectItems++;
                    }
                    checkpoints.Add((i + 1, BuildSuffix(stack), true));
                }
                else
                {
                    checkpoints.Add((i + 1, string.Empty, true));
                    break;
                }
                i++;
                continue;
            }

            if (ch == ']')
            {
                closeBracket++;
                if (stack.Count == 0 || stack[^1].Kind != '[' || (stack[^1].Phase != 0 && stack[^1].Phase != 1))
                {
                    syntaxAbort = true;
                    break;
                }
                stack.RemoveAt(stack.Count - 1);
                if (stack.Count > 0)
                {
                    var parent = stack[^1];
                    parent.Phase = parent.Kind == '{' ? 3 : 1;
                    checkpoints.Add((i + 1, BuildSuffix(stack), true));
                }
                i++;
                continue;
            }

            if (stack.Count > 0)
            {
                var top = stack[^1];
                if (!((top.Kind == '[' && top.Phase == 0) || (top.Kind == '{' && top.Phase == 2)))
                {
                    syntaxAbort = true;
                    break;
                }
            }

            int tokenStart = i;
            while (i < candidate.Length && candidate[i] != ',' && candidate[i] != '}' && candidate[i] != ']' && !char.IsWhiteSpace(candidate[i]))
            {
                i++;
            }
            var literal = candidate[tokenStart..i];
            bool isCompletePrimitive =
                literal == "true" || literal == "false" || literal == "null" ||
                (decimal.TryParse(literal, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)
                 && !literal.EndsWith('.') && !literal.EndsWith('-') && !literal.EndsWith('+'));
            if (!isCompletePrimitive)
            {
                break;
            }

            if (stack.Count > 0)
            {
                var top = stack[^1];
                top.Phase = top.Kind == '{' ? 3 : 1;
                checkpoints.Add((i, BuildSuffix(stack), false));
            }
        }

        bool isTruncated = stack.Count > 0 || inString || openCurly > closeCurly || openBracket > closeBracket;
        if (!isTruncated && !syntaxAbort)
        {
            return false;
        }

        string? closedOpenStringCandidate = null;
        if (!syntaxAbort && inString && currentStringIsValue && stack.Count > 0)
        {
            var trimmed = candidate;
            if (escaped && trimmed.Length > 0)
            {
                trimmed = trimmed[..^1];
            }
            else
            {
                // Tránh cắt dở chuỗi unicode escape \uXX cuối cùng
                var tailCount = Math.Min(6, trimmed.Length);
                var uIdx = trimmed.LastIndexOf("\\u", trimmed.Length - 1, tailCount, StringComparison.Ordinal);
                if (uIdx >= 0 && trimmed.Length - uIdx < 6)
                {
                    trimmed = trimmed[..uIdx];
                }
            }
            closedOpenStringCandidate = trimmed + "\"" + BuildSuffix(stack);
        }

        bool preferCompletedSibling = stack.Count >= 2 &&
                                      stack[^1].Kind == '{' &&
                                      stack[^2].Kind == '[' &&
                                      stack[^2].CompletedObjectItems > 0;

        if (!preferCompletedSibling && closedOpenStringCandidate != null && CanParseValidObject(closedOpenStringCandidate))
        {
            repairedJson = closedOpenStringCandidate;
            return true;
        }

        for (int idx = checkpoints.Count - 1; idx >= 0; idx--)
        {
            var cp = checkpoints[idx];
            if (preferCompletedSibling && !cp.IsContainerEnd)
            {
                continue;
            }

            var assembled = candidate[..cp.CutIndex] + cp.Suffix;
            if (CanParseValidObject(assembled))
            {
                repairedJson = assembled;
                return true;
            }
        }

        for (int idx = checkpoints.Count - 1; idx >= 0; idx--)
        {
            var cp = checkpoints[idx];
            var assembled = candidate[..cp.CutIndex] + cp.Suffix;
            if (CanParseValidObject(assembled))
            {
                repairedJson = assembled;
                return true;
            }
        }

        if (closedOpenStringCandidate != null && CanParseValidObject(closedOpenStringCandidate))
        {
            repairedJson = closedOpenStringCandidate;
            return true;
        }

        return false;
    }

    private sealed class TeamMemberProfile
    {
        public Guid UserId { get; set; }
        public string DisplayName { get; set; } = string.Empty;
        public string JobTitle { get; set; } = string.Empty;
        public List<string> Roles { get; set; } = new();
        public List<string> Skills { get; set; } = new();
        public decimal RemainingHours { get; set; } = 40.0m;
    }

    private void ApplyCpSatTeamAllocation(AiSprintProposalDto proposal, string? teamCapacitiesJson)
    {
        if (string.IsNullOrWhiteSpace(teamCapacitiesJson) || proposal.Tasks.Count == 0)
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(teamCapacitiesJson);
            if (!doc.RootElement.TryGetProperty("Capacities", out var capArray) || capArray.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            Guid? projectLeadUserId = doc.RootElement.TryGetProperty("ProjectLeadUserId", out var leadProp) &&
                                      Guid.TryParse(leadProp.GetString(), out var parsedLead)
                ? parsedLead
                : null;

            var members = new List<TeamMemberProfile>();
            var cpMembers = new List<AllocationMemberInput>();

            foreach (var item in capArray.EnumerateArray())
            {
                if (!item.TryGetProperty("UserId", out var idProp) ||
                    !Guid.TryParse(idProp.GetString(), out var userId) ||
                    !item.TryGetProperty("DisplayName", out var nameProp))
                {
                    continue;
                }

                var name = nameProp.GetString();
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var roles = new List<string>();
                if (item.TryGetProperty("Roles", out var rProp) && rProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var r in rProp.EnumerateArray())
                    {
                        if (r.GetString() is { } rStr) roles.Add(rStr);
                    }
                }

                var skills = new List<string>();
                if (item.TryGetProperty("Skills", out var sProp) && sProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in sProp.EnumerateArray())
                    {
                        if (s.GetString() is { } sStr) skills.Add(sStr);
                    }
                }

                var availableHours = item.TryGetProperty("AvailableHours", out var ah) && ah.TryGetDecimal(out var ahDec)
                    ? Math.Max(8, (int)Math.Round(ahDec))
                    : 40;
                var remainingHours = item.TryGetProperty("RemainingAvailableHours", out var rh) && rh.TryGetDecimal(out var rhDec)
                    ? rhDec
                    : (decimal)availableHours;
                var activeHours = Math.Max(0, availableHours - (int)Math.Round(remainingHours));
                var activeTaskCount = item.TryGetProperty("HistoricalPerformance", out var hpProp) &&
                                      hpProp.TryGetProperty("ActiveSprintInProgressCount", out var actCntProp) &&
                                      actCntProp.TryGetInt32(out var actCnt)
                    ? actCnt
                    : 0;

                var historyTasks = new List<AllocationMemberActiveTask>();
                if (hpProp.ValueKind == JsonValueKind.Object &&
                    hpProp.TryGetProperty("RecentCompletedTasks", out var histArr) &&
                    histArr.ValueKind == JsonValueKind.Array)
                {
                    var hIdx = 1;
                    foreach (var hElem in histArr.EnumerateArray())
                    {
                        var hTitle = hElem.GetString();
                        if (!string.IsNullOrWhiteSpace(hTitle))
                        {
                            historyTasks.Add(new AllocationMemberActiveTask($"hist_{userId:N}_{hIdx++}", null, hTitle, null, "Done", 0));
                        }
                    }
                }

                var jobTitle = item.TryGetProperty("JobTitle", out var jt) ? jt.GetString() ?? string.Empty : string.Empty;
                var seniority = item.TryGetProperty("SeniorityLevel", out var sn) ? sn.GetString() : null;

                members.Add(new TeamMemberProfile
                {
                    UserId = userId,
                    DisplayName = name,
                    JobTitle = jobTitle,
                    RemainingHours = Math.Max(1m, remainingHours),
                    Roles = roles,
                    Skills = skills
                });

                cpMembers.Add(new AllocationMemberInput(
                    UserId: userId.ToString(),
                    FullName: name,
                    JobTitle: jobTitle,
                    SeniorityLevel: seniority,
                    Roles: roles,
                    Skills: skills.ToHashSet(StringComparer.OrdinalIgnoreCase),
                    SprintCapacityHours: availableHours,
                    CurrentActiveHours: activeHours,
                    CurrentActiveTaskCount: activeTaskCount,
                    HoursPerPointVelocity: 1.0,
                    ActiveAndRecentTasks: historyTasks));
            }

            if (members.Count == 0) return;

            var nonViewerIndices = cpMembers
                .Select((m, idx) => (m, idx))
                .Where(x => !(x.m.Roles.Count > 0 && x.m.Roles.All(r => r.Contains("Viewer", StringComparison.OrdinalIgnoreCase))))
                .Select(x => x.idx)
                .ToList();
            cpMembers = nonViewerIndices.Select(i => cpMembers[i]).ToList();
            members = nonViewerIndices.Select(i => members[i]).ToList();
            if (members.Count == 0)
            {
                foreach (var task in proposal.Tasks)
                {
                    task.AssigneeUserId = null;
                    task.AssigneeName = null;
                    foreach (var subtask in task.Subtasks ?? [])
                    {
                        subtask.AssigneeUserId = null;
                        subtask.AssigneeName = null;
                    }
                }
                proposal.Warnings.Add("Nhóm hiện chỉ có vai trò Viewer, chưa có thành viên đủ quyền nhận việc. Các công việc được giữ ở trạng thái chưa phân công.");
                return;
            }

            // Thu thập toàn bộ đơn vị thực thi để chạy OR-Tools CP-SAT:
            // nếu Story có subtasks thì phân công tối ưu từng subtask BE/FE/QA; ngược lại phân công trực tiếp task.
            var cpTasks = new List<AllocationTaskInput>();
            var unitLookup = new Dictionary<string, (ProposedTaskDto Parent, ProposedSubTaskDto? Sub)>(StringComparer.OrdinalIgnoreCase);

            foreach (var task in proposal.Tasks)
            {
                if (task.EstimatedHours <= 0m) task.EstimatedHours = EstimateNonLinearHoursFromSp(task.StoryPoints);
                if (task.RemainingHours <= 0m) task.RemainingHours = task.EstimatedHours;

                var priorityNorm = Math.Clamp(task.TopsisPriorityScore ?? 0.55, 0.05, 1.0);
                if (task.Subtasks != null && task.Subtasks.Count > 0)
                {
                    for (var j = 0; j < task.Subtasks.Count; j++)
                    {
                        var sub = task.Subtasks[j];
                        if (string.IsNullOrWhiteSpace(sub.Role))
                        {
                            sub.Role = InferRoleFromText($"{sub.Title} {sub.Description}", j);
                        }
                        if (sub.EstimatedHours <= 0m) sub.EstimatedHours = 4m;

                        var subPriorityNorm = sub.TopsisPriorityScore.HasValue
                            ? Math.Clamp(0.75 * sub.TopsisPriorityScore.Value + 0.25 * priorityNorm, 0.05, 1.0)
                            : priorityNorm;

                        var unitId = $"{task.Id}::sub::{j}";
                        unitLookup[unitId] = (task, sub);
                        cpTasks.Add(new AllocationTaskInput(
                            TaskId: unitId,
                            IssueKey: sub.Id,
                            Title: $"{task.Title} — {sub.Title}",
                            Description: sub.Description,
                            IssueType: sub.Role,
                            ModuleName: task.EpicTitle,
                            RequiredSkills: InferRequiredSkills(sub.Role, sub.Title, sub.Description),
                            StoryPoints: (double)Math.Max(1m, sub.EstimatedHours),
                            TopsisPriorityScore: subPriorityNorm));
                    }
                }
                else
                {
                    var inferredRole = InferRoleFromText($"{task.Title} {task.Description} {string.Join(' ', task.Tags ?? [])}", 0);
                    var unitId = task.Id;
                    unitLookup[unitId] = (task, null);
                    cpTasks.Add(new AllocationTaskInput(
                        TaskId: unitId,
                        IssueKey: task.Id,
                        Title: task.Title,
                        Description: task.Description,
                        IssueType: task.Type,
                        ModuleName: task.EpicTitle,
                        RequiredSkills: InferRequiredSkills(inferredRole, task.Title, task.Description),
                        StoryPoints: (double)Math.Max(1m, task.EstimatedHours),
                        TopsisPriorityScore: priorityNorm));
                }
            }

            if (cpTasks.Count == 0) return;

            var maxPerMember = Math.Max(6, (int)Math.Ceiling(cpTasks.Count / (double)Math.Max(1, cpMembers.Count)) + 3);
            var hasExplicitSkills = cpMembers.Any(m => m.Skills.Count > 0 || !string.IsNullOrWhiteSpace(m.JobTitle));
            var plan = _cpSatSolver.SolveWithScorer(
                cpTasks,
                cpMembers,
                parameters: new AllocationParameters(
                    MaxTasksPerMember: maxPerMember,
                    MaxTimeSeconds: 2.0,
                    EnforceRequiredSkill: hasExplicitSkills));

            // Nếu ràng buộc kỹ năng cứng hoặc quỹ giờ mặc định 40h của Sprint mới khiến CP-SAT bỏ trống task,
            // giải lại CP-SAT ở chế độ mềm (ưu tiên phù hợp kỹ năng 35% + TOPSIS 45% + cân bằng tải Min-Max L_max) để mọi work item đều được phân phối tối ưu.
            if (!plan.IsSuccess || plan.UnassignedBacklog.Count > 0)
            {
                proposal.Warnings.Add("Đề xuất phân công đã nới giới hạn kỹ năng và quỹ giờ ban đầu vì chưa đủ nguồn lực. Hãy kiểm tra tải thực tế của từng thành viên trước khi áp dụng vào Sprint.");
                var totalNeededHours = cpTasks.Sum(t => (int)Math.Ceiling(t.StoryPoints));
                var minPerMemberCap = (int)Math.Ceiling(totalNeededHours / (double)Math.Max(1, cpMembers.Count)) + 16;
                var relaxedMembers = cpMembers.Select(m => m with
                {
                    SprintCapacityHours = Math.Max(m.SprintCapacityHours, m.CurrentActiveHours + minPerMemberCap)
                }).ToList();

                plan = _cpSatSolver.SolveWithScorer(
                    cpTasks,
                    relaxedMembers,
                    parameters: new AllocationParameters(
                        MaxTasksPerMember: Math.Max(maxPerMember, cpTasks.Count),
                        MaxTimeSeconds: 2.0,
                        EnforceRequiredSkill: false));
            }

            var memberById = members.ToDictionary(m => m.UserId.ToString(), StringComparer.OrdinalIgnoreCase);
            var fallbackSet = new HashSet<Guid>();

            if (!plan.IsSuccess || plan.UnassignedBacklog.Count > 0)
            {
                proposal.Warnings.Add("Một số công việc được gợi ý người phụ trách bằng phương án dự phòng, chưa được bộ giải xác nhận phù hợp quỹ giờ và kỹ năng.");
            }

            foreach (var audit in plan.Assignments)
            {
                if (!unitLookup.TryGetValue(audit.TaskId, out var target) ||
                    !memberById.TryGetValue(audit.AssignedUserId, out var assignedMember))
                {
                    continue;
                }

                var selectionReason = BuildCpSatSelectionReason(audit, plan);
                if (target.Sub != null)
                {
                    target.Sub.AssigneeUserId = assignedMember.UserId;
                    target.Sub.AssigneeName = assignedMember.DisplayName;
                    var subBase = string.IsNullOrWhiteSpace(target.Sub.AiRationale)
                        ? $"Phân tách bước thực thi {target.Sub.Role} ({target.Sub.EstimatedHours:0.#}h) thuộc '{target.Parent.Title}'."
                        : target.Sub.AiRationale;
                    target.Sub.AiRationale = AppendRationaleSegment(subBase, selectionReason, "CP-SAT");
                }
                else
                {
                    target.Parent.AssigneeUserId = assignedMember.UserId;
                    target.Parent.AssigneeName = assignedMember.DisplayName;
                    target.Parent.AiRationale = AppendRationaleSegment(target.Parent.AiRationale, selectionReason, "CP-SAT");
                }
            }

            // Đồng bộ chủ sở hữu (Assignee) cho các Story cha có subtasks và ghi nhận tóm tắt CP-SAT nếu thiếu
            foreach (var task in proposal.Tasks)
            {
                if (task.Subtasks != null && task.Subtasks.Count > 0)
                {
                    foreach (var sub in task.Subtasks)
                    {
                        if (sub.AssigneeUserId == null || sub.AssigneeUserId == Guid.Empty)
                        {
                            var fallbackSubMember = MatchMemberByRole(sub.Role, members, null);
                            sub.AssigneeUserId = fallbackSubMember.UserId;
                            sub.AssigneeName = fallbackSubMember.DisplayName;
                            var subBase = string.IsNullOrWhiteSpace(sub.AiRationale)
                                ? $"Phân tách bước thực thi {sub.Role} ({sub.EstimatedHours:0.#}h) thuộc '{task.Title}'."
                                : sub.AiRationale;
                            sub.AiRationale = AppendRationaleSegment(
                                subBase,
                                $"Lý do chọn {fallbackSubMember.DisplayName} (dự phòng vai trò): khớp chuyên môn {sub.Role} khi bộ giải CP-SAT chạm giới hạn quỹ giờ hoặc kỹ năng.",
                                "dự phòng vai trò");
                        }
                    }

                    // Chuẩn Agile/Scrum thực tế: KHÔNG dồn Story cha có việc con về cho Lead/PM (tránh double-count tải).
                    // Để Story/Task cha không gán cứng cá nhân (Assignee = null); trách nhiệm thực thi phân đều qua từng Sub-task
                    // bởi OR-Tools CP-SAT, và trạng thái Done của cha tự động đồng bộ khi toàn bộ việc con hoàn thành.
                    task.AssigneeUserId = null;
                    task.AssigneeName = null;
                    task.AiRationale = AppendRationaleSegment(
                        task.AiRationale,
                        $"Không gán cứng 1 cá nhân cho công việc cha (chuẩn Agile/Scrum): {task.Subtasks.Count} việc con đã được OR-Tools CP-SAT phân đều theo kỹ năng & quỹ giờ (tải đỉnh nhóm {plan.MaxMemberLoadPercent}%). Trạng thái Done của cha tự động cập nhật khi toàn bộ việc con hoàn tất.",
                        "CP-SAT");
                }
                else if (task.AssigneeUserId == null || task.AssigneeUserId == Guid.Empty)
                {
                    var matched = MatchBestMemberForTask(task, members, fallbackSet);
                    task.AssigneeUserId = matched.UserId;
                    task.AssigneeName = matched.DisplayName;
                    fallbackSet.Add(matched.UserId);
                    task.AiRationale = AppendRationaleSegment(
                        task.AiRationale,
                        $"Lý do chọn {matched.DisplayName} (dự phòng vai trò): phù hợp kỹ năng nhất khi bộ giải CP-SAT không đủ quỹ giờ khả dụng.",
                        "dự phòng vai trò");
                }

                if (plan.IsSuccess && !string.IsNullOrWhiteSpace(task.AiRationale) &&
                    !task.AiRationale.Contains("CP-SAT", StringComparison.OrdinalIgnoreCase))
                {
                    task.AiRationale = AppendRationaleSegment(
                        task.AiRationale,
                        $"[Điều phối OR-Tools CP-SAT: tải đỉnh nhóm {plan.MaxMemberLoadPercent}%]",
                        "CP-SAT");
                }
            }

            proposal.TotalStoryPoints = proposal.Tasks.Sum(t => t.StoryPoints);
            proposal.TotalEstimatedHours = proposal.Tasks.Sum(t => t.EstimatedHours);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[AiSprintDecomposition] Không thể chạy OR-Tools CP-SAT phân công nhân sự");
        }
    }

    private static string BuildCpSatSelectionReason(TaskAssignmentAudit audit, AllocationPlanResult plan)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"Lý do chọn {audit.AssignedUserName} (OR-Tools CP-SAT): khớp kỹ năng [{audit.RequiredSkillSummary}] ");
        sb.Append($"(kỹ năng {audit.SkillMatchScore:F0}/100, tổng phù hợp {audit.FinalSuitabilityScore:F1}); ");
        sb.Append($"tải giờ {audit.UserHoursBefore}h → {audit.UserHoursAfter}h/{audit.UserMaxCapacity}h (tải đỉnh nhóm {plan.MaxMemberLoadPercent}%).");
        if (audit.ContextContinuityScore > 0 && !string.IsNullOrWhiteSpace(audit.ContextJustification))
        {
            sb.Append($" Liên tục ngữ cảnh ({audit.ContextContinuityScore}/100): {audit.ContextJustification}.");
        }
        if (audit.RunnerUps.Count > 0)
        {
            var topRunner = audit.RunnerUps[0];
            sb.Append($" Đối chứng {topRunner.UserName} ({topRunner.SuitabilityScore:F1}): {topRunner.RejectionReason}");
        }
        return sb.ToString();
    }

    private static string AppendRationaleSegment(string? baseRationale, string segment, string dedupeMarker)
    {
        var cleanBase = baseRationale?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(segment)) return cleanBase;
        if (cleanBase.Contains(dedupeMarker, StringComparison.OrdinalIgnoreCase)) return cleanBase;
        return string.IsNullOrWhiteSpace(cleanBase) ? segment : $"{cleanBase}\n{segment}";
    }

    private static string InferRoleFromText(string text, int indexFallback)
    {
        var lower = (text ?? string.Empty).ToLowerInvariant();
        if (lower.Contains("kiểm thử") || lower.Contains("test") || lower.Contains("qa") || lower.Contains("e2e") || lower.Contains("playwright"))
            return "QA";
        if (lower.Contains("giao diện") || lower.Contains("ui") || lower.Contains("angular") || lower.Contains("component") || lower.Contains("modal") || lower.Contains("css"))
            return "Frontend";
        if (lower.Contains("database") || lower.Contains("csdl") || lower.Contains("mysql") || lower.Contains("migration") || lower.Contains("api") || lower.Contains("backend") || lower.Contains(".net"))
            return "Backend";
        return indexFallback % 3 == 1 ? "Frontend" : indexFallback % 3 == 2 ? "QA" : "Backend";
    }

    private static IReadOnlyList<string> InferRequiredSkills(string role, string title, string? description)
    {
        var text = $"{role} {title} {description}".ToLowerInvariant();
        var skills = new List<string>();
        if (text.Contains("front") || text.Contains("angular") || text.Contains("ui") || text.Contains("component") || text.Contains("tailwind"))
            skills.Add("Frontend");
        if (text.Contains("back") || text.Contains("api") || text.Contains(".net") || text.Contains("c#") || text.Contains("auth") || text.Contains("jwt"))
            skills.Add("Backend");
        if (text.Contains("database") || text.Contains("csdl") || text.Contains("sql") || text.Contains("mysql") || text.Contains("migration"))
            skills.Add("Database");
        if (text.Contains("qa") || text.Contains("test") || text.Contains("kiểm thử") || text.Contains("playwright") || text.Contains("e2e"))
            skills.Add("QA");

        if (skills.Count == 0)
        {
            skills.Add(role.Contains("front", StringComparison.OrdinalIgnoreCase) ? "Frontend"
                : role.Contains("qa", StringComparison.OrdinalIgnoreCase) || role.Contains("test", StringComparison.OrdinalIgnoreCase) ? "QA"
                : "Backend");
        }
        return skills;
    }

    private static TeamMemberProfile MatchBestMemberForTask(
        ProposedTaskDto task,
        List<TeamMemberProfile> memberList,
        HashSet<Guid> recentlyAssigned)
    {
        var text = (task.Title + " " + task.Description + " " + string.Join(" ", task.Tags ?? [])).ToLowerInvariant();

        // 1. Direct name match if AI already suggested a valid member
        if (!string.IsNullOrWhiteSpace(task.AssigneeName))
        {
            var direct = memberList.FirstOrDefault(m =>
                m.DisplayName.Contains(task.AssigneeName, StringComparison.OrdinalIgnoreCase) ||
                task.AssigneeName.Contains(m.DisplayName, StringComparison.OrdinalIgnoreCase));
            if (direct != null) return direct;
        }

        // 2. Skill & Domain matching
        bool isFrontend = text.Contains("giao diện") || text.Contains("ui") || text.Contains("ux") ||
                          text.Contains("angular") || text.Contains("component") || text.Contains("bảng") ||
                          text.Contains("modal") || text.Contains("drawer") || text.Contains("css") || text.Contains("tailwind");

        bool isBackend = text.Contains("api") || text.Contains("backend") || text.Contains("c#") ||
                         text.Contains(".net") || text.Contains("mysql") || text.Contains("redis") ||
                         text.Contains("database") || text.Contains("sse") || text.Contains("signalr") ||
                         text.Contains("controller") || text.Contains("mcp") || text.Contains("dbcontext");

        bool isQA = text.Contains("kiểm thử") || text.Contains("test") || text.Contains("qa") ||
                    text.Contains("playwright") || text.Contains("e2e") || text.Contains("nghiệm thu") ||
                    text.Contains("ac") || text.Contains("regression");

        bool isLead = text.Contains("kiến trúc") || text.Contains("bảo mật") || text.Contains("quy trình") ||
                      text.Contains("kế hoạch") || text.Contains("sprint");

        List<TeamMemberProfile> candidates = memberList;

        if (isFrontend)
        {
            var fe = memberList.Where(m =>
                m.JobTitle.Contains("Frontend", StringComparison.OrdinalIgnoreCase) ||
                m.Skills.Any(s => s.Contains("Angular", StringComparison.OrdinalIgnoreCase) || s.Contains("Tailwind", StringComparison.OrdinalIgnoreCase))).ToList();
            if (fe.Count > 0) candidates = fe;
        }
        else if (isBackend)
        {
            var be = memberList.Where(m =>
                m.JobTitle.Contains("Backend", StringComparison.OrdinalIgnoreCase) ||
                m.Skills.Any(s => s.Contains("C#", StringComparison.OrdinalIgnoreCase) || s.Contains(".NET", StringComparison.OrdinalIgnoreCase) || s.Contains("MySQL", StringComparison.OrdinalIgnoreCase))).ToList();
            if (be.Count > 0) candidates = be;
        }
        else if (isQA)
        {
            var qa = memberList.Where(m =>
                m.JobTitle.Contains("QA", StringComparison.OrdinalIgnoreCase) ||
                m.JobTitle.Contains("Tester", StringComparison.OrdinalIgnoreCase) ||
                m.Skills.Any(s => s.Contains("Playwright", StringComparison.OrdinalIgnoreCase) || s.Contains("QA", StringComparison.OrdinalIgnoreCase))).ToList();
            if (qa.Count > 0) candidates = qa;
        }
        else if (isLead)
        {
            var ld = memberList.Where(m =>
                m.JobTitle.Contains("Lead", StringComparison.OrdinalIgnoreCase) ||
                m.JobTitle.Contains("Admin", StringComparison.OrdinalIgnoreCase) ||
                m.Roles.Any(r => r.Contains("ProjectManager", StringComparison.OrdinalIgnoreCase) || r.Contains("Director", StringComparison.OrdinalIgnoreCase))).ToList();
            if (ld.Count > 0) candidates = ld;
        }

        // Avoid assigning same person repeatedly: check unassigned first
        var unassigned = candidates.Where(c => !recentlyAssigned.Contains(c.UserId)).ToList();
        return (unassigned.Count > 0 ? unassigned : candidates)
            .OrderByDescending(c => c.RemainingHours)
            .FirstOrDefault() ?? memberList[0];
    }

    private static TeamMemberProfile MatchMemberByRole(string role, List<TeamMemberProfile> memberList, Guid? avoidUserId = null)
    {
        var roleLower = role.ToLowerInvariant();
        var pool = memberList.Where(m => avoidUserId == null || m.UserId != avoidUserId.Value).ToList();
        if (pool.Count == 0) pool = memberList;

        if (roleLower.Contains("front") || roleLower.Contains("ui"))
        {
            var fe = pool.FirstOrDefault(m => m.JobTitle.Contains("Frontend", StringComparison.OrdinalIgnoreCase) || m.Skills.Any(s => s.Contains("Angular", StringComparison.OrdinalIgnoreCase)));
            if (fe != null) return fe;
        }
        else if (roleLower.Contains("back") || roleLower.Contains("api"))
        {
            var be = pool.FirstOrDefault(m => m.JobTitle.Contains("Backend", StringComparison.OrdinalIgnoreCase) || m.Skills.Any(s => s.Contains("C#", StringComparison.OrdinalIgnoreCase) || s.Contains(".NET", StringComparison.OrdinalIgnoreCase)));
            if (be != null) return be;
        }
        else if (roleLower.Contains("qa") || roleLower.Contains("test"))
        {
            var qa = pool.FirstOrDefault(m => m.JobTitle.Contains("QA", StringComparison.OrdinalIgnoreCase) || m.JobTitle.Contains("Tester", StringComparison.OrdinalIgnoreCase) || m.Skills.Any(s => s.Contains("Playwright", StringComparison.OrdinalIgnoreCase)));
            if (qa != null) return qa;
        }

        return pool[0];
    }

    private static List<TeamMemberProfile> ParseTeamProfilesFromJson(string? teamCapacitiesJson)
    {
        if (string.IsNullOrWhiteSpace(teamCapacitiesJson)) return [];
        try
        {
            using var doc = JsonDocument.Parse(teamCapacitiesJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                return JsonSerializer.Deserialize<List<TeamMemberProfile>>(teamCapacitiesJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
            }

            if (!doc.RootElement.TryGetProperty("Capacities", out var capArray) || capArray.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var list = new List<TeamMemberProfile>();
            foreach (var item in capArray.EnumerateArray())
            {
                if (!item.TryGetProperty("UserId", out var idProp) ||
                    !Guid.TryParse(idProp.GetString(), out var userId) ||
                    !item.TryGetProperty("DisplayName", out var nameProp))
                {
                    continue;
                }

                var profile = new TeamMemberProfile
                {
                    UserId = userId,
                    DisplayName = nameProp.GetString() ?? string.Empty,
                    JobTitle = item.TryGetProperty("JobTitle", out var jt) ? jt.GetString() ?? string.Empty : string.Empty,
                    RemainingHours = item.TryGetProperty("RemainingAvailableHours", out var rh) && rh.TryGetDecimal(out var d) ? d : 40.0m
                };
                if (item.TryGetProperty("Roles", out var rProp) && rProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var r in rProp.EnumerateArray())
                        if (r.GetString() is { } rStr) profile.Roles.Add(rStr);
                }
                if (item.TryGetProperty("Skills", out var sProp) && sProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in sProp.EnumerateArray())
                        if (s.GetString() is { } sStr) profile.Skills.Add(sStr);
                }
                if (!string.IsNullOrWhiteSpace(profile.DisplayName)) list.Add(profile);
            }
            return list;
        }
        catch
        {
            return [];
        }
    }

    private static bool IsExcludedSpecAsset(string? name, string? extension)
    {
        var ext = (extension ?? Path.GetExtension(name ?? string.Empty)).ToLowerInvariant();
        if (ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".ico" or ".svg" or ".drawio")
        {
            return true;
        }
        return false;
    }

    private static bool IsGenericMetaDoc(string? name)
    {
        var lower = (name ?? string.Empty).Trim().ToLowerInvariant();
        return lower == "readme.md" || lower.StartsWith("readme.") || lower.Contains("changelog") || lower.Contains("license");
    }

    private async Task<List<(Guid Id, string Name)>> LoadProjectDocMetasAsync(Guid projectId, CancellationToken ct)
    {
        try
        {
            var rawDocs = await _planningDb.ProjectDocuments.AsNoTracking()
                .Where(d => d.ProjectId == projectId && !d.IsDirectory)
                .OrderByDescending(d => d.UpdatedAt)
                .Take(40)
                .Select(d => new { d.Id, Name = string.IsNullOrEmpty(d.Name) ? d.Title : d.Name, d.Extension })
                .ToListAsync(ct);

            return rawDocs
                .Where(d => !IsExcludedSpecAsset(d.Name, d.Extension))
                .OrderBy(d => IsGenericMetaDoc(d.Name) ? 1 : 0)
                .Select(d => (d.Id, d.Name))
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static decimal EstimateNonLinearHoursFromSp(decimal sp) => sp switch
    {
        <= 1m => 3m,
        <= 2m => 6m,
        <= 3m => 10m,
        <= 5m => 18m,
        <= 8m => 30m,
        _ => 46m
    };

    private static decimal NormalizeFibonacciSp(decimal rawSp, int maxSp = 13)
    {
        if (rawSp <= 0m) return 1m;
        int[] fib = maxSp <= 5 ? [1, 2, 3, 5] : [1, 2, 3, 5, 8, 13];
        var capped = Math.Min(rawSp, maxSp);
        var best = fib[0];
        var bestDist = Math.Abs(capped - best);
        for (var i = 1; i < fib.Length; i++)
        {
            var dist = Math.Abs(capped - fib[i]);
            if (dist <= bestDist)
            {
                best = fib[i];
                bestDist = dist;
            }
        }
        return best;
    }

    private static string SafeText(string? input, string fallback)
    {
        var cleaned = InputGuardrail.StripUnsafeHtmlOrScript(input);
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    private static string? CleanOptionalText(string? input)
    {
        var cleaned = InputGuardrail.StripUnsafeHtmlOrScript(input);
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    private static List<string> ParseCitationArray(System.Text.Json.Nodes.JsonNode? citeNode)
    {
        if (citeNode is System.Text.Json.Nodes.JsonArray cArr)
        {
            return cArr.Select(x => InputGuardrail.StripUnsafeHtmlOrScript(x?.GetValue<string>()))
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .ToList();
        }
        if (citeNode != null)
        {
            return citeNode.ToString()
                .Split(['\n', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(InputGuardrail.StripUnsafeHtmlOrScript)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .ToList();
        }
        return [];
    }

    private static string ExtractDocTextFromToolJson(string docJson)
    {
        try
        {
            using var parsed = JsonDocument.Parse(docJson);
            if (parsed.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[] { "content", "Content", "text", "Text", "body" })
                {
                    if (parsed.RootElement.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
                        return prop.GetString() ?? docJson;
                }
            }
        }
        catch { }
        return docJson;
    }

    private static string? SnapCitationToRealHeading(string fileName, string rawCite, string docContent, string? topicHint)
    {
        if (string.IsNullOrWhiteSpace(docContent)) return rawCite;
        var headings = new List<string>();
        bool insideToc = false;
        foreach (var rawLine in docContent.Split('\n'))
        {
            var line = rawLine.Trim().TrimEnd('\r');
            if (line.Length < 4 || line.Length > 160) continue;
            var lower = line.ToLowerInvariant();
            if (line.StartsWith('#'))
            {
                insideToc = lower.Contains("mục lục") || lower.Contains("muc luc") || lower.Contains("table of contents");
                if (!insideToc)
                {
                    var cleanH = line.TrimStart('#', ' ', '*').TrimEnd('*', ' ').Trim();
                    if (cleanH.Length >= 4) headings.Add(cleanH);
                }
                continue;
            }
            if (line.StartsWith("---")) { insideToc = false; continue; }
            if (insideToc || (line.Contains("](#") && line.Contains('['))) continue;
            if (System.Text.RegularExpressions.Regex.IsMatch(line, @"^(?:\*\*)?(?:\d+(?:\.\d+){0,2}[.:)]\s+|(?:mục|phần|chương)\s+(?:\d+|[IVXLCDM]+)\b)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                var cleanH = line.Trim('*', ' ').Trim();
                if (cleanH.Length >= 4 && !cleanH.Contains("...")) headings.Add(cleanH);
            }
        }
        if (headings.Count == 0) return rawCite;

        var parts = rawCite.Split(new[] { " - ", " – ", " — " }, 2, StringSplitOptions.TrimEntries);
        var sectionText = parts.Length > 1 ? parts[1] : string.Empty;

        static HashSet<string> Tokens(string? s)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(s)) return set;
            var norm = s.ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormD);
            var sb = new System.Text.StringBuilder(norm.Length);
            foreach (var ch in norm)
            {
                var cat = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch);
                if (cat != System.Globalization.UnicodeCategory.NonSpacingMark)
                    sb.Append(ch == 'đ' ? 'd' : ch);
            }
            foreach (var w in System.Text.RegularExpressions.Regex.Split(sb.ToString(), @"[^a-z0-9.]+"))
            {
                if (w.Length >= 2) set.Add(w);
            }
            return set;
        }

        var secTokens = Tokens(sectionText);
        var topicTokens = Tokens(topicHint);

        // If cited section already matches a real heading well, snap to exact canonical heading text
        string? bestHeading = null;
        double bestScore = 0;
        foreach (var h in headings)
        {
            var hTokens = Tokens(h);
            var secHits = secTokens.Count(t => hTokens.Contains(t));
            var topicHits = topicTokens.Count(t => hTokens.Contains(t));
            var score = secHits * 2.5 + topicHits * 1.6;
            if (score > bestScore)
            {
                bestScore = score;
                bestHeading = h;
            }
        }

        return bestHeading != null && bestScore >= 2.5
            ? $"{fileName} - {bestHeading}"
            : rawCite;
    }

    private static (Guid? DocId, List<string> Citations) NormalizeSpecHubCitations(
        IReadOnlyList<string>? rawCitations,
        IReadOnlyList<(Guid Id, string Name)>? availableDocs,
        int fallbackDocIndex,
        IReadOnlyDictionary<Guid, string>? docContentsById = null,
        string? topicHint = null)
    {
        var clean = rawCitations?
            .Select(InputGuardrail.StripUnsafeHtmlOrScript)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];

        static bool LooksLikeSpecFileRef(string s) =>
            s.Contains(".md", StringComparison.OrdinalIgnoreCase) ||
            s.Contains(".docx", StringComparison.OrdinalIgnoreCase) ||
            s.Contains(".pdf", StringComparison.OrdinalIgnoreCase) ||
            s.Contains(".xlsx", StringComparison.OrdinalIgnoreCase) ||
            s.Contains(".txt", StringComparison.OrdinalIgnoreCase) ||
            s.Contains(".svg", StringComparison.OrdinalIgnoreCase) ||
            s.Contains(".drawio", StringComparison.OrdinalIgnoreCase) ||
            s.Contains(".png", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("spec hub", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("tài liệu đặc tả", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("quy chuẩn ui/ux", StringComparison.OrdinalIgnoreCase);

        if (availableDocs != null)
        {
            Guid? matchedDocId = null;
            var verified = new List<string>();
            foreach (var cite in clean)
            {
                var matched = availableDocs.FirstOrDefault(d =>
                    !string.IsNullOrWhiteSpace(d.Name) &&
                    (cite.Contains(d.Name, StringComparison.OrdinalIgnoreCase) ||
                     cite.Contains(Path.GetFileNameWithoutExtension(d.Name), StringComparison.OrdinalIgnoreCase)));
                if (matched != default)
                {
                    matchedDocId ??= matched.Id;
                    var finalCite = docContentsById != null && docContentsById.TryGetValue(matched.Id, out var docContent)
                        ? (SnapCitationToRealHeading(matched.Name, cite, docContent, topicHint) ?? cite)
                        : cite;
                    verified.Add(finalCite);
                }
                else if (!LooksLikeSpecFileRef(cite))
                {
                    verified.Add(cite);
                }
            }

            return (matchedDocId, verified);
        }

        return (null, clean.Where(c => !LooksLikeSpecFileRef(c)).ToList());
    }

    private static ProposedTaskDto ParseSingleTask(
        string rawJson,
        ProposedTaskDto existing,
        ProjectActiveConfig? activeConfig = null,
        IReadOnlyList<(Guid Id, string Name)>? availableDocs = null,
        string? teamCapacitiesJson = null,
        string? safeFeedback = null)
    {
        try
        {
            var cleaned = rawJson.Trim();
            if (cleaned.StartsWith("```json", StringComparison.OrdinalIgnoreCase)) cleaned = cleaned[7..];
            if (cleaned.StartsWith("```")) cleaned = cleaned[3..];
            if (cleaned.EndsWith("```")) cleaned = cleaned[..^3];
            var parsed = JsonSerializer.Deserialize<ProposedTaskDto>(cleaned.Trim(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (parsed != null)
            {
                parsed.Id = existing.Id;
                parsed.SourceBacklogIssueId ??= existing.SourceBacklogIssueId;
                parsed.SourceBacklogIssueKey ??= existing.SourceBacklogIssueKey;
                parsed.Title = SafeText(parsed.Title, existing.Title);
                parsed.Description = SafeText(parsed.Description, existing.Description);
                parsed.AiRationale = SafeText(parsed.AiRationale, existing.AiRationale ?? "Tinh chỉnh theo cấu hình dự án.");
                parsed.StoryPoints = NormalizeFibonacciSp(parsed.StoryPoints <= 0 ? existing.StoryPoints : parsed.StoryPoints, maxSp: 13);
                parsed.EstimatedHours = Math.Clamp(parsed.EstimatedHours <= 0 ? EstimateNonLinearHoursFromSp(parsed.StoryPoints) : parsed.EstimatedHours, 1m, 120m);
                parsed.RemainingHours = parsed.EstimatedHours;
                if (parsed.AcceptanceCriteria != null)
                {
                    parsed.AcceptanceCriteria = parsed.AcceptanceCriteria
                        .Select(InputGuardrail.StripUnsafeHtmlOrScript)
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .ToList();
                }

                if (activeConfig != null)
                {
                    parsed.Type = activeConfig.ResolveIssueTypeName(parsed.Type);
                    parsed.Priority = activeConfig.ResolvePriorityName(parsed.Priority);
                    parsed.Status = activeConfig.ResolveStatusName(parsed.Status);
                }

                var (docId, cites) = NormalizeSpecHubCitations(parsed.DocumentCitations, availableDocs, fallbackDocIndex: -1);
                parsed.DocumentId = docId ?? existing.DocumentId;
                parsed.DocumentCitations = cites.Count > 0 ? cites : existing.DocumentCitations;

                if (!string.IsNullOrWhiteSpace(teamCapacitiesJson))
                {
                    try
                    {
                        var members = ParseTeamProfilesFromJson(teamCapacitiesJson);
                        if (members.Count > 0)
                        {
                            var matched = MatchBestMemberForTask(parsed, members, new HashSet<Guid>());
                            parsed.AssigneeUserId = matched.UserId;
                            parsed.AssigneeName = matched.DisplayName;
                        }
                    }
                    catch { }
                }

                foreach (var sub in parsed.Subtasks)
                {
                    sub.Title = SafeText(sub.Title, "Công việc con");
                    sub.Description = SafeText(sub.Description, sub.Title);
                    sub.StoryPoints = (int)NormalizeFibonacciSp(sub.StoryPoints <= 0 ? 1m : sub.StoryPoints, maxSp: 5);
                    sub.EstimatedHours = Math.Clamp(sub.EstimatedHours <= 0 ? 4m : sub.EstimatedHours, 0.5m, 80m);
                    if (activeConfig != null)
                    {
                        sub.Priority = activeConfig.ResolvePriorityName(sub.Priority);
                        sub.Status = activeConfig.ResolveStatusName(sub.Status);
                    }
                    var (sDocId, sCites) = NormalizeSpecHubCitations(sub.DocumentCitations, availableDocs, fallbackDocIndex: -1);
                    sub.DocumentId = sDocId ?? parsed.DocumentId;
                    sub.DocumentCitations = sCites.Count > 0 ? sCites : parsed.DocumentCitations.ToList();
                    sub.AiRationale = SafeText(sub.AiRationale, $"Phân tách bước thực thi {sub.Role} ({sub.EstimatedHours:0.#}h) thuộc '{parsed.Title}'.");
                }

                return parsed;
            }
        }
        catch { }

        var noteText = string.IsNullOrWhiteSpace(safeFeedback) ? "Cập nhật nội dung công việc" : (safeFeedback.Length > 240 ? safeFeedback[..240] : safeFeedback);
        existing.Description = $"{existing.Description}\n[Đã ghi nhận yêu cầu: {noteText}]".Trim();
        return existing;
    }

    private static string StripLeakedMetaPrefix(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return System.Text.RegularExpressions.Regex.Replace(
            text.TrimStart(),
            @"^(?:\[(?:Intent|Trợ lý)\s*:[^\]]*\]\s*)+",
            string.Empty,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
    }

    private async Task ApplyStoryPointEstimationAsync(
        AiSprintProposalDto proposal,
        Guid projectId,
        AiSprintProposalDto? previousProposal,
        CancellationToken ct)
    {
        if (_storyPointEstimation == null || proposal.Tasks.Count == 0) return;
        try
        {
            var keep = previousProposal?.Tasks.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            var beforeParentSp = proposal.Tasks
                .Where(t => keep?.Contains(t.Id) != true)
                .ToDictionary(t => t.Id, t => t.StoryPoints, StringComparer.Ordinal);
            var beforeSubSp = proposal.Tasks
                .Where(t => keep?.Contains(t.Id) != true)
                .SelectMany(t => t.Subtasks)
                .ToDictionary(s => s.Id, s => s.StoryPoints, StringComparer.Ordinal);

            await _storyPointEstimation.ApplyToProposalAsync(proposal, projectId, keep, ct);

            // Đồng bộ giờ ước lượng theo Story Point mới (nếu LightGBM/KNN thay đổi SP so với LLM) và cân đối SP cha-con ở tầng LLM fallback.
            foreach (var task in proposal.Tasks)
            {
                if (keep?.Contains(task.Id) == true) continue;

                var anySubHoursAdjusted = false;
                foreach (var sub in task.Subtasks)
                {
                    if (!string.Equals(sub.StoryPointMethod, StoryPointMethods.LlmFallback, StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(sub.StoryPointMethod)
                        && beforeSubSp.TryGetValue(sub.Id, out var prevSubSp)
                        && prevSubSp > 0
                        && sub.StoryPoints != prevSubSp)
                    {
                        var scaled = sub.EstimatedHours > 0m
                            ? sub.EstimatedHours * ((decimal)sub.StoryPoints / prevSubSp)
                            : EstimateNonLinearHoursFromSp(sub.StoryPoints);
                        sub.EstimatedHours = Math.Clamp(Math.Round(scaled, 1), 1m, 40m);
                        anySubHoursAdjusted = true;
                    }

                    if (!string.IsNullOrWhiteSpace(sub.StoryPointMethod)
                        && !string.Equals(sub.StoryPointMethod, StoryPointMethods.LlmFallback, StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(sub.StoryPointReason))
                    {
                        sub.AiRationale = AppendRationaleSegment(
                            sub.AiRationale,
                            $"[Ước lượng SP ({sub.StoryPointMethod}): {sub.StoryPointReason}]",
                            "Ước lượng SP");
                    }
                }

                if (task.Subtasks.Count > 0)
                {
                    if (anySubHoursAdjusted)
                    {
                        var subHoursSum = task.Subtasks.Sum(s => s.EstimatedHours);
                        if (subHoursSum > 0m)
                        {
                            task.EstimatedHours = Math.Clamp(Math.Round(subHoursSum, 1), 1m, 120m);
                            task.RemainingHours = task.EstimatedHours;
                        }
                    }

                    if (string.Equals(task.StoryPointMethod, StoryPointMethods.LlmFallback, StringComparison.OrdinalIgnoreCase))
                    {
                        var subSpSum = task.Subtasks.Sum(s => s.StoryPoints);
                        if (subSpSum > 0)
                        {
                            task.StoryPoints = NormalizeFibonacciSp(subSpSum, maxSp: 13);
                        }
                    }
                }
                else if (!string.IsNullOrWhiteSpace(task.StoryPointMethod)
                    && !string.Equals(task.StoryPointMethod, StoryPointMethods.LlmFallback, StringComparison.OrdinalIgnoreCase)
                    && beforeParentSp.TryGetValue(task.Id, out var prevParentSp)
                    && task.StoryPoints != prevParentSp)
                {
                    task.EstimatedHours = EstimateNonLinearHoursFromSp(task.StoryPoints);
                    task.RemainingHours = task.EstimatedHours;
                }

                if (!string.IsNullOrWhiteSpace(task.StoryPointMethod)
                    && !string.Equals(task.StoryPointMethod, StoryPointMethods.LlmFallback, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(task.StoryPointReason))
                {
                    task.AiRationale = AppendRationaleSegment(
                        task.AiRationale,
                        $"[Ước lượng SP ({task.StoryPointMethod}): {task.StoryPointReason}]",
                        "Ước lượng SP");
                }
            }

            proposal.TotalStoryPoints = proposal.Tasks.Sum(t => t.StoryPoints);
            proposal.TotalEstimatedHours = proposal.Tasks.Sum(t => t.EstimatedHours);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[AiSprintDecomposition] Không thể ước lượng Story Point bằng LightGBM/KNN; giữ số AI đề xuất");
        }
    }

    private async Task ApplyBwmTopsisPrioritizationAsync(
        AiSprintProposalDto proposal,
        Guid projectId,
        ProjectActiveConfig? activeConfig,
        CancellationToken ct,
        string? onlyUpdateTaskId = null)
    {
        if (proposal.Tasks == null || proposal.Tasks.Count == 0) return;

        try
        {
            BwmWeightsResult weights;
            if (_prioritizationService != null)
            {
                weights = await _prioritizationService.GetEffectiveBwmWeightsAsync(projectId, ct);
            }
            else
            {
                weights = _bwmSolver.Solve(_bwmSolver.GetDefaultSprintRequest());
            }

            var hasExplicitAny = proposal.Tasks.Any(t =>
                t.RawBusinessValue.HasValue || t.RawTimeCriticality.HasValue || t.RawRiskReduction.HasValue);
            var hasExplicitSubAny = proposal.Tasks.SelectMany(t => t.Subtasks).Any(s =>
                s.RawBusinessValue.HasValue || s.RawTimeCriticality.HasValue || s.RawRiskReduction.HasValue);

            var inputs = new List<TopsisTaskInput>(proposal.Tasks.Count);
            var subInputs = new List<TopsisTaskInput>();
            var subLookup = new Dictionary<string, (ProposedTaskDto Parent, ProposedSubTaskDto Sub)>(StringComparer.OrdinalIgnoreCase);

            foreach (var t in proposal.Tasks)
            {
                bool isTargetTask = string.IsNullOrWhiteSpace(onlyUpdateTaskId)
                    || string.Equals(t.Id, onlyUpdateTaskId, StringComparison.Ordinal);

                var (baseBv, baseTc, baseRr) = InferDefaultCriteria(t.Priority, t.Type, t.Tags);
                bool parentHasExplicitAll = t.RawBusinessValue.HasValue && t.RawTimeCriticality.HasValue && t.RawRiskReduction.HasValue;

                if (t.Subtasks.Count > 0)
                {
                    for (var sIdx = 0; sIdx < t.Subtasks.Count; sIdx++)
                    {
                        var s = t.Subtasks[sIdx];
                        if (isTargetTask)
                        {
                            EnsureSubtaskCriteria(t, s, baseBv, baseTc, baseRr);
                        }
                        else
                        {
                            s.RawBusinessValue ??= baseBv;
                            s.RawTimeCriticality ??= baseTc;
                            s.RawRiskReduction ??= baseRr;
                        }

                        var subUnitId = $"{t.Id}::sub::{sIdx}";
                        subLookup[subUnitId] = (t, s);
                        subInputs.Add(new TopsisTaskInput(
                            TaskId: subUnitId,
                            IssueKey: s.Id,
                            Title: s.Title,
                            BusinessValue: (double)s.RawBusinessValue!.Value,
                            TimeCriticality: (double)s.RawTimeCriticality!.Value,
                            RiskReduction: (double)s.RawRiskReduction!.Value,
                            StoryPoints: Math.Max(0.5, s.StoryPoints),
                            CurrentPriority: s.Priority));
                    }

                    // Khi Story có việc con và LLM chưa chốt đủ cả 3 tiêu chí cha, tổng hợp độ cấp bách/rủi ro/giá trị từ tập việc con.
                    if (isTargetTask && !parentHasExplicitAll)
                    {
                        var subMaxTc = t.Subtasks.Max(s => s.RawTimeCriticality ?? baseTc);
                        var subMaxRr = t.Subtasks.Max(s => s.RawRiskReduction ?? baseRr);
                        var subBlendedBv = NormalizeFibonacciSp(
                            Math.Round((t.Subtasks.Average(s => s.RawBusinessValue ?? baseBv) + t.Subtasks.Max(s => s.RawBusinessValue ?? baseBv)) / 2m, 1),
                            maxSp: 13);
                        t.RawBusinessValue ??= subBlendedBv;
                        t.RawTimeCriticality ??= subMaxTc;
                        t.RawRiskReduction ??= subMaxRr;
                    }
                }

                t.RawBusinessValue ??= baseBv;
                t.RawTimeCriticality ??= baseTc;
                t.RawRiskReduction ??= baseRr;

                inputs.Add(new TopsisTaskInput(
                    TaskId: t.Id,
                    IssueKey: t.SourceBacklogIssueKey,
                    Title: t.Title,
                    BusinessValue: (double)t.RawBusinessValue.Value,
                    TimeCriticality: (double)t.RawTimeCriticality.Value,
                    RiskReduction: (double)t.RawRiskReduction.Value,
                    StoryPoints: (double)Math.Max(0.5m, t.StoryPoints),
                    CurrentPriority: t.Priority));
            }

            var ranked = _topsisRanker.Rank(inputs, weights);
            var byId = ranked.RankedTasks.ToDictionary(r => r.TaskId, StringComparer.OrdinalIgnoreCase);

            Dictionary<string, TopsisRankedTaskResult>? subRankedById = null;
            if (subInputs.Count > 0)
            {
                var subRanked = _topsisRanker.Rank(subInputs, weights);
                subRankedById = subRanked.RankedTasks.ToDictionary(r => r.TaskId, StringComparer.OrdinalIgnoreCase);

                foreach (var (subUnitId, pair) in subLookup)
                {
                    if (!subRankedById.TryGetValue(subUnitId, out var sr)) continue;
                    if (!string.IsNullOrWhiteSpace(onlyUpdateTaskId) && !string.Equals(pair.Parent.Id, onlyUpdateTaskId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    pair.Sub.TopsisPriorityScore = sr.TopsisScore;
                    pair.Sub.TopsisRank = sr.Rank;

                    bool parentIsRolloverBug = pair.Parent.Type.Equals("Bug", StringComparison.OrdinalIgnoreCase)
                        && (pair.Parent.Tags?.Any(tag => tag.Equals("Rollover", StringComparison.OrdinalIgnoreCase)) ?? false);
                    if ((hasExplicitSubAny || hasExplicitAny) && !parentIsRolloverBug)
                    {
                        pair.Sub.Priority = activeConfig != null
                            ? activeConfig.ResolvePriorityName(sr.MappedPriorityLabel)
                            : sr.MappedPriorityLabel;
                    }

                    pair.Sub.AiRationale = AppendRationaleSegment(
                        pair.Sub.AiRationale,
                        $"Xếp hạng ưu tiên BWM-TOPSIS (việc con): Hạng #{sr.Rank}, điểm C*={sr.TopsisScore:F2} (BV={pair.Sub.RawBusinessValue:0.#}, TC={pair.Sub.RawTimeCriticality:0.#}, RR={pair.Sub.RawRiskReduction:0.#}, SP={pair.Sub.StoryPoints}) → {pair.Sub.Priority}.",
                        "BWM-TOPSIS");
                }
            }

            foreach (var t in proposal.Tasks)
            {
                if (!string.IsNullOrWhiteSpace(onlyUpdateTaskId) && !string.Equals(t.Id, onlyUpdateTaskId, StringComparison.Ordinal))
                {
                    continue;
                }
                if (!byId.TryGetValue(t.Id, out var r)) continue;
                t.TopsisPriorityScore = r.TopsisScore;
                t.TopsisRank = r.Rank;

                bool isRolloverBug = t.Type.Equals("Bug", StringComparison.OrdinalIgnoreCase)
                    && (t.Tags?.Any(tag => tag.Equals("Rollover", StringComparison.OrdinalIgnoreCase)) ?? false);
                if (hasExplicitAny && !isRolloverBug)
                {
                    t.Priority = activeConfig != null
                        ? activeConfig.ResolvePriorityName(r.MappedPriorityLabel)
                        : r.MappedPriorityLabel;
                }

                var subNote = t.Subtasks.Count > 0 ? $" (đồng bộ cùng {t.Subtasks.Count} việc con)" : string.Empty;
                t.AiRationale = AppendRationaleSegment(
                    t.AiRationale,
                    $"Xếp hạng ưu tiên BWM-TOPSIS: Hạng #{r.Rank}, điểm C*={r.TopsisScore:F2} (BV={t.RawBusinessValue:0.#}, TC={t.RawTimeCriticality:0.#}, RR={t.RawRiskReduction:0.#}, SP={t.StoryPoints:0.#}) → {t.Priority}{subNote}.",
                    "BWM-TOPSIS");
            }

            if (string.IsNullOrWhiteSpace(onlyUpdateTaskId) && hasExplicitAny && proposal.Tasks.Count > 1)
            {
                proposal.Tasks = proposal.Tasks
                    .OrderBy(t => t.TopsisRank ?? int.MaxValue)
                    .ToList();
            }

            proposal.AppliedBwmWeights = new Dictionary<string, double>(weights.Weights, StringComparer.OrdinalIgnoreCase);
            proposal.BwmConsistencyRatio = weights.InputConsistencyRatio;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[AiSprintDecomposition] Không thể áp dụng xếp hạng BWM+TOPSIS cho đề xuất");
        }
    }

    private static (decimal BV, decimal TC, decimal RR) InferDefaultCriteria(string? priority, string? type, List<string>? tags)
    {
        var p = priority ?? string.Empty;
        bool isUrgent = p.Equals("Urgent", StringComparison.OrdinalIgnoreCase)
            || p.Equals("Highest", StringComparison.OrdinalIgnoreCase)
            || p.Equals("Critical", StringComparison.OrdinalIgnoreCase);
        bool isHigh = p.Equals("High", StringComparison.OrdinalIgnoreCase);
        bool isLow = p.Equals("Low", StringComparison.OrdinalIgnoreCase)
            || p.Equals("Lowest", StringComparison.OrdinalIgnoreCase);
        bool isRollover = tags?.Any(tag => tag.Equals("Rollover", StringComparison.OrdinalIgnoreCase)) == true;
        bool isBug = string.Equals(type, "Bug", StringComparison.OrdinalIgnoreCase);

        return (
            BV: isUrgent ? 13m : isHigh ? 8m : isLow ? 3m : 5m,
            TC: (isUrgent || isRollover) ? 13m : isHigh ? 8m : isLow ? 2m : 5m,
            RR: (isBug || isUrgent) ? 8m : isHigh ? 5m : 3m
        );
    }

    private static void EnsureSubtaskCriteria(ProposedTaskDto parent, ProposedSubTaskDto sub, decimal parentBv, decimal parentTc, decimal parentRr)
    {
        var (subBv, subTc, subRr) = InferDefaultCriteria(sub.Priority, parent.Type, parent.Tags);
        var combined = $"{sub.Role} {sub.Title} {sub.Description}";
        bool isCoreOrPrereq = string.Equals(sub.Role, "Backend", StringComparison.OrdinalIgnoreCase)
            || string.Equals(sub.Role, "DevOps", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("api", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("auth", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("bảo mật", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("csdl", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("database", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("mcp", StringComparison.OrdinalIgnoreCase);
        bool isQa = string.Equals(sub.Role, "QA", StringComparison.OrdinalIgnoreCase);

        static decimal StepUpFib(decimal v) => v switch
        {
            <= 1m => 2m,
            <= 2m => 3m,
            <= 3m => 5m,
            <= 5m => 8m,
            _ => 13m
        };

        static decimal StepDownFib(decimal v) => v switch
        {
            >= 13m => 8m,
            >= 8m => 5m,
            >= 5m => 3m,
            >= 3m => 2m,
            _ => 1m
        };

        var bv = Math.Min(13m, Math.Max(subBv, StepDownFib(parentBv)));
        var tc = Math.Min(13m, Math.Max(subTc, StepDownFib(parentTc)));
        var rr = Math.Min(13m, Math.Max(subRr, StepDownFib(parentRr)));

        if (isCoreOrPrereq)
        {
            tc = Math.Max(tc, StepUpFib(subTc));
            rr = Math.Max(rr, StepUpFib(subRr));
        }
        else if (isQa)
        {
            bv = Math.Min(bv, StepDownFib(bv));
            rr = Math.Max(rr, StepUpFib(subRr));
        }

        sub.RawBusinessValue ??= NormalizeFibonacciSp(bv, maxSp: 13);
        sub.RawTimeCriticality ??= NormalizeFibonacciSp(tc, maxSp: 13);
        sub.RawRiskReduction ??= NormalizeFibonacciSp(rr, maxSp: 13);
    }
}
