using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DeliveryIntelligence.Application.Dto;
using DeliveryIntelligence.Application.IServices;
using DeliveryIntelligence.Application.Services;
using DeliveryIntelligence.Domain.Entities;
using DeliveryIntelligence.Domain.UseCases;
using DeliveryIntelligence.Infrastructure;
using IdentityExperience.Application.Dto;
using IdentityExperience.Application.IServices;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Planning.Domain.Entities;
using Planning.Infrastructure;
using ProjectMgmt.IdentityAccess.Contracts;
using ProjectMgmt.Solution.Realtime;
using ProjectMgmt.Solution.Security;

namespace ProjectMgmt.Solution.Controllers;

public sealed class WorkItemRequest
{
    public Guid? Id { get; set; }
    [Required, StringLength(500, MinimumLength = 1)] public string Title { get; set; } = "";
    [StringLength(100000)] public string? Description { get; set; }
    public string StatusName { get; set; } = "To Do";
    public string IssueType { get; set; } = "Task";
    public string Priority { get; set; } = "Medium";
    [Range(0, 9999)] public decimal StoryPoints { get; set; }
    public Guid? ParentId { get; set; }
    public Guid? EpicId { get; set; }
    public string? EpicName { get; set; }
    public string? SprintId { get; set; }
    public Guid? AssigneeId { get; set; }
    public string? AssigneeName { get; set; }
    public decimal? EstimatedHours { get; set; }
    public decimal? RemainingHours { get; set; }
    public bool? IsBlocked { get; set; }
    public string? BlockReason { get; set; }
    [Required, MaxLength(30)] public List<string> Labels { get; set; } = [];
}

public sealed class SprintRequest
{
    public Guid? Id { get; set; }
    [Required, StringLength(150, MinimumLength = 1)] public string Name { get; set; } = "";
    [StringLength(1000)] public string? Goal { get; set; }
    public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    [Required, RegularExpression("^(future|active|completed)$")] public string Status { get; set; } = "future";
}

[Route("api")]
public sealed class WorkItemsController(
    DeliveryIntelligenceDbContext delivery,
    PlanningDbContext planning,
    IUserLookupService userLookup,
    IssueHistoryRecorder historyRecorder,
    IPermissionEvaluator permissionEvaluator,
    ProjectAccess access,
    ISkillCatalogReader? skillCatalog = null) : ApiControllerBase
{
    private ObjectResult Denied() => StatusCode(403, new { message = "Bạn không có quyền thực hiện thao tác này.", code = "PROJECT_PERMISSION_DENIED" });
    private BadRequestObjectResult Invalid(string message) => BadRequest(new { message });

    private static readonly string[] WorkspacePermissionCodes =
    [
        "project.read",
        "project.update",
        "project.admin",
        "project.settings.manage",
        "sprint.create",
        "sprint.start",
        "sprint.close",
        "issue.create",
        "issue.update",
        "issue.delete",
        "issue.transition",
        "issue.assign",
        "backlog.rank",
        "workflow.manage"
    ];

    [HttpGet("projects/{projectId:guid}/workspace")]
    public async Task<IActionResult> Workspace(Guid projectId)
    {
        if (!await access.AllowsAsync(projectId)) return Denied();
        var issues = await delivery.Issues.AsNoTracking().Where(i => i.ProjectId == projectId && !i.IsDeleted).OrderBy(i => i.RankOrder).ToListAsync();
        var views = await Views(issues);
        var sprints = await planning.Sprints.AsNoTracking().Where(s => s.ProjectId == projectId).OrderBy(s => s.OrderIndex).ToListAsync();
        var statuses = await planning.WorkflowStatuses.AsNoTracking().Where(s => s.ProjectId == projectId).OrderBy(s => s.OrderIndex).ToListAsync();
        var defaultBoard = await planning.Boards.AsNoTracking()
            .Where(b => b.ProjectId == projectId)
            .OrderByDescending(b => b.IsDefault)
            .ThenBy(b => b.CreatedAt)
            .FirstOrDefaultAsync();
        var boardColumns = defaultBoard != null
            ? await planning.BoardColumns.AsNoTracking()
                .Where(c => c.BoardId == defaultBoard.Id)
                .OrderBy(c => c.OrderIndex)
                .Select(c => new { c.Id, c.BoardId, c.StatusId, statusName = c.Name, c.Name, c.OrderIndex, c.WipLimit })
                .ToListAsync()
            : [];
        var myPermissions = new List<string>(WorkspacePermissionCodes.Length);
        foreach (var code in WorkspacePermissionCodes)
        {
            if (await access.AllowsAsync(projectId, code))
            {
                myPermissions.Add(code);
            }
        }
        return Ok(new { workItems = views, sprints = sprints.Select(s => SprintView(s, issues)), statuses, boardColumns, myPermissions,
            epics = issues.Where(i => views.Any(v => v.Id == i.Id && v.IssueType == "Epic")).Select(i => new { i.Id, name = i.Title, key = views.First(v => v.Id == i.Id).IssueKey, color = "indigo", i.Description, status = views.First(v => v.Id == i.Id).StatusName }) });
    }

    [HttpGet("issues/{id:guid}")]
    public async Task<IActionResult> GetIssue(Guid id)
    {
        var issue = await delivery.Issues.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id && !i.IsDeleted);
        if (issue is null) return NotFound();
        if (!await access.AllowsAsync(issue.ProjectId)) return Denied();
        return Ok((await Views([issue])).Single());
    }

    public sealed class IssueOrderRequest { [Required, MinLength(1), MaxLength(2000)] public List<Guid> OrderedIds { get; set; } = []; }
    [HttpPut("projects/{projectId:guid}/issues/order")]
    public async Task<IActionResult> Reorder(Guid projectId, IssueOrderRequest request)
    {
        if (!await access.AllowsAsync(projectId, "backlog.rank")) return Denied();
        if (request.OrderedIds.Distinct().Count() != request.OrderedIds.Count) return Invalid("Danh sách thứ tự bị trùng.");
        var issues = await delivery.Issues.Where(i => i.ProjectId == projectId && !i.IsDeleted && request.OrderedIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id);
        if (issues.Count != request.OrderedIds.Count) return Invalid("Công việc không thuộc dự án.");
        for (var index = 0; index < request.OrderedIds.Count; index++) issues[request.OrderedIds[index]].RankOrder = index + 1;
        await delivery.SaveChangesAsync(); return NoContent();
    }

    [HttpPost("projects/{projectId:guid}/issues")]
    public Task<IActionResult> Create(Guid projectId, WorkItemRequest request) => Save(projectId, null, request);

    [HttpPut("issues/{id:guid}")]
    public async Task<IActionResult> Update(Guid id, WorkItemRequest request)
    {
        var issue = await delivery.Issues.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id && !i.IsDeleted);
        return issue is null ? NotFound() : await Save(issue.ProjectId, id, request);
    }

    // TODO(C/B): tạo Issue và đổi trạng thái vẫn chạy luồng cũ cho tới khi Planning bàn giao IIssueNumberGenerator
    // và IWorkflowValidationService; khi đó chuyển sang IIssueCreationService và use case transition của module C.
    private Task<IActionResult> Save(Guid projectId, Guid? id, WorkItemRequest request) =>
        delivery.Database.CreateExecutionStrategy().ExecuteAsync(() => SaveCore(projectId, id, request));

    private async Task<IActionResult> SaveCore(Guid projectId, Guid? id, WorkItemRequest request)
    {
        delivery.ChangeTracker.Clear();
        if (!await access.AllowsAsync(projectId, id.HasValue ? "issue.update" : "issue.create")) return Denied();
        if (request.Id == Guid.Empty) return Invalid("Mã công việc không hợp lệ.");
        if (string.IsNullOrWhiteSpace(request.Title)) return Invalid("Tiêu đề không được để trống.");
        var issue = id.HasValue ? await delivery.Issues.SingleAsync(i => i.Id == id) : new Issue { Id = request.Id ?? Guid.NewGuid(), ProjectId = projectId, ReporterId = access.UserId, CreatedAt = DateTime.UtcNow };
        if (!id.HasValue && await delivery.Issues.AnyAsync(i => i.Id == issue.Id)) return Conflict(new { message = "Mã công việc đã tồn tại." });
        var type = await planning.IssueTypes.SingleOrDefaultAsync(t => t.ProjectId == projectId && t.Name == request.IssueType);
        if (type is null && request.IssueType == "Sub-task") type = await planning.IssueTypes.FirstOrDefaultAsync(t => t.ProjectId == projectId && t.IsSubtask);
        var status = await planning.WorkflowStatuses.FirstOrDefaultAsync(s => s.ProjectId == projectId && (s.Name == request.StatusName || (request.StatusName == "Code Review" && s.Name == "In Review") || (request.StatusName == "In Review" && s.Name == "Code Review")));
        if (status is null && !id.HasValue)
        {
            status = await planning.WorkflowStatuses
                .Where(s => s.ProjectId == projectId)
                .OrderByDescending(s => s.IsInitial)
                .ThenBy(s => s.OrderIndex)
                .FirstOrDefaultAsync();
        }
        if (type is null || status is null) return Invalid("Loại công việc hoặc trạng thái không thuộc dự án.");
        if (type.IsSubtask != request.ParentId.HasValue) return Invalid("Subtask phải có công việc cha; các loại khác không dùng ParentId.");
        if (request.ParentId.HasValue)
        {
            var parent = await delivery.Issues.AsNoTracking().SingleOrDefaultAsync(i => i.Id == request.ParentId && i.ProjectId == projectId && !i.IsDeleted);
            if (parent is null || parent.Id == issue.Id || parent.ParentId.HasValue) return Invalid("Công việc cha không hợp lệ.");
        }
        Guid? sprintId = Guid.TryParse(request.SprintId, out var parsedSprint) ? parsedSprint : null;
        if (sprintId.HasValue && !await planning.Sprints.AnyAsync(s => s.Id == sprintId && s.ProjectId == projectId && (s.Status != "Completed" || s.Id == issue.SprintId))) return Invalid("Sprint không hợp lệ hoặc đã hoàn thành.");
        Guid? epicId = request.EpicId;
        if (!epicId.HasValue && !string.IsNullOrWhiteSpace(request.EpicName)) epicId = await delivery.Issues.Where(i => i.ProjectId == projectId && !i.IsDeleted && i.Title == request.EpicName).Select(i => (Guid?)i.Id).FirstOrDefaultAsync();
        if (epicId.HasValue)
        {
            var epic = await delivery.Issues.AsNoTracking().SingleOrDefaultAsync(i => i.Id == epicId && i.ProjectId == projectId && !i.IsDeleted);
            if (epic is null || epic.Id == issue.Id || !await planning.IssueTypes.AnyAsync(t => t.Id == epic.IssueTypeId && t.Name == "Epic")) return Invalid("Epic không hợp lệ.");
        }
        Guid? assignee = request.AssigneeId;
        if (!string.IsNullOrWhiteSpace(request.AssigneeName))
        {
            var allUsers = await userLookup.GetAllActiveDisplayInfoAsync();
            var userById = allUsers.ToDictionary(u => u.UserId);
            if (!assignee.HasValue || !allUsers.Any(p => p.UserId == assignee && p.DisplayName == request.AssigneeName))
            {
                var resolved = Services.Ai.AiSprintCommitCoordinator.ResolveAssigneeId(
                    assignee,
                    request.AssigneeName,
                    userById,
                    allUsers);
                if (!resolved.HasValue) return Invalid("Chọn người xử lý bằng tài khoản thành viên hợp lệ.");
                assignee = resolved.Value;
            }
        }
        else assignee = null;
        if (assignee.HasValue && !await accessFor(assignee.Value, projectId)) return Invalid("Người xử lý chưa là thành viên dự án.");
        var changingStatus = id.HasValue && issue.StatusId != status.Id;
        if (changingStatus)
        {
            if (!await access.AllowsAsync(projectId, "issue.transition")) return Denied();
            var transition = await planning.WorkflowTransitions.SingleOrDefaultAsync(t => t.ProjectId == projectId && t.FromStatusId == issue.StatusId && t.ToStatusId == status.Id);
            if (transition is null)
            {
                var isProjectAdmin = await access.AllowsAsync(projectId, "project.admin") || await access.AllowsAsync(projectId, "workflow.manage");
                if (!isProjectAdmin) return Invalid("Workflow không cho phép chuyển trạng thái này.");
            }
            else if (!string.IsNullOrWhiteSpace(transition.RequiredPermissionCode) && !await access.AllowsAsync(projectId, transition.RequiredPermissionCode)) return Denied();
        }
        if (issue.AssigneeId != assignee && (id.HasValue || assignee != access.UserId) && !await access.AllowsAsync(projectId, "issue.assign")) return Denied();
        var priorityName = request.Priority == "Urgent" ? "Highest" : request.Priority;
        var priority = await planning.Priorities.AsNoTracking()
            .Where(p => p.ProjectId == projectId && (p.Name == request.Priority || p.Name == priorityName || p.Id.ToString() == request.Priority))
            .FirstOrDefaultAsync();

        priority ??= await planning.Priorities.AsNoTracking()
            .Where(p => p.ProjectId == null && (p.Name == request.Priority || p.Name == priorityName || p.Id.ToString() == request.Priority))
            .FirstOrDefaultAsync();

        priority ??= await planning.Priorities.AsNoTracking()
            .Where(p => p.Name == request.Priority || p.Name == priorityName)
            .FirstOrDefaultAsync();

        priority ??= await planning.Priorities.AsNoTracking()
            .Where(p => p.ProjectId == projectId || p.ProjectId == null)
            .OrderBy(p => p.Level)
            .FirstOrDefaultAsync();

        if (priority is null) return Invalid("Độ ưu tiên không hợp lệ.");
        if (request.Labels.Count > 30 || request.Labels.Any(l => string.IsNullOrWhiteSpace(l) || l.Length > 100)) return Invalid("Nhãn không hợp lệ.");
        var previousStatus = issue.StatusId;
        var previousAssignee = issue.AssigneeId;
        var previousCategory = changingStatus ? await planning.WorkflowStatuses.Where(s => s.Id == previousStatus).Select(s => s.Category).SingleAsync() : null;
        await using var transaction = await delivery.Database.BeginTransactionAsync();
        if (!id.HasValue)
        {
            await delivery.Database.ExecuteSqlInterpolatedAsync($"UPDATE `Project` SET `IssueCounter` = `IssueCounter` + 1 WHERE `Id` = {projectId}");
            issue.IssueNumber = await delivery.Database.SqlQuery<int>($"SELECT `IssueCounter` AS `Value` FROM `Project` WHERE `Id` = {projectId}").SingleAsync();
            issue.RankOrder = issue.IssueNumber;
            delivery.Issues.Add(issue);
        }
        issue.Title = request.Title.Trim(); issue.Description = request.Description; issue.StoryPoints = request.StoryPoints;
        issue.StatusId = status.Id; issue.IssueTypeId = type.Id; issue.PriorityId = priority.Id;
        issue.ParentId = request.ParentId; issue.EpicId = epicId; issue.SprintId = sprintId; issue.AssigneeId = assignee; issue.UpdatedAt = DateTime.UtcNow;
        if (request.EstimatedHours.HasValue) issue.EstimatedHours = request.EstimatedHours.Value;
        if (request.RemainingHours.HasValue) issue.RemainingHours = request.RemainingHours.Value;
        if (request.IsBlocked.HasValue)
        {
            issue.IsBlocked = request.IsBlocked.Value;
            issue.BlockReason = request.IsBlocked.Value ? request.BlockReason : null;
            issue.BlockedAt = request.IsBlocked.Value ? (issue.BlockedAt ?? DateTime.UtcNow) : null;
        }
        var changedAt = DateTime.UtcNow;
        IssueStatusRules.Apply(issue, status.IsDone || string.Equals(status.Category, "Done", StringComparison.OrdinalIgnoreCase), status.IsActiveWork || string.Equals(status.Category, "InProgress", StringComparison.OrdinalIgnoreCase), changedAt);
        delivery.ActivityLogs.Add(new ActivityLog { Id = Guid.NewGuid(), IssueId = issue.Id, UserId = access.UserId, Action = id.HasValue ? "Updated" : "Created", FieldName = changingStatus ? "Status" : null, OldValue = changingStatus ? previousCategory : null, NewValue = changingStatus ? status.Name : null, Source = "User", CreatedAt = DateTime.UtcNow });
        if (!id.HasValue) await historyRecorder.RecordStatusAsync(issue, null, null, status.Id, status.Category, access.UserId, changedAt);
        else if (changingStatus) await historyRecorder.RecordStatusAsync(issue, previousStatus, previousCategory, status.Id, status.Category, access.UserId, changedAt);
        await historyRecorder.RecordAssignmentAsync(issue, id.HasValue ? previousAssignee : null, assignee, access.UserId, changedAt);
        await delivery.SaveChangesAsync();
        var links = await delivery.IssueLabels.Where(l => l.IssueId == issue.Id).ToListAsync();
        var requestedLabels = request.Labels.Select(l => l.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var existingNames = await delivery.Labels.Where(l => links.Select(link => link.LabelId).Contains(l.Id)).ToDictionaryAsync(l => l.Id, l => l.Name);
        delivery.IssueLabels.RemoveRange(links.Where(link => !requestedLabels.Contains(existingNames[link.LabelId], StringComparer.OrdinalIgnoreCase)));
        foreach (var name in requestedLabels)
        {
            var label = await delivery.Labels.SingleOrDefaultAsync(l => l.ProjectId == projectId && l.Name == name);
            if (label is null) { label = new Label { Id = Guid.NewGuid(), ProjectId = projectId, Name = name, ColorHex = "#DFE1E6" }; delivery.Labels.Add(label); }
            if (!links.Any(link => link.LabelId == label.Id)) delivery.IssueLabels.Add(new IssueLabel { IssueId = issue.Id, LabelId = label.Id });
        }
        await delivery.SaveChangesAsync();
        if (issue.ParentId.HasValue)
        {
            await SyncParentStatusFromSubtasksAsync(issue.ParentId.Value, projectId, changedAt);
        }
        await transaction.CommitAsync();
        return Ok((await Views([issue])).Single());
    }

    /// <summary>
    /// Đồng bộ tự động trạng thái công việc cha (Story/Task) từ tập việc con (Sub-task):
    /// - Tất cả việc con Done -> cha tự chuyển Done.
    /// - Có việc con đang thực thi hoặc pha trộn Done/To Do -> cha tự chuyển In Progress.
    /// - Tất cả việc con quay lại To Do khi cha đang Done -> cha mở lại về Initial (To Do).
    /// </summary>
    private async Task SyncParentStatusFromSubtasksAsync(Guid parentId, Guid projectId, DateTime changedAt)
    {
        var parent = await delivery.Issues.SingleOrDefaultAsync(i => i.Id == parentId && i.ProjectId == projectId && !i.IsDeleted);
        if (parent is null) return;

        var siblingStatusIds = await delivery.Issues.AsNoTracking()
            .Where(i => i.ParentId == parentId && i.ProjectId == projectId && !i.IsDeleted)
            .Select(i => i.StatusId)
            .ToListAsync();
        if (siblingStatusIds.Count == 0) return;

        var allStatuses = await planning.WorkflowStatuses.AsNoTracking()
            .Where(s => s.ProjectId == projectId)
            .OrderBy(s => s.OrderIndex)
            .ToListAsync();
        if (allStatuses.Count == 0) return;

        var statusById = allStatuses.ToDictionary(s => s.Id);
        bool IsDoneStatus(WorkflowStatus s) => s.IsDone || string.Equals(s.Category, "Done", StringComparison.OrdinalIgnoreCase);
        bool IsActiveStatus(WorkflowStatus s) => s.IsActiveWork || string.Equals(s.Category, "InProgress", StringComparison.OrdinalIgnoreCase);

        var doneCount = siblingStatusIds.Count(sid => statusById.TryGetValue(sid, out var st) && IsDoneStatus(st));
        var activeCount = siblingStatusIds.Count(sid => statusById.TryGetValue(sid, out var st) && IsActiveStatus(st));
        var allDone = doneCount == siblingStatusIds.Count;
        var allTodo = doneCount == 0 && activeCount == 0;

        statusById.TryGetValue(parent.StatusId, out var currentParentStatus);
        var parentIsDone = currentParentStatus != null && IsDoneStatus(currentParentStatus);
        var parentIsInitial = currentParentStatus != null && !IsDoneStatus(currentParentStatus) && !IsActiveStatus(currentParentStatus);

        WorkflowStatus? targetParentStatus = null;
        string? autoReason = null;

        if (allDone && !parentIsDone)
        {
            targetParentStatus = allStatuses.FirstOrDefault(IsDoneStatus);
            autoReason = $"Tự động hoàn thành do tất cả {siblingStatusIds.Count} việc con đã Done";
        }
        else if (!allDone && !allTodo && (parentIsDone || parentIsInitial))
        {
            targetParentStatus = allStatuses.FirstOrDefault(IsActiveStatus);
            autoReason = parentIsDone
                ? "Tự động mở lại sang Đang thực thi do vẫn còn việc con chưa hoàn thành"
                : "Tự động chuyển sang Đang thực thi do có việc con đã bắt đầu";
        }
        else if (allTodo && parentIsDone)
        {
            targetParentStatus = allStatuses.FirstOrDefault(s => s.IsInitial) ?? allStatuses.FirstOrDefault();
            autoReason = "Tự động mở lại về trạng thái khởi tạo do toàn bộ việc con ở trạng thái chờ";
        }

        if (targetParentStatus is null || targetParentStatus.Id == parent.StatusId) return;

        var prevStatusId = parent.StatusId;
        var prevCategory = currentParentStatus?.Category;
        parent.StatusId = targetParentStatus.Id;
        IssueStatusRules.Apply(parent, IsDoneStatus(targetParentStatus), IsActiveStatus(targetParentStatus), changedAt);
        delivery.ActivityLogs.Add(new ActivityLog
        {
            Id = Guid.NewGuid(),
            IssueId = parent.Id,
            UserId = access.UserId,
            Action = "AutoStatusRollup",
            FieldName = "Status",
            OldValue = currentParentStatus?.Name,
            NewValue = string.IsNullOrWhiteSpace(autoReason) ? targetParentStatus.Name : $"{targetParentStatus.Name} ({autoReason})",
            Source = "System",
            CreatedAt = changedAt
        });
        await historyRecorder.RecordStatusAsync(parent, prevStatusId, prevCategory, targetParentStatus.Id, targetParentStatus.Category, access.UserId, changedAt);
        await delivery.SaveChangesAsync();
    }

    private Task<bool> accessFor(Guid userId, Guid projectId) => permissionEvaluator.IsProjectMemberAsync(userId, projectId);

    [HttpDelete("issues/{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, [FromServices] IIssueTrackingService issues)
    {
        var issue = await issues.GetAsync(id);
        if (issue.IsFailure) return NotFound();
        if (!await access.AllowsAsync(issue.Value.ProjectId, "issue.delete")) return Denied();
        var deleted = await issues.DeleteAsync(id, access.UserId);
        return deleted.IsSuccess ? NoContent() : NotFound();
    }

    public sealed class CommentRequest
    {
        [Required, StringLength(20000, MinimumLength = 1)] public string Content { get; set; } = "";
        public Guid? ParentCommentId { get; set; }
        [MaxLength(20)] public List<Guid> MentionedUserIds { get; set; } = [];
    }

    [HttpPost("issues/{id:guid}/comments")]
    public async Task<IActionResult> AddComment(
        Guid id,
        CommentRequest request,
        [FromServices] IIssueCollaborationService collaboration,
        [FromServices] INotificationServices notifications,
        [FromServices] IHubContext<NotificationHub> hub)
    {
        var issue = await delivery.Issues.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id && !i.IsDeleted);
        if (issue is null) return NotFound();
        if (!await access.AllowsAsync(issue.ProjectId, "issue.update")) return Denied();
        var added = await collaboration.AddCommentAsync(id, new CreateCommentDto
        {
            Content = request.Content, ParentCommentId = request.ParentCommentId, MentionedUserIds = request.MentionedUserIds
        }, access.UserId);
        if (added.IsFailure) return Invalid(added.Error.Description);

        var workItemViews = await Views([issue]);
        var workItemView = workItemViews.Single();

        // 1. Tên người bình luận
        var commenter = await userLookup.GetDisplayInfoAsync(access.UserId);
        var commenterName = commenter?.DisplayName ?? "Một thành viên";

        // 2. Danh sách người nhận thông báo: Người được gán (Assignee), Người tạo (Reporter), Người được nhắc (@mentions)
        var recipients = new HashSet<Guid>();
        if (issue.AssigneeId.HasValue && issue.AssigneeId.Value != Guid.Empty && issue.AssigneeId.Value != access.UserId)
        {
            recipients.Add(issue.AssigneeId.Value);
        }
        if (issue.ReporterId != Guid.Empty && issue.ReporterId != access.UserId)
        {
            recipients.Add(issue.ReporterId);
        }
        if (request.MentionedUserIds != null)
        {
            foreach (var mId in request.MentionedUserIds)
            {
                if (mId != Guid.Empty && mId != access.UserId)
                {
                    recipients.Add(mId);
                }
            }
        }

        // Tự động quét thêm các @mentions trong nội dung bình luận nếu có
        if (request.Content.Contains('@'))
        {
            try
            {
                var allActiveUsers = await userLookup.GetAllActiveDisplayInfoAsync();
                foreach (var u in allActiveUsers)
                {
                    if (!string.IsNullOrWhiteSpace(u.DisplayName) &&
                        request.Content.Contains($"@{u.DisplayName}", StringComparison.OrdinalIgnoreCase) &&
                        u.UserId != access.UserId)
                    {
                        recipients.Add(u.UserId);
                    }
                }
            }
            catch
            {
                // Bỏ qua nếu lỗi quét người dùng
            }
        }

        // 3. Gửi thông báo đến từng người nhận
        var previewContent = request.Content.Length > 150 ? request.Content[..150] + "..." : request.Content;
        foreach (var recipientId in recipients)
        {
            try
            {
                var isAssignee = issue.AssigneeId.HasValue && issue.AssigneeId.Value == recipientId;
                var isMention = request.MentionedUserIds != null && request.MentionedUserIds.Contains(recipientId);
                var title = isMention
                    ? $"{commenterName} đã nhắc đến bạn trong bình luận công việc [{workItemView.IssueKey}]"
                    : isAssignee
                        ? $"{commenterName} đã bình luận về công việc bạn được giao [{workItemView.IssueKey}]"
                        : $"{commenterName} đã bình luận về công việc [{workItemView.IssueKey}]";

                await notifications.PublishAsync(new NotificationDto
                {
                    UserId = recipientId,
                    ActorId = access.UserId,
                    Type = "issue_comment",
                    Title = title,
                    Content = previewContent,
                    EntityType = "Issue",
                    EntityId = issue.Id,
                    ProjectId = issue.ProjectId
                });
            }
            catch
            {
                // Thông báo là kênh phụ
            }
        }

        // 4. Phát SignalR realtime cho tất cả clients
        try
        {
            await hub.Clients.All.SendAsync("WorkItemCommentAdded", new
            {
                issueId = issue.Id,
                projectId = issue.ProjectId,
                comment = added.Value,
                workItem = workItemView
            });
        }
        catch
        {
            // Bỏ qua lỗi kết nối realtime nếu hub ngắt
        }

        return Ok(workItemView);
    }

    [HttpPost("projects/{projectId:guid}/sprints")]
    public Task<IActionResult> CreateSprint(Guid projectId, SprintRequest request) => SaveSprint(projectId, null, request);
    [HttpPut("sprints/{id:guid}")]
    public async Task<IActionResult> UpdateSprint(Guid id, SprintRequest request)
    {
        var sprint = await planning.Sprints.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id);
        return sprint is null ? NotFound() : await SaveSprint(sprint.ProjectId, id, request);
    }
    [HttpDelete("sprints/{id:guid}")]
    public async Task<IActionResult> DeleteSprint(Guid id)
    {
        var sprint = await planning.Sprints.SingleOrDefaultAsync(s => s.Id == id);
        if (sprint is null) return NotFound(new { message = "Không tìm thấy chu kỳ Sprint." });
        if (!await access.AllowsAsync(sprint.ProjectId, "sprint.create") &&
            !await access.AllowsAsync(sprint.ProjectId, "sprint.close"))
        {
            return Denied();
        }

        // 1. Đưa toàn bộ công việc thuộc Sprint này về kho Product Backlog (SprintId = null) để không mất dữ liệu
        var sprintIssues = await delivery.Issues
            .Where(i => i.SprintId == id && !i.IsDeleted)
            .ToListAsync();
        foreach (var issue in sprintIssues)
        {
            issue.SprintId = null;
            issue.UpdatedAt = DateTime.UtcNow;
        }
        if (sprintIssues.Count > 0)
        {
            await delivery.SaveChangesAsync();
        }

        // 2. Dọn dẹp hoặc gỡ liên kết các bản ghi phụ thuộc Sprint
        var pokerSessions = await planning.PlanningPokerSessions
            .Where(p => p.SprintId == id)
            .ToListAsync();
        foreach (var ps in pokerSessions)
        {
            ps.SprintId = null;
        }

        var retroCards = await planning.SprintRetrospectiveCards
            .Where(c => c.SprintId == id)
            .ToListAsync();
        if (retroCards.Count > 0)
        {
            planning.SprintRetrospectiveCards.RemoveRange(retroCards);
        }

        var sprintMessages = await planning.SprintMessages
            .Where(m => m.SprintId == id)
            .ToListAsync();
        if (sprintMessages.Count > 0)
        {
            planning.SprintMessages.RemoveRange(sprintMessages);
        }

        // 3. Xóa Sprint khỏi cơ sở dữ liệu
        planning.Sprints.Remove(sprint);
        await planning.SaveChangesAsync();

        return Ok(new
        {
            id = sprint.Id,
            movedToBacklogCount = sprintIssues.Count
        });
    }
    private async Task<IActionResult> SaveSprint(Guid projectId, Guid? id, SprintRequest request)
    {
        if (!await access.AllowsAsync(projectId, "sprint.create")) return Denied();
        if (string.IsNullOrWhiteSpace(request.Name) || request.EndDate < request.StartDate) return Invalid("Tên hoặc ngày Sprint không hợp lệ.");
        var sprint = id.HasValue ? await planning.Sprints.SingleAsync(s => s.Id == id) : new Sprint { Id = request.Id ?? Guid.NewGuid(), ProjectId = projectId, CreatedAt = DateTime.UtcNow, OrderIndex = await planning.Sprints.CountAsync(s => s.ProjectId == projectId) };
        var status = request.Status switch { "active" => "Active", "completed" => "Completed", _ => "Planned" };
        if (sprint.Status == "Completed" && status != "Completed") return Invalid("Sprint đã hoàn thành không thể mở lại.");
        if (status != sprint.Status && status != "Planned" && !await access.AllowsAsync(projectId, status == "Active" ? "sprint.start" : "sprint.close")) return Denied();
        if (status == "Active" && await planning.Sprints.AnyAsync(s => s.ProjectId == projectId && s.Id != sprint.Id && s.Status == "Active")) return Conflict(new { message = "Dự án đã có Sprint đang chạy." });
        sprint.Name = request.Name.Trim(); sprint.Goal = request.Goal; sprint.StartDate = request.StartDate; sprint.EndDate = request.EndDate;
        sprint.Status = status; sprint.UpdatedAt = DateTime.UtcNow;
        if (status == "Active") sprint.ActualStartAt ??= DateTime.UtcNow;
        if (status == "Completed") sprint.ActualCompleteAt ??= DateTime.UtcNow;
        if (!id.HasValue) planning.Sprints.Add(sprint);
        await planning.SaveChangesAsync();
        return Ok(SprintView(sprint, await delivery.Issues.AsNoTracking().Where(i => i.SprintId == sprint.Id && !i.IsDeleted).ToListAsync()));
    }

    private static object SprintView(Sprint s, List<Issue> issues) => new { s.Id, s.ProjectId, s.Name, s.Goal, s.StartDate, s.EndDate, status = s.Status == "Active" ? "active" : s.Status == "Completed" ? "completed" : "future", workItemsCount = issues.Count(i => i.SprintId == s.Id), totalStoryPoints = issues.Where(i => i.SprintId == s.Id).Sum(i => i.StoryPoints ?? 0) };

    [HttpPost("issues/{id:guid}/attachments")]
    [RequestSizeLimit(100 * 1024 * 1024)]
    public async Task<IActionResult> Upload(Guid id, IFormFile? file, [FromServices] IIssueCollaborationService collaboration)
    {
        if (file is null || file.Length == 0) return BadRequest(new { error = "Tệp đính kèm không được để trống." });
        var issue = await delivery.Issues.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id && !i.IsDeleted);
        if (issue is null) return NotFound();
        if (!await access.AllowsAsync(issue.ProjectId, "issue.update")) return Denied();
        await using var content = file.OpenReadStream();
        var uploaded = await collaboration.UploadAttachmentAsync(id, file.FileName, file.Length, content, access.UserId);
        if (uploaded.IsFailure) return BadRequest(new { error = uploaded.Error.Description });
        var attachment = uploaded.Value;
        return Ok(new { attachment.Id, attachment.FileName, attachment.FileSizeBytes, attachment.CreatedAt });
    }
    [HttpGet("attachments/{id:guid}")]
    public async Task<IActionResult> Download(Guid id, [FromServices] IIssueCollaborationService collaboration)
    {
        var issueId = await collaboration.GetAttachmentIssueIdAsync(id);
        if (issueId.IsFailure) return NotFound();
        var issue = await delivery.Issues.AsNoTracking().SingleOrDefaultAsync(i => i.Id == issueId.Value && !i.IsDeleted);
        if (issue is null) return NotFound();
        if (!await access.AllowsAsync(issue.ProjectId)) return Denied();
        var opened = await collaboration.OpenAttachmentAsync(id);
        return opened.IsSuccess ? File(opened.Value.Content, "application/octet-stream", opened.Value.Metadata.FileName) : NotFound();
    }
    [HttpDelete("attachments/{id:guid}")]
    public async Task<IActionResult> DeleteAttachment(Guid id, [FromServices] IIssueCollaborationService collaboration)
    {
        var issueId = await collaboration.GetAttachmentIssueIdAsync(id);
        if (issueId.IsFailure) return NotFound();
        var issue = await delivery.Issues.AsNoTracking().SingleAsync(i => i.Id == issueId.Value);
        if (!await access.AllowsAsync(issue.ProjectId, "issue.update")) return Denied();
        var deleted = await collaboration.DeleteAttachmentAsync(id, access.UserId);
        return deleted.IsSuccess ? NoContent() : NotFound();
    }

    public sealed class CriterionRequest { [Required, StringLength(4000)] public string Content { get; set; } = ""; public bool IsMet { get; set; } }
    [HttpPost("issues/{id:guid}/criteria")]
    public async Task<IActionResult> AddCriterion(Guid id, CriterionRequest request, [FromServices] IIssueRequirementService requirements)
    {
        var issue = await delivery.Issues.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id && !i.IsDeleted);
        if (issue is null) return NotFound();
        if (!await access.AllowsAsync(issue.ProjectId, "issue.update")) return Denied();
        var added = await requirements.AddCriterionAsync(id, new SaveCriterionDto { Content = request.Content, IsMet = request.IsMet }, access.UserId);
        return added.IsSuccess ? Ok() : Invalid(added.Error.Description);
    }
    [HttpPut("criteria/{id:guid}")]
    public async Task<IActionResult> UpdateCriterion(Guid id, CriterionRequest request, [FromServices] IIssueRequirementService requirements)
    {
        var issueId = await requirements.GetCriterionIssueIdAsync(id);
        if (issueId.IsFailure) return NotFound();
        var issue = await delivery.Issues.AsNoTracking().SingleOrDefaultAsync(i => i.Id == issueId.Value && !i.IsDeleted);
        if (issue is null) return NotFound();
        if (!await access.AllowsAsync(issue.ProjectId, "issue.update")) return Denied();
        var updated = await requirements.UpdateCriterionAsync(id, new SaveCriterionDto { Content = request.Content, IsMet = request.IsMet }, access.UserId);
        return updated.IsSuccess ? Ok() : Invalid(updated.Error.Description);
    }

    public sealed class BlockRequest { [Required, StringLength(500)] public string Reason { get; set; } = ""; }

    [HttpPost("issues/{id:guid}/block")]
    public async Task<IActionResult> BlockIssue(Guid id, [FromBody] BlockRequest request)
    {
        var issue = await delivery.Issues.SingleOrDefaultAsync(i => i.Id == id && !i.IsDeleted);
        if (issue is null) return NotFound();
        if (!await access.AllowsAsync(issue.ProjectId, "issue.update")) return Denied();
        issue.IsBlocked = true;
        issue.BlockReason = request.Reason.Trim();
        issue.BlockedAt = DateTime.UtcNow;
        delivery.ActivityLogs.Add(new ActivityLog { Id = Guid.NewGuid(), IssueId = issue.Id, UserId = access.UserId, Action = "Blocked", FieldName = "BlockReason", NewValue = issue.BlockReason, Source = "User", CreatedAt = DateTime.UtcNow });
        await delivery.SaveChangesAsync();
        return Ok((await Views([issue])).Single());
    }

    [HttpPost("issues/{id:guid}/unblock")]
    public async Task<IActionResult> UnblockIssue(Guid id)
    {
        var issue = await delivery.Issues.SingleOrDefaultAsync(i => i.Id == id && !i.IsDeleted);
        if (issue is null) return NotFound();
        if (!await access.AllowsAsync(issue.ProjectId, "issue.update")) return Denied();
        issue.IsBlocked = false;
        issue.BlockReason = null;
        issue.BlockedAt = null;
        delivery.ActivityLogs.Add(new ActivityLog { Id = Guid.NewGuid(), IssueId = issue.Id, UserId = access.UserId, Action = "Unblocked", Source = "User", CreatedAt = DateTime.UtcNow });
        await delivery.SaveChangesAsync();
        return Ok((await Views([issue])).Single());
    }

    private async Task<List<WorkItemView>> Views(List<Issue> issues)
    {
        var ids = issues.Select(i => i.Id).ToList(); var projectIds = issues.Select(i => i.ProjectId).Distinct().ToList();
        var projects = await planning.Projects.AsNoTracking().Where(p => projectIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id);
        var statuses = await planning.WorkflowStatuses.AsNoTracking().Where(s => projectIds.Contains(s.ProjectId)).ToDictionaryAsync(s => s.Id);
        var types = await planning.IssueTypes.AsNoTracking().Where(t => projectIds.Contains(t.ProjectId)).ToDictionaryAsync(t => t.Id);
        var priorities = await planning.Priorities.AsNoTracking().ToDictionaryAsync(p => p.Id);
        var sprints = await planning.Sprints.AsNoTracking().Where(s => projectIds.Contains(s.ProjectId)).ToDictionaryAsync(s => s.Id);
        var users = await userLookup.GetAllActiveDisplayInfoAsync();
        var profiles = users.ToDictionary(p => p.UserId);
        var comments = await delivery.Comments.AsNoTracking().Where(c => ids.Contains(c.IssueId) && !c.IsDeleted).OrderBy(c => c.CreatedAt).ToListAsync();
        var activities = await delivery.ActivityLogs.AsNoTracking().Where(a => ids.Contains(a.IssueId)).OrderByDescending(a => a.CreatedAt).ToListAsync();
        var attachments = await delivery.Attachments.AsNoTracking().Where(a => ids.Contains(a.IssueId)).ToListAsync();
        var criteria = await delivery.AcceptanceCriteria.AsNoTracking().Where(c => ids.Contains(c.IssueId)).OrderBy(c => c.OrderIndex).ToListAsync();
        var labels = await (from link in delivery.IssueLabels join label in delivery.Labels on link.LabelId equals label.Id where ids.Contains(link.IssueId) select new { link.IssueId, label.Name }).ToListAsync();
        var specLinks = await (
            from link in planning.SpecStoryLinks.AsNoTracking()
            join doc in planning.ProjectDocuments.AsNoTracking() on link.DocumentId equals doc.Id
            where ids.Contains(link.IssueId)
            select new
            {
                link.IssueId,
                link.DocumentId,
                DocumentTitle = !string.IsNullOrWhiteSpace(doc.Title) ? doc.Title : doc.Name,
                FileName = doc.Name,
                link.Excerpt
            }).ToListAsync();
        var issueSkillLinks = await delivery.IssueRequiredSkills.AsNoTracking()
            .Where(rs => ids.Contains(rs.IssueId))
            .ToListAsync();
        var skillNamesById = skillCatalog is not null
            ? (await skillCatalog.GetSkillsAsync()).ToDictionary(s => s.Id, s => s.Name)
            : new Dictionary<Guid, string>();
        var aiMetaByIssue = ParseAiIssueMetadataByIssue(activities);
        var epicIds = issues.Where(i => i.EpicId.HasValue).Select(i => i.EpicId!.Value).Distinct().ToList();
        var epics = await delivery.Issues.AsNoTracking().Where(i => epicIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id);
        string Name(Guid? userId) => userId.HasValue && profiles.TryGetValue(userId.Value, out var p) ? p.DisplayName : "";
        string? Avatar(Guid? userId) => userId.HasValue && profiles.TryGetValue(userId.Value, out var p) ? p.AvatarUrl : null;
        return issues.Select(i =>
        {
            var aiMeta = aiMetaByIssue.GetValueOrDefault(i.Id);
            var issueSpecLinks = specLinks.Where(l => l.IssueId == i.Id).ToList();
            var mergedCitations = new List<string>();
            var seenCitations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var cite in aiMeta?.DocumentCitations ?? [])
            {
                if (seenCitations.Add(cite)) mergedCitations.Add(cite);
            }
            foreach (var specLink in issueSpecLinks)
            {
                var labelText = !string.IsNullOrWhiteSpace(specLink.Excerpt)
                    ? specLink.Excerpt!
                    : specLink.DocumentTitle;
                if (!string.IsNullOrWhiteSpace(labelText) && seenCitations.Add(labelText))
                {
                    mergedCitations.Add(labelText);
                }
            }

            var mergedSkills = new List<string>();
            var seenSkills = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var link in issueSkillLinks.Where(rs => rs.IssueId == i.Id))
            {
                if (skillNamesById.TryGetValue(link.SkillId, out var skillName) && seenSkills.Add(skillName))
                {
                    mergedSkills.Add(skillName);
                }
            }
            foreach (var suggested in aiMeta?.SuggestedSkills ?? [])
            {
                if (seenSkills.Add(suggested)) mergedSkills.Add(suggested);
            }

            var isSubtask = types.TryGetValue(i.IssueTypeId, out var typeEntity) && typeEntity.IsSubtask;
            var subtaskRole = aiMeta?.SubtaskRole;
            if (string.IsNullOrWhiteSpace(subtaskRole) && isSubtask && !string.IsNullOrWhiteSpace(i.Title) && i.Title.StartsWith('['))
            {
                var closeIdx = i.Title.IndexOf(']');
                if (closeIdx > 1 && closeIdx < 32)
                {
                    subtaskRole = i.Title[1..closeIdx].Trim();
                }
            }

            return new WorkItemView
            {
                Id = i.Id, ProjectId = i.ProjectId, IssueKey = $"{projects[i.ProjectId].ProjectKey}-{i.IssueNumber}", Title = i.Title, Description = i.Description,
                StatusId = i.StatusId, StatusName = statuses.TryGetValue(i.StatusId, out var st) ? st.Name : "",
                StatusColor = statuses.TryGetValue(i.StatusId, out var sc) ? sc.ColorHex : "#3B82F6",
                IsDone = statuses.TryGetValue(i.StatusId, out var sd) && (sd.IsDone || string.Equals(sd.Category, "Done", StringComparison.OrdinalIgnoreCase)),
                IssueTypeId = i.IssueTypeId,
                IssueType = types.TryGetValue(i.IssueTypeId, out var it) ? (it.IsSubtask ? "Sub-task" : it.Name) : "Task",
                IssueTypeIcon = types.TryGetValue(i.IssueTypeId, out var iti)
                    ? (!string.IsNullOrWhiteSpace(iti.IconKey) && iti.IconKey != "task" ? iti.IconKey : DefaultIconForIssueType(iti.Name, iti.IsSubtask))
                    : "task_alt",
                IssueTypeColor = types.TryGetValue(i.IssueTypeId, out var itc) ? itc.ColorHex : "#6366F1",
                Priority = i.PriorityId.HasValue && priorities.TryGetValue(i.PriorityId.Value, out var p) ? (p.Name == "Highest" ? "Urgent" : p.Name) : "Medium",
                StoryPoints = i.StoryPoints ?? 0,
                EstimatedHours = i.EstimatedHours, RemainingHours = i.RemainingHours,
                IsBlocked = i.IsBlocked, BlockReason = i.BlockReason, BlockedAt = i.BlockedAt,
                ParentId = i.ParentId, AssigneeId = i.AssigneeId, AssigneeName = Name(i.AssigneeId), AssigneeAvatar = Avatar(i.AssigneeId), ReporterName = Name(i.ReporterId),
                SprintId = i.SprintId, SprintName = i.SprintId.HasValue && sprints.TryGetValue(i.SprintId.Value, out var sp) ? sp.Name : "",
                EpicId = i.EpicId, EpicName = i.EpicId.HasValue && epics.TryGetValue(i.EpicId.Value, out var e) ? e.Title : "", EpicColor = "indigo", CreatedAt = i.CreatedAt, UpdatedAt = i.UpdatedAt,
                Labels = labels.Where(l => l.IssueId == i.Id).Select(l => l.Name).ToList(),
                Comments = comments.Where(c => c.IssueId == i.Id).Select(c => new { c.Id, authorName = Name(c.UserId), authorAvatar = Avatar(c.UserId), c.Content, c.CreatedAt }).ToList(),
                Activities = activities.Where(a => a.IssueId == i.Id).Select(a => new { a.Id, actorName = Name(a.UserId), actorAvatar = Avatar(a.UserId), action = a.Action + (a.NewValue is null ? "" : ": " + a.NewValue), timestamp = a.CreatedAt }).ToList(),
                Attachments = attachments.Where(a => a.IssueId == i.Id).Select(a => new { a.Id, a.FileName, a.FileSizeBytes, a.CreatedAt }).ToList(),
                Criteria = criteria.Where(c => c.IssueId == i.Id).Select(c => new { c.Id, c.Content, c.IsMet }).ToList(),
                AiRationale = aiMeta?.AiRationale,
                SubtaskRole = subtaskRole,
                DocumentCitations = mergedCitations,
                SpecLinks = issueSpecLinks.Select(l => new { documentId = l.DocumentId, documentTitle = l.DocumentTitle, fileName = l.FileName, excerpt = l.Excerpt }).ToList(),
                RequiredSkills = mergedSkills
            };
        }).ToList();
    }

    private sealed class ParsedAiIssueMetadata
    {
        public string? AiRationale { get; set; }
        public string? SubtaskRole { get; set; }
        public List<string> DocumentCitations { get; } = [];
        public List<string> SuggestedSkills { get; } = [];
    }

    private static Dictionary<Guid, ParsedAiIssueMetadata> ParseAiIssueMetadataByIssue(List<ActivityLog> activities)
    {
        var result = new Dictionary<Guid, ParsedAiIssueMetadata>();
        foreach (var log in activities)
        {
            if (!string.Equals(log.Source, "AI", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(log.Detail) ||
                !log.Detail.TrimStart().StartsWith('{'))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(log.Detail);
                var root = doc.RootElement;
                if (!result.TryGetValue(log.IssueId, out var meta))
                {
                    meta = new ParsedAiIssueMetadata();
                    result[log.IssueId] = meta;
                }

                if (string.IsNullOrWhiteSpace(meta.AiRationale) &&
                    root.TryGetProperty("aiRationale", out var rationaleEl) &&
                    rationaleEl.ValueKind == JsonValueKind.String)
                {
                    meta.AiRationale = rationaleEl.GetString();
                }

                if (string.IsNullOrWhiteSpace(meta.SubtaskRole) &&
                    root.TryGetProperty("subtaskRole", out var roleEl) &&
                    roleEl.ValueKind == JsonValueKind.String)
                {
                    meta.SubtaskRole = roleEl.GetString();
                }

                if (root.TryGetProperty("documentCitations", out var citeEl) &&
                    citeEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in citeEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            var val = item.GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(val) && !meta.DocumentCitations.Contains(val, StringComparer.OrdinalIgnoreCase))
                            {
                                meta.DocumentCitations.Add(val);
                            }
                        }
                    }
                }

                if (root.TryGetProperty("suggestedSkills", out var skillEl) &&
                    skillEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in skillEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            var val = item.GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(val) && !meta.SuggestedSkills.Contains(val, StringComparer.OrdinalIgnoreCase))
                            {
                                meta.SuggestedSkills.Add(val);
                            }
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Skip non-metadata ActivityLog JSON payloads safely
            }
        }
        return result;
    }

    private static string DefaultIconForIssueType(string? name, bool isSubtask = false)
    {
        if (isSubtask) return "subdirectory_arrow_right";
        return (name ?? "").Trim().ToLowerInvariant() switch
        {
            "epic" => "bolt",
            "story" => "bookmark",
            "bug" => "bug_report",
            "subtask" or "sub-task" => "subdirectory_arrow_right",
            _ => "task_alt"
        };
    }
}

public sealed class WorkItemView
{
    public Guid Id { get; set; } public Guid ProjectId { get; set; } public string IssueKey { get; set; } = "";
    public string Title { get; set; } = ""; public string? Description { get; set; }
    public Guid StatusId { get; set; } public string StatusName { get; set; } = ""; public string StatusColor { get; set; } = "#3B82F6";
    public bool IsDone { get; set; }
    public Guid IssueTypeId { get; set; } public string IssueType { get; set; } = ""; public string? IssueTypeIcon { get; set; } public string? IssueTypeColor { get; set; }
    public string Priority { get; set; } = ""; public decimal StoryPoints { get; set; }
    public decimal? EstimatedHours { get; set; } public decimal? RemainingHours { get; set; }
    public bool IsBlocked { get; set; } public string? BlockReason { get; set; } public DateTime? BlockedAt { get; set; }
    public Guid? ParentId { get; set; } public Guid? AssigneeId { get; set; } public string AssigneeName { get; set; } = ""; public string? AssigneeAvatar { get; set; } public string ReporterName { get; set; } = "";
    public Guid? SprintId { get; set; } public string SprintName { get; set; } = ""; public Guid? EpicId { get; set; } public string EpicName { get; set; } = ""; public string EpicColor { get; set; } = "";
    public DateTime CreatedAt { get; set; } public DateTime? UpdatedAt { get; set; }
    public List<string> Labels { get; set; } = []; public object Comments { get; set; } = Array.Empty<object>(); public object Activities { get; set; } = Array.Empty<object>();
    public object Attachments { get; set; } = Array.Empty<object>(); public object Criteria { get; set; } = Array.Empty<object>();
    public string? AiRationale { get; set; } public string? SubtaskRole { get; set; }
    public List<string> DocumentCitations { get; set; } = [];
    public object SpecLinks { get; set; } = Array.Empty<object>();
    public List<string> RequiredSkills { get; set; } = [];
}
