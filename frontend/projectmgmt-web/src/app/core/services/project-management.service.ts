import { HttpClient } from '@angular/common/http';
import { Injectable, computed, effect, inject, signal, untracked } from '@angular/core';
import { EMPTY, Observable, Subject, catchError, concatMap, defer, finalize, forkJoin, map, of, tap } from 'rxjs';
import { ToastService } from './toast.service';
import { RbacApi } from '../api/rbac.api';
import { RealtimeService } from '../realtime/realtime.service';
import { environment } from '../../../environments/environment';
import { resolveAvatarUrl } from '../utils/avatar.utils';
import { TOKEN_STORE } from '../auth/token-store';

export interface Organization {
  id: string;
  name: string;
  slug: string;
  ownerId: string;
  isActive: boolean;
  createdAt: string;
}

export interface CreateOrganizationRequest {
  name: string;
  slug?: string;
  ownerId?: string;
  memberUserIds?: string[];
}

export interface ProjectMember {
  id: string;
  userId: string;
  displayName: string;
  email: string;
  avatarUrl?: string;
  role: 'Project Lead' | 'Scrum Master' | 'Developer' | 'QA Engineer' | 'Viewer' | 'ProjectManager' | 'ScrumMaster' | 'ProductOwner';
  joinedAt: string;
}

export interface Project {
  id: string;
  orgId: string;
  projectKey: string;
  name: string;
  type?: string;
  boardName?: string;
  boardType?: string;
  boardTabTitle?: string;
  workflowName?: string;
  workflowTemplateId?: string;
  managementType?: string;
  description?: string | null;
  leadUserId: string;
  leadName?: string;
  issueCounter: number;
  isArchived: boolean;
  isDeleted: boolean;
  createdAt: string;
  updatedAt?: string | null;
  members?: ProjectMember[];
}

export interface CreateProjectRequest {
  orgId: string;
  projectKey: string;
  name: string;
  description?: string | null;
  leadUserId: string;
  memberUserIds?: string[];
}

export interface UpdateProjectRequest {
  name: string;
  description?: string | null;
  leadUserId: string;
}

export interface ProjectStatus {
  id: string;
  projectId?: string;
  name: string;
  category?: string;
  colorHex?: string;
  isInitial: boolean;
  isDone?: boolean;
  isActiveWork?: boolean;
  isCanceled?: boolean;
  orderIndex: number;
  wipLimit?: number | null;
}

export interface ProjectPriority {
  id: string;
  projectId?: string | null;
  name: string;
  level: number;
  colorHex: string;
  iconKey?: string | null;
  isCustom?: boolean;
}

export interface PriorityTemplateItem {
  name: string;
  level: number;
  colorHex: string;
  iconKey?: string | null;
}

export interface PriorityTemplate {
  id: string;
  name: string;
  description: string;
  items: PriorityTemplateItem[];
}

export interface ProjectLabel {
  id: string;
  projectId: string;
  name: string;
  colorHex: string;
}

export interface SpecDocumentComment {
  id: string;
  documentId: string;
  userId: string;
  userName?: string;
  highlightedText?: string;
  selectedText?: string;
  content: string;
  isResolved?: boolean;
  createdAt: string;
}

export interface SpecStoryLink {
  id: string;
  documentId: string;
  issueId: string;
  issueKey?: string;
  title?: string;
  issueTitle?: string;
  excerpt?: string;
  statusName?: string;
  highlightedSnippet?: string;
  createdAt: string;
}

export interface SpecDocument {
  id: string;
  projectId: string;
  title: string;
  content: string;
  version: number;
  status: 'Draft' | 'Review' | 'Approved' | 'Deprecated';
  createdById: string;
  createdByName?: string;
  approvedById?: string;
  approvedByName?: string;
  approvedAt?: string;
  createdAt: string;
  updatedAt: string;
  linkedStoryCount?: number;
  comments?: SpecDocumentComment[];
  linkedStories?: SpecStoryLink[];
}

export interface SpecTreeNode {
  id: string;
  parentId?: string | null;
  name: string;
  title?: string;
  relativePath: string;
  isDirectory: boolean;
  extension?: string | null;
  fileSize: number;
  status: 'Draft' | 'Review' | 'Approved';
  version: number;
  createdByUserId: string;
  createdByName?: string;
  createdAt: string;
  updatedAt?: string | null;
  children: SpecTreeNode[];
}

export interface CreatedSpecItem {
  id: string;
  parentId?: string | null;
  name: string;
  relativePath: string;
  title?: string;
  isDirectory?: boolean;
  extension?: string | null;
  fileSize?: number;
  createdAt?: string;
}

export interface XlsxSheet {
  name: string;
  rows: string[][];
}

export interface XlsxPreview {
  fileName: string;
  sheets: XlsxSheet[];
}

export interface DocxPreview {
  fileName: string;
  extractedHtml: string;
  rawText: string;
}

export interface SpecFileContent {
  id: string;
  projectId: string;
  name: string;
  title: string;
  relativePath: string;
  extension?: string;
  fileSize: number;
  fileType: 'text' | 'pdf' | 'docx' | 'xlsx';
  content?: string;
  previewData?: {
    fileName?: string;
    extractedHtml?: string;
    rawText?: string;
    sheets?: XlsxSheet[];
  };
  status: 'Draft' | 'Review' | 'Approved';
  version: number;
  createdByUserId: string;
  createdByName?: string;
  approvedByUserId?: string;
  approvedByName?: string;
  createdAt: string;
  updatedAt?: string;
  comments?: SpecDocumentComment[];
  linkedStories?: SpecStoryLink[];
}

export interface SprintReviewItem {
  id: string;
  issueKey: string;
  title: string;
  statusName: string;
  storyPoints: number;
  assigneeName?: string;
  isDone: boolean;
  criteria: { id: string; content: string; isMet: boolean }[];
}

export interface SprintRetrospectiveCard {
  id: string;
  sprintId: string;
  category: 'WentWell' | 'CouldImprove' | 'ActionItem';
  content: string;
  isAnonymous: boolean;
  userId?: string;
  authorName?: string;
  votesCount: number;
  convertedIssueId?: string;
  convertedIssueKey?: string;
  createdAt: string;
}

export interface SprintCloseSummary {
  sprintId: string;
  sprintName: string;
  completedStoriesCount: number;
  completedPoints: number;
  incompleteStoriesCount: number;
  incompletePoints: number;
  incompleteStories: { id: string; issueKey: string; title: string; storyPoints: number }[];
  nextSprints: { id: string; name: string }[];
}

export interface WorkflowTransition {
  id: string;
  projectId: string;
  fromStatusId: string;
  fromStatusName: string;
  toStatusId: string;
  toStatusName: string;
  name?: string | null;
  requiredPermissionCode?: string | null;
}

export interface CreateWorkflowTransitionRequest {
  fromStatusId: string;
  toStatusId: string;
  name?: string | null;
  requiredPermissionCode?: string | null;
}

export interface Board {
  id: string;
  projectId: string;
  name: string;
  type: string;
  isDefault: boolean;
  createdAt: string;
}

export interface CreateBoardRequest {
  name: string;
  type: string;
  isDefault: boolean;
}

export interface BoardColumn {
  id: string;
  boardId: string;
  statusId: string;
  statusName: string;
  name?: string | null;
  orderIndex: number;
  wipLimit?: number | null;
}

export interface CreateBoardColumnRequest {
  statusId: string;
  name?: string | null;
  wipLimit?: number | null;
}

export interface UpdateBoardColumnRequest {
  name: string | null;
  wipLimit: number | null;
}

export interface UserDisplayInfo {
  userId: string;
  displayName: string;
  email?: string;
  avatarUrl?: string | null;
}

export interface Sprint {
  id: string;
  projectId: string;
  name: string;
  goal?: string;
  startDate?: string;
  endDate?: string;
  status: 'active' | 'future' | 'completed';
  workItemsCount: number;
  totalStoryPoints: number;
}

export interface SprintMessage {
  id: string;
  sprintId: string;
  userId: string;
  senderName: string;
  senderEmail?: string;
  senderAvatar?: string;
  content: string;
  createdAt: string;
  isCurrentUser: boolean;
}

export interface TaskComment {
  id: string;
  authorName: string;
  authorAvatar?: string;
  content: string;
  createdAt: string;
}

export interface WorkItemCommentEvent {
  issueId?: string;
  IssueId?: string;
  projectId?: string;
  comment?: Partial<TaskComment> & {
    Id?: string;
    AuthorName?: string;
    AuthorAvatar?: string;
    Content?: string;
    CreatedAt?: string;
  };
  workItem?: WorkItem & { Comments?: TaskComment[] };
}

export function normalizeTaskComment(comment: NonNullable<WorkItemCommentEvent['comment']>): TaskComment {
  return {
    id: comment.id ?? comment.Id ?? '',
    authorName: comment.authorName ?? comment.AuthorName ?? 'Thành viên',
    authorAvatar: comment.authorAvatar ?? comment.AuthorAvatar,
    content: comment.content ?? comment.Content ?? '',
    createdAt: comment.createdAt ?? comment.CreatedAt ?? new Date().toISOString()
  };
}

export interface TaskActivity {
  id: string;
  actorName: string;
  actorAvatar?: string;
  action: string;
  timestamp: string;
}

export interface EpicItem {
  id: string;
  name: string;
  key: string;
  color: string;
  description?: string;
  status: string;
}

export interface CustomIssueType {
  id: string;
  name: string;
  icon: string; // Material symbols icon identifier
  color: string; // Hex code or Tailwind color
  description?: string;
  hierarchyLevel?: number;
  isSubtask?: boolean;
  orderIndex?: number;
  isCustom?: boolean;
}

export interface WorkflowTemplate {
  id: string;
  name: string;
  description: string;
  statuses: ProjectStatus[];
}

export interface WorkItem {
  id: string;
  issueKey: string;
  projectId: string;
  parentId?: string;
  epicId?: string; // Parent Task ID if this is a Sub-task
  title: string;
  description?: string;
  statusId: string;
  statusName: string;
  statusColor?: string;
  isDone?: boolean;
  issueTypeId?: string;
  issueType: string; // Dynamic issue type name
  issueTypeIcon?: string;
  issueTypeColor?: string;
  priority: string;
  storyPoints: number;
  estimatedHours?: number | null;
  remainingHours?: number | null;
  isBlocked?: boolean;
  blockReason?: string | null;
  blockedAt?: string | null;
  assigneeId?: string;
  assigneeName?: string;
  assigneeAvatar?: string;
  reporterName: string;
  sprintId?: string;
  sprintName?: string;
  epicName?: string;
  epicColor?: string;
  labels?: string[];
  createdAt: string;
  updatedAt?: string;
  comments?: TaskComment[];
  activities?: TaskActivity[];
  attachments?: { id: string; fileName: string; fileSizeBytes: number }[];
  criteria?: { id: string; content: string; isMet: boolean }[];
  aiRationale?: string | null;
  subtaskRole?: string | null;
  documentCitations?: string[];
  specLinks?: { documentId: string; documentTitle: string; fileName?: string; excerpt?: string | null }[];
  requiredSkills?: string[];
}

@Injectable({ providedIn: 'root' })
export class ProjectManagementService {
  private readonly http = inject(HttpClient);
  private readonly baseUrl = environment.apiBaseUrl;
  private readonly tokenStore = inject(TOKEN_STORE, { optional: true });

  // Active Projects Signal List
  readonly allProjectsList = signal<Project[]>([]);
  // An empty selection keeps existing feature consumers safe until real projects load.
  readonly emptyProject: Project = {
    id: '', orgId: '', projectKey: '', name: 'Chưa chọn dự án', leadUserId: '',
    issueCounter: 0, isArchived: false, isDeleted: false, createdAt: ''
  };
  readonly currentProject = signal<Project>(this.emptyProject);
  readonly hasActiveProject = computed(() => !!this.currentProject().id && this.currentProject().id.trim() !== '');
  readonly currentProjectPermissions = signal<string[] | null>(null);

  hasProjectPermission(code: string): boolean {
    const perms = this.currentProjectPermissions();
    return !!perms && perms.includes(code);
  }

  readonly canCreateIssue = computed(() => this.hasProjectPermission('issue.create'));
  readonly canEditIssue = computed(() => this.hasProjectPermission('issue.update'));
  readonly canDeleteIssue = computed(() => this.hasProjectPermission('issue.delete'));
  readonly canTransitionIssue = computed(() => this.hasProjectPermission('issue.transition'));
  readonly canAssignIssue = computed(() => this.hasProjectPermission('issue.assign'));
  readonly canRankBacklog = computed(() => this.hasProjectPermission('backlog.rank'));
  readonly canManageSprints = computed(() =>
    this.hasProjectPermission('sprint.create') ||
    this.hasProjectPermission('sprint.start') ||
    this.hasProjectPermission('sprint.close')
  );
  readonly canAiBreakdown = computed(() =>
    this.hasProjectPermission('issue.create') || this.hasProjectPermission('issue.update')
  );
  readonly canAiAssign = computed(() =>
    this.hasProjectPermission('issue.assign') ||
    this.hasProjectPermission('issue.update') ||
    this.hasProjectPermission('issue.create') ||
    this.hasProjectPermission('sprint.create') ||
    this.hasProjectPermission('project.update')
  );
  readonly canUseAiAssistant = computed(() =>
    this.hasProjectPermission('issue.create') ||
    this.hasProjectPermission('issue.update') ||
    this.hasProjectPermission('sprint.create') ||
    this.hasProjectPermission('project.update')
  );

  clearActiveProject(): void {
    this.currentProjectPermissions.set(null);
    this.currentProject.set(this.emptyProject);
  }

  // Issue Types Signal (Standard Scrum Types)
  readonly customIssueTypes = signal<CustomIssueType[]>([]);

  // Project Labels Signal
  readonly projectLabels = signal<ProjectLabel[]>([]);

  // Active Project Statuses Signal (loaded & ordered dynamically from project workflow)
  readonly projectStatuses = signal<ProjectStatus[]>([
    { id: 'st-1', name: 'To Do', category: 'To Do', isInitial: true, orderIndex: 1 },
    { id: 'st-2', name: 'In Progress', category: 'In Progress', isInitial: false, orderIndex: 2 },
    { id: 'st-3', name: 'Code Review', category: 'In Progress', isInitial: false, orderIndex: 3 },
    { id: 'st-4', name: 'Done', category: 'Done', isInitial: false, orderIndex: 4 }
  ]);

  /** Danh sách trạng thái của workflow đang áp dụng theo đúng thứ tự orderIndex */
  readonly orderedStatuses = computed(() => this.sortStatuses(this.projectStatuses()));

  /** Cột bảng mặc định kèm WIP Limit của dự án hiện tại */
  readonly boardColumns = signal<BoardColumn[]>([]);

  /** Xác định dự án đang vận hành theo luồng liên tục Kanban thay vì chu kỳ Sprint Scrum */
  readonly isKanbanProject = computed(() => {
    const p = this.currentProject();
    const explicitType = (p?.boardType || p?.managementType || p?.type || '').trim().toLowerCase();
    if (explicitType === 'kanban') return true;
    if (explicitType === 'scrum') return false;
    const fallbackCandidates = [
      p?.workflowTemplateId,
      p?.workflowName,
      p?.boardTabTitle,
      p?.boardName
    ];
    return fallbackCandidates.some(v => (v || '').toLowerCase().includes('kanban'));
  });

  private sortStatuses(statuses: ProjectStatus[] | null | undefined): ProjectStatus[] {
    return [...(statuses ?? [])].sort((a, b) => (a.orderIndex ?? 0) - (b.orderIndex ?? 0));
  }

  /** Kiểm tra trạng thái đã hoàn thành theo metadata của workflow hiện tại */
  isDoneStatusName(statusName?: string | null): boolean {
    const normalized = (statusName || '').trim().toLowerCase();
    if (!normalized) return false;
    const matched = this.projectStatuses().find(s => s.name.trim().toLowerCase() === normalized);
    if (matched) return !!matched.isDone || (matched.category || '').trim().toLowerCase() === 'done';
    return normalized === 'done' || normalized === 'released' || normalized === 'closed' || normalized === 'completed' || normalized === 'hoàn thành';
  }

  // Project Priorities Signal (load from DB templates)
  readonly projectPriorities = signal<ProjectPriority[]>([
    { id: '33333333-0000-0000-0000-000000000001', name: 'Highest', level: 1, colorHex: '#CD1317', iconKey: 'keyboard_double_arrow_up' },
    { id: '33333333-0000-0000-0000-000000000002', name: 'High', level: 2, colorHex: '#E9494B', iconKey: 'keyboard_arrow_up' },
    { id: '33333333-0000-0000-0000-000000000003', name: 'Medium', level: 3, colorHex: '#E97F33', iconKey: 'drag_handle' },
    { id: '33333333-0000-0000-0000-000000000004', name: 'Low', level: 4, colorHex: '#2A8735', iconKey: 'keyboard_arrow_down' },
    { id: '33333333-0000-0000-0000-000000000005', name: 'Lowest', level: 5, colorHex: '#57A55A', iconKey: 'keyboard_double_arrow_down' }
  ]);

  // Epics Signal List (real software dev epics)
  readonly epics = signal<EpicItem[]>([
    { id: 'epic-1', key: 'E-1', name: 'Kiến trúc Nền tảng & Xác thực (Auth & RBAC)', color: 'purple', description: 'Hạ tầng Microservices và bảo mật', status: 'Done' },
    { id: 'epic-2', key: 'E-2', name: 'Bộ máy Điều phối Scrum Agile (Scrum Engine)', color: 'blue', description: 'Quản lý Sprint, Board, Backlog và Workflow', status: 'In Progress' },
    { id: 'epic-3', key: 'E-3', name: 'Trí tuệ Nhân tạo Hỗ trợ Quản trị (AI Copilot)', color: 'emerald', description: 'Mô hình phân rã yêu cầu và xếp hạng phân công', status: 'To Do' }
  ]);

  // Sprints Signal List (empty by default)
  readonly sprints = signal<Sprint[]>([]);

  // WorkItems Signal List (empty by default)
  readonly workItems = signal<WorkItem[]>([]);

  // Selected Drawer Task State
  readonly activeDrawerTask = signal<WorkItem | null>(null);

  private readonly toast = inject(ToastService);
  private readonly rbac = inject(RbacApi);
  private readonly realtime = inject(RealtimeService, { optional: true });
  readonly pendingSaves = signal(0);
  readonly saveError = signal<string | null>(null);
  readonly workspaceLoading = signal(false);
  private selectedProjectId = '';
  private queueEpoch = 0;
  private readonly writes = new Subject<{ epoch: number; request: () => Observable<unknown> }>();

  constructor() {
    this.initRealtimeSubscriptions();
    this.writes.pipe(concatMap(job => defer(() => job.epoch === this.queueEpoch ? job.request() : EMPTY).pipe(
      catchError((error: { title?: string; message?: string; detail?: string }) => {
        this.queueEpoch++;
        const message = error.detail ?? error.title ?? error.message ?? 'Không thể lưu thay đổi.';
        this.saveError.set(message);
        this.toast.error('Chưa lưu được thay đổi', message);
        return EMPTY;
      }),
      finalize(() => {
        this.pendingSaves.update(n => n - 1);
        if (this.pendingSaves() === 0 && this.currentProject().id) {
          if (!this.saveError()) this.toast.success('Đã lưu thay đổi');
          this.loadWorkspace(this.currentProject().id, true);
        }
      })
    ))).subscribe();
    effect(() => {
      const id = this.currentProject().id;
      if (id === this.selectedProjectId) return;
      this.selectedProjectId = id;
      untracked(() => {
        if (typeof sessionStorage !== 'undefined' && id) sessionStorage.setItem('projectmgmt.selected-project', id);
        this.currentProjectPermissions.set(null); this.customIssueTypes.set([]); this.workItems.set([]); this.sprints.set([]); this.epics.set([]); this.activeDrawerTask.set(null);
        if (id) this.loadWorkspace(id);
      });
    });
  }

  private initRealtimeSubscriptions(): void {
    this.realtime?.on<WorkItemCommentEvent>('WorkItemCommentAdded', payload => {
      if (!payload) return;
      const targetId = String(payload.issueId || payload.IssueId || payload.workItem?.id || '').toLowerCase();
      if (!targetId) return;

      this.workItems.update(items => items.map(item => {
        if (String(item.id).toLowerCase() === targetId) {
          if (payload.workItem) return payload.workItem;
          const currentComments = item.comments ? [...item.comments] : [];
          const cId = String(payload.comment?.id ?? payload.comment?.Id ?? '');
          if (payload.comment && !currentComments.some(c => String(c.id).toLowerCase() === cId.toLowerCase())) {
            currentComments.push(normalizeTaskComment(payload.comment));
          }
          return { ...item, comments: currentComments };
        }
        return item;
      }));

      const active = this.activeDrawerTask();
      if (active && String(active.id).toLowerCase() === targetId) {
        if (payload.workItem) {
          this.activeDrawerTask.set(payload.workItem);
        } else {
          const currentComments = active.comments ? [...active.comments] : [];
          const cId = String(payload.comment?.id ?? payload.comment?.Id ?? '');
          if (payload.comment && !currentComments.some(c => String(c.id).toLowerCase() === cId.toLowerCase())) {
            currentComments.push(normalizeTaskComment(payload.comment));
          }
          this.activeDrawerTask.set({ ...active, comments: currentComments });
        }
      }
    });
  }

  private enqueue(request: () => Observable<unknown>): void {
    this.saveError.set(null); this.pendingSaves.update(n => n + 1);
    this.writes.next({ epoch: this.queueEpoch, request });
  }

  loadWorkspace(projectId = this.currentProject().id, preserveSaveError = false): void {
    if (!projectId) return;
    this.workspaceLoading.set(true);
    if (!preserveSaveError) this.saveError.set(null);
    forkJoin({
      data: this.http.get<{ workItems: WorkItem[]; sprints: Sprint[]; epics: EpicItem[]; statuses: ProjectStatus[]; boardColumns?: BoardColumn[]; myPermissions?: string[] }>(`${this.baseUrl}/projects/${projectId}/workspace`),
      types: this.getIssueTypes(projectId),
      members: this.rbac.getProjectMembers(projectId).pipe(catchError(() => of({ members: [] }))),
      priorities: this.getProjectPriorities(projectId).pipe(catchError(() => of([]))),
      boards: this.getBoards(projectId).pipe(catchError(() => of([])))
    }).subscribe({
      next: ({ data, members, types, priorities, boards }) => {
        if (this.currentProject().id !== projectId) return;
        const resolvedMembers: ProjectMember[] = (members.members ?? []).map(m => ({
          id: m.userId ?? '',
          userId: m.userId ?? '',
          displayName: m.fullName ?? m.email ?? '',
          email: m.email ?? '',
          role: this.mapBackendRoleToProjectMemberRole(m.roleName),
          joinedAt: m.grantedAt ?? '',
          avatarUrl: resolveAvatarUrl(m.avatarUrl) ?? undefined
        }));
        const memberAvatarByName = new Map(
          resolvedMembers
            .filter(m => m.displayName && m.avatarUrl)
            .map(m => [m.displayName.trim().toLowerCase(), m.avatarUrl!])
        );
        const memberAvatarById = new Map(
          resolvedMembers
            .filter(m => m.userId && m.avatarUrl)
            .map(m => [m.userId, m.avatarUrl!])
        );
        const normalizedItems = (data.workItems ?? []).map(item => ({
          ...item,
          assigneeAvatar: resolveAvatarUrl(item.assigneeAvatar)
            || (item.assigneeId ? memberAvatarById.get(item.assigneeId) : undefined)
            || (item.assigneeName ? memberAvatarByName.get(item.assigneeName.trim().toLowerCase()) : undefined),
          comments: (item.comments ?? []).map(c => ({
            ...c,
            authorAvatar: resolveAvatarUrl(c.authorAvatar)
              || (c.authorName ? memberAvatarByName.get(c.authorName.trim().toLowerCase()) : undefined)
          })),
          activities: (item.activities ?? []).map(a => ({
            ...a,
            actorAvatar: resolveAvatarUrl(a.actorAvatar)
              || (a.actorName ? memberAvatarByName.get(a.actorName.trim().toLowerCase()) : undefined)
          }))
        }));
        if (this.pendingSaves() === 0) {
          this.customIssueTypes.set(types);
          this.workItems.set(normalizedItems);
          this.sprints.set(data.sprints);
          this.epics.set(data.epics);
          const cols = data.boardColumns ?? [];
          this.boardColumns.set(cols);
          const wipByStatusId = new Map(cols.map(c => [String(c.statusId).toLowerCase(), c.wipLimit ?? null]));
          const wipByName = new Map(cols.map(c => [(c.name || c.statusName || '').trim().toLowerCase(), c.wipLimit ?? null]));
          const enrichedStatuses = (data.statuses ?? []).map(st => {
            const matchedWip = wipByStatusId.get(String(st.id).toLowerCase())
              ?? wipByName.get(st.name.trim().toLowerCase())
              ?? st.wipLimit
              ?? null;
            return { ...st, wipLimit: matchedWip };
          });
          this.projectStatuses.set(this.sortStatuses(enrichedStatuses));
          if (Array.isArray(data.myPermissions)) {
            this.currentProjectPermissions.set(data.myPermissions);
          }
          if (priorities && priorities.length > 0) {
            this.projectPriorities.set(priorities);
          }
          const openId = this.activeDrawerTask()?.id;
          if (openId) this.activeDrawerTask.set(normalizedItems.find(i => i.id === openId) ?? null);
        }

        const defaultBoard = (boards && boards.length > 0)
          ? (boards.find(b => b.isDefault) || boards[0])
          : null;
        const bName = defaultBoard?.name || this.currentProject().boardName || 'Bảng Scrum';
        const tabTitle = bName.replace(/^Bảng\s+/i, '').trim() || this.currentProject().workflowName || 'Scrum';
        const bType = defaultBoard?.type || this.currentProject().managementType || 'Scrum';

        // Lấy tên workflow đã lưu từ localStorage / sessionStorage (nếu có)
        const savedWorkflowName = (typeof localStorage !== 'undefined' ? (localStorage.getItem(`projectmgmt.workflow-name.${projectId}`) || localStorage.getItem(`projectmgmt.workflow-name.${projectId.toLowerCase()}`)) : null)
          || (typeof sessionStorage !== 'undefined' ? (sessionStorage.getItem(`projectmgmt.workflow-name.${projectId}`) || sessionStorage.getItem(`projectmgmt.workflow-name.${projectId.toLowerCase()}`)) : null);
        const savedWorkflowTemplate = (typeof localStorage !== 'undefined' ? (localStorage.getItem(`projectmgmt.workflow-template.${projectId}`) || localStorage.getItem(`projectmgmt.workflow-template.${projectId.toLowerCase()}`)) : null)
          || (typeof sessionStorage !== 'undefined' ? (sessionStorage.getItem(`projectmgmt.workflow-template.${projectId}`) || sessionStorage.getItem(`projectmgmt.workflow-template.${projectId.toLowerCase()}`)) : null);

        const finalTabTitle = savedWorkflowName || tabTitle;
        const finalBoardName = savedWorkflowName
          ? (savedWorkflowName.startsWith('Bảng ') ? savedWorkflowName : `Bảng ${savedWorkflowName}`)
          : bName;
        const isKanban = (savedWorkflowTemplate?.toLowerCase().includes('kanban') || savedWorkflowName?.toLowerCase().includes('kanban') || bType === 'Kanban');
        const finalType = isKanban ? 'Kanban' : bType;

        this.currentProject.update(p => ({
          ...p,
          type: finalType,
          boardType: finalType,
          managementType: finalType,
          boardName: finalBoardName,
          boardTabTitle: finalTabTitle,
          workflowName: finalTabTitle,
          workflowTemplateId: savedWorkflowTemplate || p.workflowTemplateId,
          members: resolvedMembers
        }));
      },
      error: (e: { title?: string }) => { if (this.currentProject().id === projectId) this.saveError.set(e.title ?? 'Không thể tải công việc.'); this.workspaceLoading.set(false); },
      complete: () => this.workspaceLoading.set(false)
    });
  }

  getMemberAvatar(nameOrId?: string | null, itemAvatar?: string | null): string | null {
    const direct = resolveAvatarUrl(itemAvatar);
    if (direct) return direct;
    if (!nameOrId) return null;
    const key = nameOrId.trim().toLowerCase();
    const member = this.currentProject().members?.find(
      m => m.userId?.toLowerCase() === key || m.displayName?.trim().toLowerCase() === key
    );
    if (member?.avatarUrl) return resolveAvatarUrl(member.avatarUrl);
    const fromItem = this.workItems().find(
      w => (w.assigneeName?.trim().toLowerCase() === key || w.assigneeId?.toLowerCase() === key) && w.assigneeAvatar
    );
    return resolveAvatarUrl(fromItem?.assigneeAvatar);
  }

  private persist(item: WorkItem, create = false): void {
    const body = {
      ...item,
      parentId: item.parentId || null,
      epicId: item.epicId || null,
      assigneeId: item.assigneeId || null,
      sprintId: item.sprintId || null,
      labels: item.labels ?? [],
      isBlocked: item.isBlocked,
      blockReason: item.blockReason,
      estimatedHours: item.estimatedHours,
      remainingHours: item.remainingHours
    };
    const url = create ? `${this.baseUrl}/projects/${item.projectId}/issues` : `${this.baseUrl}/issues/${item.id}`;
    this.enqueue(() => create ? this.http.post(url, body) : this.http.put(url, body));
  }

  addEpic(name: string, color = 'indigo', description = ''): EpicItem {
    const item = this.addWorkItem({ title: name, issueType: 'Epic', description });
    const epic: EpicItem = { id: item.id, key: item.issueKey, name, color, description, status: item.statusName };
    this.epics.update(items => [...items, epic]); return epic;
  }
  createSubTask(parentId: string, title: string): WorkItem {
    const parent = this.workItems().find(i => i.id === parentId);
    return this.addWorkItem({ title, parentId, issueType: 'Sub-task', sprintId: parent?.sprintId, assigneeId: parent?.assigneeId, assigneeName: parent?.assigneeName, epicId: parent?.epicId, epicName: parent?.epicName });
  }
  updateWorkItem(item: WorkItem): void {
    const updated = { ...item, updatedAt: new Date().toISOString() };
    this.workItems.update(items => items.map(i => i.id === item.id ? updated : i));
    if (this.activeDrawerTask()?.id === item.id) this.activeDrawerTask.set(updated);
    this.persist(updated);
  }
  private patch(id: string, changes: Partial<WorkItem>): void {
    const item = this.workItems().find(i => i.id === id);
    if (item) this.updateWorkItem({ ...item, ...changes });
  }
  updateWorkItemStatus(id: string, statusName: string): void {
    const item = this.workItems().find(i => i.id === id);
    this.patch(id, { statusName });
    if (item?.parentId) {
      this.syncParentStatusLocally(item.parentId);
    }
  }

  private syncParentStatusLocally(parentId: string): void {
    const items = this.workItems();
    const parent = items.find(i => i.id === parentId);
    if (!parent) return;
    const siblings = items.filter(i => i.parentId === parentId);
    if (siblings.length === 0) return;

    const statuses = this.orderedStatuses();
    if (statuses.length === 0) return;
    const isDone = (name: string) => this.isDoneStatusName(name);
    const isActive = (name: string) => {
      const n = (name || '').trim().toLowerCase();
      const matched = statuses.find(s => s.name.trim().toLowerCase() === n);
      if (matched) return !!matched.isActiveWork || (matched.category || '').trim().toLowerCase() === 'inprogress';
      return n.includes('progress') || n.includes('review') || n.includes('testing') || n.includes('đang');
    };

    const doneCount = siblings.filter(s => isDone(s.statusName)).length;
    const activeCount = siblings.filter(s => isActive(s.statusName)).length;
    const allDone = doneCount === siblings.length;
    const allTodo = doneCount === 0 && activeCount === 0;
    const parentDone = isDone(parent.statusName);
    const parentInit = !parentDone && !isActive(parent.statusName);

    let nextStatus: ProjectStatus | undefined;
    if (allDone && !parentDone) {
      nextStatus = statuses.find(s => s.isDone || (s.category || '').toLowerCase() === 'done');
    } else if (!allDone && !allTodo && (parentDone || parentInit)) {
      nextStatus = statuses.find(s => s.isActiveWork || (s.category || '').toLowerCase() === 'inprogress');
    } else if (allTodo && parentDone) {
      nextStatus = statuses.find(s => s.isInitial) ?? statuses[0];
    }
    if (!nextStatus || nextStatus.name === parent.statusName) return;

    const updatedParent: WorkItem = { ...parent, statusId: nextStatus.id, statusName: nextStatus.name, isDone: !!nextStatus.isDone };
    this.workItems.update(list => list.map(i => i.id === parentId ? updatedParent : i));
    if (this.activeDrawerTask()?.id === parentId) this.activeDrawerTask.set(updatedParent);
  }
  updateWorkItemAssignee(id: string, assigneeName: string): void {
    const member = this.currentProject().members?.find(m => m.displayName === assigneeName);
    this.patch(id, { assigneeName, assigneeId: member?.userId, assigneeAvatar: member?.avatarUrl });
  }
  updateWorkItemPriority(id: string, priority: WorkItem['priority']): void { this.patch(id, { priority }); }
  updateWorkItemEpic(id: string, epicName: string, epicColor = 'indigo'): void { this.patch(id, { epicName, epicColor, epicId: this.epics().find(e => e.name === epicName)?.id }); }
  updateWorkItemIssueType(id: string, issueType: string): void { this.patch(id, { issueType }); }
  updateWorkItemStoryPoints(id: string, storyPoints: number): void { this.patch(id, { storyPoints }); }
  updateWorkItemSprint(id: string, sprintId: string, sprintName: string): void { this.patch(id, { sprintId: sprintId === 'sp-backlog' ? '' : sprintId, sprintName }); }
  cloneWorkItem(id: string): WorkItem | null {
    const item = this.workItems().find(i => i.id === id);
    return item ? this.addWorkItem({ ...item, title: `${item.title} (Bản sao)`, comments: [], activities: [] }) : null;
  }
  deleteWorkItem(id: string): void {
    this.workItems.update(items => items.filter(i => i.id !== id && i.parentId !== id));
    if (this.activeDrawerTask()?.id === id) this.activeDrawerTask.set(null);
    this.enqueue(() => this.http.delete(`${this.baseUrl}/issues/${id}`));
  }
  bulkUpdateStatus(ids: string[], status: string): void { ids.forEach(id => this.updateWorkItemStatus(id, status)); }
  bulkUpdateSprint(ids: string[], sprintId: string, sprintName: string): void { ids.forEach(id => this.updateWorkItemSprint(id, sprintId, sprintName)); }
  bulkDelete(ids: string[]): void { ids.forEach(id => this.deleteWorkItem(id)); }
  reorderWorkItems(ids: string[]): void {
    const items = this.workItems(); const byId = new Map(items.map(i => [i.id, i]));
    const selected = new Set(ids); let cursor = 0;
    const ordered = items.map(i => selected.has(i.id) ? byId.get(ids[cursor++])! : i);
    this.workItems.set(ordered);
    const projectId = this.currentProject().id;
    const orderedIds = ordered.map(i => i.id);
    this.enqueue(() => this.http.put(`${this.baseUrl}/projects/${projectId}/issues/order`, { orderedIds }));
  }
  addNewSprint(): Sprint {
    const sprint: Sprint = { id: crypto.randomUUID(), projectId: this.currentProject().id, name: `${this.currentProject().projectKey} Sprint ${this.sprints().length + 1}`, status: 'future', startDate: new Date().toISOString().slice(0, 10), endDate: new Date(Date.now() + 14 * 86400000).toISOString().slice(0, 10), workItemsCount: 0, totalStoryPoints: 0 };
    this.sprints.update(items => [...items, sprint]);
    this.enqueue(() => this.http.post(`${this.baseUrl}/projects/${sprint.projectId}/sprints`, sprint)); return sprint;
  }
  private patchSprint(id: string, changes: Partial<Sprint>): void {
    const sprint = this.sprints().find(s => s.id === id); if (!sprint) return;
    const updated = { ...sprint, ...changes };
    this.sprints.update(items => items.map(s => s.id === id ? updated : s));
    this.enqueue(() => this.http.put(`${this.baseUrl}/sprints/${id}`, updated));
  }
  updateSprintStatus(id: string, status: Sprint['status']): void { this.patchSprint(id, { status }); }
  updateSprintGoal(id: string, goal: string): void { this.patchSprint(id, { goal }); }
  updateSprintInfo(id: string, name: string, startDate?: string, endDate?: string, goal?: string): void {
    this.patchSprint(id, { name, ...(startDate ? { startDate } : {}), ...(endDate ? { endDate } : {}), ...(goal !== undefined ? { goal } : {}) });
  }
  deleteSprint(id: string): void {
    const sprint = this.sprints().find(s => s.id === id);
    if (!sprint) return;
    this.sprints.update(items => items.filter(s => s.id !== id));
    this.workItems.update(items => items.map(i =>
      i.sprintId === id
        ? { ...i, sprintId: undefined, sprintName: 'Backlog Pool', updatedAt: new Date().toISOString() }
        : i
    ));
    this.enqueue(() => this.http.delete(`${this.baseUrl}/sprints/${id}`));
  }
  moveSprintItemsToBacklog(id: string): void { this.workItems().filter(i => i.sprintId === id).forEach(i => this.updateWorkItemSprint(i.id, '', 'Backlog')); }
  getSprintMessages(sprintId: string): Observable<SprintMessage[]> {
    return this.http.get<SprintMessage[]>(`${environment.apiBaseUrl}/sprints/${sprintId}/messages`);
  }
  sendSprintMessage(sprintId: string, content: string): Observable<SprintMessage> {
    return this.http.post<SprintMessage>(`${environment.apiBaseUrl}/sprints/${sprintId}/messages`, { content });
  }
  deleteSprintMessage(sprintId: string, messageId: string): Observable<void> {
    return this.http.delete<void>(`${environment.apiBaseUrl}/sprints/${sprintId}/messages/${messageId}`);
  }
  addNewProject(request: { name: string; projectKey: string; type?: string; description?: string }): Project {
    // Retained for callers that stage a project locally; real creation uses createProject().
    return { ...this.emptyProject, ...request, id: crypto.randomUUID() };
  }
  addWorkItem(request: Partial<WorkItem>): WorkItem {
    if (!this.currentProject().id) throw new Error('Hãy chọn hoặc tạo dự án trước.');
    if (request.sprintId === 'sp-backlog') request = { ...request, sprintId: undefined };
    if (!request.sprintId && request.sprintName && request.sprintName !== 'Backlog' && request.sprintName !== 'Backlog Pool') {
      request = { ...request, sprintId: this.sprints().find(s => s.name === request.sprintName)?.id };
    }
    if (request.assigneeName && !request.assigneeId) {
      const m = this.currentProject().members?.find(x => x.displayName === request.assigneeName);
      if (m) request = { ...request, assigneeId: m.userId };
    }
    if (request.epicName && !request.epicId) {
      const e = this.epics().find(x => x.name === request.epicName);
      if (e) request = { ...request, epicId: e.id };
    }
    const initial = this.projectStatuses().find(s => s.isInitial) ?? this.projectStatuses()[0];
    const item: WorkItem = { ...request, id: crypto.randomUUID(), projectId: this.currentProject().id, issueKey: 'Đang lưu…', title: request.title || 'Công việc mới', statusId: initial?.id ?? '', statusName: request.statusName ?? initial?.name ?? 'To Do', issueType: request.issueType ?? 'Task', priority: request.priority ?? 'Medium', storyPoints: request.storyPoints ?? 0, reporterName: 'Tôi', createdAt: new Date().toISOString(), comments: [], activities: [] };
    this.workItems.update(items => [item, ...items]); this.persist(item, true); return item;
  }
  addCommentToTask(id: string, content: string): void {
    this.enqueue(() => this.http.post(`${this.baseUrl}/issues/${id}/comments`, { content }));
  }
  getIssue(id: string): Observable<WorkItem> { return this.http.get<WorkItem>(`${this.baseUrl}/issues/${id}`); }
  saveIssue(item: WorkItem): Observable<WorkItem> { return this.http.put<WorkItem>(`${this.baseUrl}/issues/${item.id}`, { ...item, parentId: item.parentId || null, assigneeId: item.assigneeId || null, epicId: item.epicId || null, sprintId: item.sprintId || null, labels: item.labels ?? [] }); }
  createIssue(projectId: string, item: Partial<WorkItem>): Observable<WorkItem> { return this.http.post<WorkItem>(`${this.baseUrl}/projects/${projectId}/issues`, item); }
  postComment(id: string, content: string, mentionedUserIds?: string[]): Observable<WorkItem> {
    return this.http.post<WorkItem>(`${this.baseUrl}/issues/${id}/comments`, { content, mentionedUserIds: mentionedUserIds ?? [] }).pipe(
      tap(updated => {
        if (updated) {
          this.workItems.update(items => items.map(i => String(i.id).toLowerCase() === String(updated.id).toLowerCase() ? updated : i));
          if (this.activeDrawerTask() && String(this.activeDrawerTask()!.id).toLowerCase() === String(updated.id).toLowerCase()) {
            this.activeDrawerTask.set(updated);
          }
        }
      })
    );
  }
  uploadAttachment(id: string, file: File): Observable<unknown> {
    const body = new FormData(); body.append('file', file); return this.http.post(`${this.baseUrl}/issues/${id}/attachments`, body);
  }
  downloadAttachment(id: string): Observable<Blob> { return this.http.get(`${this.baseUrl}/attachments/${id}`, { responseType: 'blob' }); }
  deleteAttachment(id: string): Observable<void> { return this.http.delete<void>(`${this.baseUrl}/attachments/${id}`); }
  addCriterion(id: string, content: string): Observable<unknown> { return this.http.post(`${this.baseUrl}/issues/${id}/criteria`, { content }); }
  updateCriterion(id: string, content: string, isMet: boolean): Observable<unknown> { return this.http.put(`${this.baseUrl}/criteria/${id}`, { content, isMet }); }
  deleteCriterion(id: string): Observable<void> { return this.http.delete<void>(`${this.baseUrl}/acceptance-criteria/${id}`); }
  refreshWorkItem(id: string): Observable<WorkItem> {
    return this.getIssue(id).pipe(
      tap(updated => {
        if (!updated) return;
        this.workItems.update(items => items.map(i => String(i.id).toLowerCase() === String(updated.id).toLowerCase() ? updated : i));
        if (this.activeDrawerTask() && String(this.activeDrawerTask()!.id).toLowerCase() === String(updated.id).toLowerCase()) {
          this.activeDrawerTask.set(updated);
        }
      })
    );
  }

  // HTTP API Operations
  getOrganizations(): Observable<Organization[]> {
    return this.http.get<Organization[]>(`${this.baseUrl}/organizations`);
  }

  createOrganization(req: CreateOrganizationRequest): Observable<Organization> {
    return this.http.post<Organization>(`${this.baseUrl}/organizations`, req);
  }

  getProjects(): Observable<Project[]> {
    return this.http.get<Project[]>(`${this.baseUrl}/projects`).pipe(tap(projects => {
      this.allProjectsList.set(projects);
      const selected = this.currentProject().id || (typeof sessionStorage !== 'undefined' ? sessionStorage.getItem('projectmgmt.selected-project') : null);
      const next = projects.find(p => p.id === selected) ?? projects[0] ?? this.emptyProject;
      const tabTitle = next.boardTabTitle
        || next.workflowName
        || (next.boardName ? next.boardName.replace(/^Bảng\s+/i, '').trim() : '')
        || (next.managementType === 'Kanban' || next.type === 'Kanban' ? 'Kanban' : 'Scrum');
      const bName = next.boardName || `Bảng ${tabTitle}`;
      const normalizedNext: Project = {
        ...next,
        boardTabTitle: tabTitle,
        workflowName: tabTitle,
        boardName: bName,
        type: next.boardType || next.managementType || next.type || 'Scrum',
        managementType: next.boardType || next.managementType || next.type || 'Scrum'
      };
      this.currentProject.set(next.id === this.currentProject().id ? { ...this.currentProject(), ...normalizedNext } : normalizedNext);
    }));
  }

  selectProject(project: Project): void {
    const tabTitle = project.boardTabTitle
      || project.workflowName
      || (project.boardName ? project.boardName.replace(/^Bảng\s+/i, '').trim() : '')
      || (project.managementType === 'Kanban' || project.type === 'Kanban' ? 'Kanban' : 'Scrum');
    const bName = project.boardName || `Bảng ${tabTitle}`;
    const normalized: Project = {
      ...project,
      boardTabTitle: tabTitle,
      workflowName: tabTitle,
      boardName: bName,
      type: project.boardType || project.managementType || project.type || 'Scrum',
      managementType: project.boardType || project.managementType || project.type || 'Scrum'
    };
    if (typeof sessionStorage !== 'undefined' && project.id) {
      sessionStorage.setItem('projectmgmt.selected-project', project.id);
    }
    this.currentProject.set(normalized);
  }

  createProject(req: CreateProjectRequest): Observable<Project> {
    return this.http.post<Project>(`${this.baseUrl}/projects`, req).pipe(tap(project => {
      this.cacheProject(project);
      this.currentProject.set(project);
    }));
  }

  loadProjectMembers(projectId: string): Observable<ProjectMember[]> {
    return this.http.get<{ success?: boolean; members?: Array<{ userId?: string; roleId?: string; roleName?: string; fullName?: string; email?: string; avatarUrl?: string; grantedAt?: string }> }>(
      `${this.baseUrl}/projects/${projectId}/members`
    ).pipe(
      map(res => {
        const members: ProjectMember[] = (res.members ?? []).map(m => ({
          id: m.userId || `m-${Date.now()}`,
          userId: m.userId || '',
          displayName: m.fullName || m.email || 'Thành viên',
          email: m.email || '',
          avatarUrl: resolveAvatarUrl(m.avatarUrl) || undefined,
          role: this.mapBackendRoleToProjectMemberRole(m.roleName),
          joinedAt: m.grantedAt ? new Date(m.grantedAt).toLocaleDateString('vi-VN') : 'Vừa xong'
        }));
        const current = this.currentProject();
        if (current && current.id === projectId) {
          this.currentProject.set({ ...current, members });
        }
        this.allProjectsList.update(list => list.map(p => p.id === projectId ? { ...p, members } : p));
        return members;
      })
    );
  }

  getCandidateOrgMembers(projectId: string): Observable<Array<{ userId: string; email: string; displayName: string; avatarUrl?: string | null }>> {
    return this.http.get<Array<{ userId: string; email: string; displayName: string; avatarUrl?: string | null }>>(
      `${this.baseUrl}/projects/${projectId}/members/candidate-org-members`
    );
  }

  inviteProjectMember(projectId: string, userId: string, roleId: string): Observable<unknown> {
    return this.http.post(`${this.baseUrl}/projects/${projectId}/members`, { userId, roleId }).pipe(
      tap(() => {
        this.loadProjectMembers(projectId).subscribe({ error: () => undefined });
      })
    );
  }

  changeProjectMemberRole(projectId: string, userId: string, roleId: string): Observable<unknown> {
    return this.http.put(`${this.baseUrl}/projects/${projectId}/members/${userId}/role`, { roleId }).pipe(
      tap(() => {
        this.loadProjectMembers(projectId).subscribe({ error: () => undefined });
      })
    );
  }

  removeProjectMember(projectId: string, userId: string): Observable<unknown> {
    return this.http.delete(`${this.baseUrl}/projects/${projectId}/members/${userId}`).pipe(
      tap(() => {
        this.loadProjectMembers(projectId).subscribe({ error: () => undefined });
      })
    );
  }

  getRoles(scope = 'Project'): Observable<Array<{ id: string; name: string; code: string; description?: string; isPreset?: boolean; isActive?: boolean }>> {
    return this.http.get<{ success?: boolean; items?: Array<{ roleId?: string; name?: string; description?: string; isPreset?: boolean; isActive?: boolean }> }>(
      `${this.baseUrl}/roles`,
      { params: { scope } }
    ).pipe(
      map(res => (res.items ?? [])
        .filter(r => r.isActive !== false)
        .map(r => ({
          id: r.roleId || '',
          name: r.name || '',
          code: (r.name || '').toUpperCase().replace(/\s+/g, '_'),
          description: r.description,
          isPreset: r.isPreset ?? false,
          isActive: r.isActive ?? true
        })))
    );
  }

  mapBackendRoleToProjectMemberRole(roleName?: string | null): ProjectMember['role'] {
    if (!roleName) return 'Developer';
    const lower = roleName.toLowerCase();
    if (lower.includes('manager') || lower.includes('lead') || lower.includes('owner') || lower.includes('admin')) {
      return 'Project Lead';
    }
    if (lower.includes('scrum')) return 'Scrum Master';
    if (lower.includes('qa') || lower.includes('test')) return 'QA Engineer';
    if (lower.includes('view')) return 'Viewer';
    return 'Developer';
  }

  addProjectMember(memberReq: Pick<ProjectMember, 'displayName' | 'email' | 'role'>): Observable<boolean> {
    const projectId = this.currentProject().id;
    return this.http.post(`${this.baseUrl}/projects/${projectId}/members/invite`, { email: memberReq.email, roleName: memberReq.role }).pipe(tap(() => this.loadWorkspace(projectId)), map(() => true));
  }

  getUsers(): Observable<UserDisplayInfo[]> {
    return this.http.get<UserDisplayInfo[]>(`${this.baseUrl}/users`).pipe(
      map(apiUsers => (apiUsers || []).filter(u => !u.userId.startsWith('11111111-0000-0000-0000')).map(u => ({
        ...u,
        avatarUrl: resolveAvatarUrl(u.avatarUrl) || undefined
      }))),
      catchError(err => {
        console.error('Không thể lấy danh sách người dùng từ API:', err);
        return of([]);
      })
    );
  }

  getProjectById(id: string): Observable<Project> {
    return this.http.get<Project>(`${this.baseUrl}/projects/${id}`).pipe(tap(project => this.cacheProject(project)));
  }

  updateProject(id: string, req: UpdateProjectRequest): Observable<Project> {
    return this.http.put<Project>(`${this.baseUrl}/projects/${id}`, req).pipe(tap(project => this.cacheProject(project)));
  }

  deleteProject(id: string): Observable<boolean> {
    return this.http.delete<void>(`${this.baseUrl}/projects/${id}`).pipe(tap(() => {
      this.allProjectsList.update(projects => projects.filter(p => p.id !== id));
      if (this.currentProject().id === id) this.currentProject.set(this.allProjectsList()[0] ?? this.emptyProject);
    }), map(() => true));
  }

  private cacheProject(project: Project): void {
    this.allProjectsList.update(projects => {
      const exists = projects.some(p => p.id === project.id);
      return exists ? projects.map(p => p.id === project.id ? project : p) : [...projects, project];
    });
    if (this.currentProject().id === project.id) this.currentProject.update(current => ({ ...current, ...project }));
  }

  getIssueTypes(projectId: string): Observable<CustomIssueType[]> {
    return this.http.get<{ id: string; name: string; icon?: string; iconKey?: string; color?: string; colorHex?: string; hierarchyLevel?: number; isSubtask?: boolean; orderIndex?: number; isCustom?: boolean }[]>(`${this.baseUrl}/projects/${projectId}/issue-types`).pipe(
      map(types => types.map(t => ({
        id: t.id,
        name: t.name,
        icon: t.icon ?? t.iconKey ?? 'task_alt',
        color: t.color ?? t.colorHex ?? '#6366F1',
        hierarchyLevel: t.hierarchyLevel,
        isSubtask: t.isSubtask,
        orderIndex: t.orderIndex,
        isCustom: t.isCustom
      }))),
      tap(types => {
        if (this.currentProject().id === projectId) {
          this.customIssueTypes.set(types);
        }
      }),
      catchError(() => of([]))
    );
  }

  addCustomIssueType(name: string, icon: string, color: string, isSubtask?: boolean, hierarchyLevel?: number): Observable<CustomIssueType> {
    const projectId = this.currentProject().id;
    const body: Record<string, unknown> = { name, icon, color };
    if (isSubtask !== undefined) body['isSubtask'] = isSubtask;
    if (hierarchyLevel !== undefined) body['hierarchyLevel'] = hierarchyLevel;
    return this.http.post<CustomIssueType>(`${this.baseUrl}/projects/${projectId}/issue-types`, body).pipe(
      tap(type => { if (this.currentProject().id === projectId) this.customIssueTypes.update(types => [...types, type]); })
    );
  }

  updateCustomIssueType(projectId: string, id: string, name: string, icon: string, color: string, isSubtask = false, hierarchyLevel = 2): Observable<CustomIssueType> {
    return this.http.put<CustomIssueType>(`${this.baseUrl}/projects/${projectId}/issue-types/${id}`, { name, icon, color, isSubtask, hierarchyLevel }).pipe(
      tap(updated => {
        if (this.currentProject().id === projectId) {
          this.customIssueTypes.update(types => types.map(t => t.id === id ? updated : t));
          this.workItems.update(items => items.map(item =>
            (item.issueTypeId === id || (item.issueType || '').toLowerCase() === updated.name.toLowerCase())
              ? { ...item, issueTypeIcon: updated.icon, issueTypeColor: updated.color }
              : item
          ));
        }
      })
    );
  }

  deleteCustomIssueType(projectId: string, id: string): Observable<boolean> {
    return this.http.delete<void>(`${this.baseUrl}/projects/${projectId}/issue-types/${id}`).pipe(
      tap(() => {
        if (this.currentProject().id === projectId) {
          this.customIssueTypes.update(types => types.filter(t => t.id !== id));
        }
      }),
      map(() => true)
    );
  }

  // --- Project Labels CRUD ---
  getProjectLabels(projectId: string): Observable<ProjectLabel[]> {
    return this.http.get<ProjectLabel[]>(`${this.baseUrl}/projects/${projectId}/labels`).pipe(
      catchError(() => of([]))
    );
  }

  loadProjectLabels(projectId: string): void {
    this.getProjectLabels(projectId).subscribe(labels => this.projectLabels.set(labels));
  }

  createProjectLabel(projectId: string, name: string, colorHex: string): Observable<ProjectLabel> {
    return this.http.post<ProjectLabel>(`${this.baseUrl}/projects/${projectId}/labels`, { name, colorHex }).pipe(
      tap(label => {
        if (this.currentProject().id === projectId) {
          this.projectLabels.update(labels => [...labels, label]);
        }
      })
    );
  }

  updateProjectLabel(id: string, name: string, colorHex: string): Observable<ProjectLabel> {
    return this.http.put<ProjectLabel>(`${this.baseUrl}/labels/${id}`, { name, colorHex }).pipe(
      tap(updated => {
        this.projectLabels.update(labels => labels.map(l => l.id === id ? updated : l));
      })
    );
  }

  deleteProjectLabel(id: string): Observable<boolean> {
    return this.http.delete<void>(`${this.baseUrl}/labels/${id}`).pipe(
      tap(() => {
        this.projectLabels.update(labels => labels.filter(l => l.id !== id));
      }),
      map(() => true)
    );
  }

  // --- Dynamic Project Priorities ---
  getProjectPriorities(projectId: string): Observable<ProjectPriority[]> {
    return this.http.get<ProjectPriority[]>(`${this.baseUrl}/projects/${projectId}/priorities`).pipe(
      tap(priorities => {
        if (priorities && priorities.length > 0) {
          this.projectPriorities.set(priorities);
        }
      })
    );
  }

  loadProjectPriorities(projectId: string): Observable<ProjectPriority[]> {
    return this.getProjectPriorities(projectId);
  }

  getPriorityTemplates(projectId: string): Observable<PriorityTemplate[]> {
    return this.http.get<PriorityTemplate[]>(`${this.baseUrl}/projects/${projectId}/priorities/templates`);
  }

  applyPriorityTemplate(projectId: string, templateId: string): Observable<ProjectPriority[]> {
    return this.http.post<ProjectPriority[]>(`${this.baseUrl}/projects/${projectId}/priorities/apply-template`, { templateId }).pipe(
      tap(priorities => this.projectPriorities.set(priorities))
    );
  }

  createProjectPriority(projectId: string, input: { name: string; level: number; colorHex: string; iconKey?: string | null }): Observable<ProjectPriority> {
    return this.http.post<ProjectPriority>(`${this.baseUrl}/projects/${projectId}/priorities`, input).pipe(
      tap(created => {
        this.projectPriorities.update(list => [...list, created].sort((a, b) => a.level - b.level));
      })
    );
  }

  updateProjectPriority(projectId: string, priorityId: string, input: { name: string; level: number; colorHex: string; iconKey?: string | null }): Observable<ProjectPriority> {
    return this.http.put<ProjectPriority>(`${this.baseUrl}/projects/${projectId}/priorities/${priorityId}`, input).pipe(
      tap(updated => {
        this.projectPriorities.update(list => list.map(p => p.id === priorityId ? updated : p).sort((a, b) => a.level - b.level));
      })
    );
  }

  deleteProjectPriority(projectId: string, priorityId: string): Observable<void> {
    return this.http.delete<void>(`${this.baseUrl}/projects/${projectId}/priorities/${priorityId}`).pipe(
      tap(() => {
        this.projectPriorities.update(list => list.filter(p => p.id !== priorityId));
      })
    );
  }

  resetProjectPriorities(projectId: string): Observable<ProjectPriority[]> {
    return this.http.post<ProjectPriority[]>(`${this.baseUrl}/projects/${projectId}/priorities/reset`, {}).pipe(
      tap(priorities => this.projectPriorities.set(priorities))
    );
  }

  // --- Dynamic Workflow Statuses ---
  getProjectStatuses(projectId: string): Observable<ProjectStatus[]> {
    return this.http.get<ProjectStatus[]>(`${this.baseUrl}/projects/${projectId}/statuses`);
  }

  createWorkflowStatus(projectId: string, input: { name: string; colorHex?: string; category?: string; isInitial?: boolean; isDone?: boolean; isActiveWork?: boolean; isCanceled?: boolean }): Observable<ProjectStatus> {
    return this.http.post<ProjectStatus>(`${this.baseUrl}/projects/${projectId}/statuses`, {
      name: input.name,
      colorHex: input.colorHex ?? '#3B82F6',
      category: input.category ?? (input.isDone ? 'Done' : input.isInitial ? 'ToDo' : 'InProgress'),
      isInitial: !!input.isInitial,
      isDone: !!input.isDone,
      isActiveWork: !!input.isActiveWork,
      isCanceled: !!input.isCanceled
    }).pipe(
      tap(status => {
        if (this.currentProject().id === projectId) {
          this.projectStatuses.update(statuses => this.sortStatuses([...statuses, status]));
        }
      })
    );
  }

  updateWorkflowStatus(projectId: string, id: string, input: { name: string; colorHex?: string; category?: string; isInitial?: boolean; isDone?: boolean; isActiveWork?: boolean; isCanceled?: boolean }): Observable<ProjectStatus> {
    return this.http.put<ProjectStatus>(`${this.baseUrl}/projects/${projectId}/statuses/${id}`, {
      name: input.name,
      colorHex: input.colorHex ?? '#3B82F6',
      category: input.category,
      isInitial: !!input.isInitial,
      isDone: !!input.isDone,
      isActiveWork: !!input.isActiveWork,
      isCanceled: !!input.isCanceled
    }).pipe(
      tap(updated => {
        if (this.currentProject().id === projectId) {
          this.projectStatuses.update(statuses => this.sortStatuses(statuses.map(s => s.id === id ? updated : s)));
        }
      })
    );
  }

  deleteWorkflowStatus(projectId: string, id: string): Observable<boolean> {
    return this.http.delete<void>(`${this.baseUrl}/projects/${projectId}/statuses/${id}`).pipe(
      tap(() => {
        if (this.currentProject().id === projectId) {
          this.projectStatuses.update(statuses => statuses.filter(s => s.id !== id));
        }
      }),
      map(() => true)
    );
  }

  reorderWorkflowStatuses(projectId: string, orderedStatusIds: string[]): Observable<boolean> {
    return this.http.put<void>(`${this.baseUrl}/projects/${projectId}/statuses/reorder`, { orderedStatusIds }).pipe(
      tap(() => {
        if (this.currentProject().id === projectId) {
          this.projectStatuses.update(statuses => {
            const map = new Map(statuses.map(s => [s.id, s]));
            return orderedStatusIds.map((id, idx) => {
              const s = map.get(id);
              return s ? { ...s, orderIndex: idx + 1 } : null!;
            }).filter(Boolean);
          });
        }
      }),
      map(() => true)
    );
  }

  // --- Blocker Management ---
  blockIssue(id: string, reason: string): Observable<WorkItem> {
    return this.http.post<WorkItem>(`${this.baseUrl}/issues/${id}/block`, { reason }).pipe(
      tap(updated => {
        this.workItems.update(items => items.map(i => i.id === id ? { ...i, ...updated, isBlocked: true, blockReason: reason } : i));
        if (this.activeDrawerTask()?.id === id) {
          this.activeDrawerTask.update(curr => curr ? { ...curr, ...updated, isBlocked: true, blockReason: reason } : null);
        }
      })
    );
  }

  unblockIssue(id: string): Observable<WorkItem> {
    return this.http.post<WorkItem>(`${this.baseUrl}/issues/${id}/unblock`, {}).pipe(
      tap(updated => {
        this.workItems.update(items => items.map(i => i.id === id ? { ...i, ...updated, isBlocked: false, blockReason: null, blockedAt: null } : i));
        if (this.activeDrawerTask()?.id === id) {
          this.activeDrawerTask.update(curr => curr ? { ...curr, ...updated, isBlocked: false, blockReason: null, blockedAt: null } : null);
        }
      })
    );
  }

  // --- Spec Hub (Project Documents) ---
  getProjectDocuments(projectId: string): Observable<SpecDocument[]> {
    return this.http.get<SpecDocument[]>(`${this.baseUrl}/projects/${projectId}/documents`).pipe(
      catchError(() => of([]))
    );
  }

  getProjectDocument(id: string): Observable<SpecDocument> {
    return this.http.get<SpecDocument>(`${this.baseUrl}/documents/${id}`);
  }

  getDocument(id: string): Observable<SpecDocument> {
    return this.getProjectDocument(id);
  }

  createProjectDocument(projectId: string, title: string, content: string): Observable<SpecDocument> {
    return this.http.post<SpecDocument>(`${this.baseUrl}/projects/${projectId}/documents`, { title, content });
  }

  updateProjectDocument(id: string, title: string, content: string): Observable<SpecDocument> {
    return this.http.put<SpecDocument>(`${this.baseUrl}/documents/${id}`, { title, content });
  }

  updateProjectDocumentStatus(id: string, status: string): Observable<SpecDocument> {
    return this.http.put<SpecDocument>(`${this.baseUrl}/documents/${id}/status`, { status });
  }

  deleteProjectDocument(id: string): Observable<boolean> {
    return this.http.delete<void>(`${this.baseUrl}/documents/${id}`).pipe(map(() => true));
  }

  // --- Spec Hub File System & Multi-Tab Tree ---
  getSpecTree(projectId: string): Observable<SpecTreeNode[]> {
    return this.http.get<SpecTreeNode[]>(`${this.baseUrl}/projects/${projectId}/documents/tree`);
  }

  createFolder(projectId: string, name: string, parentId?: string | null): Observable<CreatedSpecItem> {
    return this.http.post<CreatedSpecItem>(`${this.baseUrl}/projects/${projectId}/documents/folders`, { name, parentId });
  }

  createTextFile(projectId: string, name: string, content = '', parentId?: string | null): Observable<CreatedSpecItem> {
    return this.http.post<CreatedSpecItem>(`${this.baseUrl}/projects/${projectId}/documents/files/text`, { name, content, parentId });
  }

  uploadSpecFile(projectId: string, file: File, parentId?: string | null): Observable<CreatedSpecItem> {
    const formData = new FormData();
    formData.append('file', file);
    if (parentId) {
      formData.append('parentId', parentId);
    }
    return this.http.post<CreatedSpecItem>(`${this.baseUrl}/projects/${projectId}/documents/files/upload`, formData);
  }

  getFileContent(documentId: string): Observable<SpecFileContent> {
    return this.http.get<SpecFileContent>(`${this.baseUrl}/documents/${documentId}/content`);
  }

  updateTextFileContent(documentId: string, content: string): Observable<{ id: string; name: string; version: number; fileSize: number; updatedAt: string }> {
    return this.http.put<{ id: string; name: string; version: number; fileSize: number; updatedAt: string }>(`${this.baseUrl}/documents/${documentId}/content`, { content });
  }

  renameSpecItem(documentId: string, newName: string): Observable<unknown> {
    return this.http.put<unknown>(`${this.baseUrl}/documents/${documentId}/rename`, { newName });
  }

  deleteSpecItem(documentId: string): Observable<unknown> {
    return this.http.delete<unknown>(`${this.baseUrl}/documents/${documentId}`);
  }

  private getAuthToken(): string {
    const fromStore = this.tokenStore?.getAccessToken();
    if (fromStore) return fromStore;
    if (typeof sessionStorage !== 'undefined') {
      try {
        const item = sessionStorage.getItem('projectmgmt.auth-session') || localStorage.getItem('projectmgmt.auth-session');
        if (item) {
          const parsed = JSON.parse(item);
          if (parsed?.accessToken) return parsed.accessToken;
        }
      } catch {
        // Storage may be unavailable or contain an expired, malformed session.
      }
    }
    return '';
  }

  getDownloadUrl(documentId: string): string {
    const token = this.getAuthToken();
    return `${this.baseUrl}/documents/${documentId}/download${token ? `?access_token=${encodeURIComponent(token)}` : ''}`;
  }

  getRawFileUrl(documentId: string): string {
    const token = this.getAuthToken();
    return `${this.baseUrl}/documents/${documentId}/raw${token ? `?access_token=${encodeURIComponent(token)}` : ''}`;
  }

  moveDocument(documentId: string, newParentId: string | null): Observable<unknown> {
    return this.http.put<unknown>(`${this.baseUrl}/documents/${documentId}/move`, { newParentId });
  }

  uploadMultipleSpecFiles(projectId: string, files: { file: File; relativePath?: string }[], parentId?: string | null): Observable<{ success: boolean; uploadedCount: number; items: CreatedSpecItem[] }> {
    const formData = new FormData();
    for (const item of files) {
      formData.append('files', item.file);
      formData.append('relativePaths', item.relativePath || item.file.name);
    }
    if (parentId) {
      formData.append('parentId', parentId);
    }
    return this.http.post<{ success: boolean; uploadedCount: number; items: CreatedSpecItem[] }>(`${this.baseUrl}/projects/${projectId}/documents/files/upload-multiple`, formData);
  }

  addDocumentComment(documentId: string, content: string, selectedText?: string): Observable<SpecDocumentComment> {
    return this.http.post<SpecDocumentComment>(`${this.baseUrl}/documents/${documentId}/comments`, { content, selectedText });
  }

  extractStoryFromDoc(
    documentId: string,
    title: string,
    excerpt?: string,
    storyPoints = 3,
    acceptanceCriteria: string[] = []
  ): Observable<{ issueId: string; issueKey: string; title: string; storyPoints: number; linkedExcerpt?: string }> {
    return this.http.post<{ issueId: string; issueKey: string; title: string; storyPoints: number; linkedExcerpt?: string }>(
      `${this.baseUrl}/documents/${documentId}/extract-story`,
      { title, excerpt, storyPoints, acceptanceCriteria }
    );
  }

  // --- Scrum Ceremonies: Review, Retro, Rollover ---
  getSprintReviewItems(sprintId: string): Observable<SprintReviewItem[]> {
    return this.http.get<SprintReviewItem[]>(`${this.baseUrl}/sprints/${sprintId}/review-items`);
  }

  acceptStory(issueId: string, feedback?: string): Observable<WorkItem> {
    return this.http.post<WorkItem>(`${this.baseUrl}/issues/${issueId}/accept-story`, { feedback }).pipe(
      tap(updated => {
        this.workItems.update(items => items.map(i => i.id === issueId ? { ...i, ...updated, isDone: true } : i));
      })
    );
  }

  rejectStory(issueId: string, reason: string): Observable<WorkItem> {
    return this.http.post<WorkItem>(`${this.baseUrl}/issues/${issueId}/reject-story`, { reason }).pipe(
      tap(updated => {
        this.workItems.update(items => items.map(i => i.id === issueId ? { ...i, ...updated, isDone: false } : i));
      })
    );
  }

  getRetroCards(sprintId: string): Observable<SprintRetrospectiveCard[]> {
    return this.http.get<SprintRetrospectiveCard[]>(`${this.baseUrl}/sprints/${sprintId}/retro-cards`);
  }

  createRetroCard(sprintId: string, category: 'WentWell' | 'CouldImprove' | 'ActionItem', content: string, isAnonymous: boolean): Observable<SprintRetrospectiveCard> {
    return this.http.post<SprintRetrospectiveCard>(`${this.baseUrl}/sprints/${sprintId}/retro-cards`, { category, content, isAnonymous });
  }

  voteRetroCard(cardId: string): Observable<{ id: string; votesCount: number }> {
    return this.http.post<{ id: string; votesCount: number }>(`${this.baseUrl}/retro-cards/${cardId}/vote`, {});
  }

  convertRetroCardToTask(cardId: string, projectId: string): Observable<{ task: WorkItem }> {
    return this.http.post<{ task: WorkItem }>(`${this.baseUrl}/retro-cards/${cardId}/convert-to-task`, { projectId }).pipe(
      tap(res => {
        if (res?.task) {
          this.workItems.update(items => [res.task, ...items]);
        }
      })
    );
  }

  getSprintCloseSummary(sprintId: string): Observable<SprintCloseSummary> {
    return this.http.get<SprintCloseSummary>(`${this.baseUrl}/sprints/${sprintId}/close-summary`);
  }

  completeSprintAndRollover(sprintId: string, req: { moveToSprintId?: string | null; moveToBacklog: boolean }): Observable<{ success: boolean; closedSprintId: string; rolledOverCount: number }> {
    return this.http.post<{ success: boolean; closedSprintId: string; rolledOverCount: number }>(`${this.baseUrl}/sprints/${sprintId}/complete-and-rollover`, req).pipe(
      tap(() => {
        this.loadWorkspace(this.currentProject().id);
      })
    );
  }

  applyWorkflowTemplateToProject(projectId: string, templateId: string, templateName?: string): Observable<ProjectStatus[]> {
    let resolvedTitle = templateName;
    if (!resolvedTitle) {
      const rawId = templateId.toLowerCase();
      if (rawId.includes('kanban')) resolvedTitle = 'Kanban đơn giản';
      else if (rawId.includes('qa')) resolvedTitle = 'Agile + QA';
      else if (rawId.includes('enterprise')) resolvedTitle = 'Enterprise';
      else if (rawId.includes('scrum')) resolvedTitle = 'Scrum chuẩn';
      else resolvedTitle = templateId.replace('preset-', '');
    }
    const tabTitle = resolvedTitle.replace(/^Bảng\s+/i, '').trim();
    const bName = resolvedTitle.startsWith('Bảng ') ? resolvedTitle : `Bảng ${resolvedTitle}`;
    const isKanban = templateId.toLowerCase().includes('kanban') || resolvedTitle.toLowerCase().includes('kanban');
    const mType = isKanban ? 'Kanban' : 'Scrum';

    return this.http.post<ProjectStatus[]>(`${this.baseUrl}/projects/${projectId}/workflow/template`, { templateId, templateName: resolvedTitle }).pipe(
      tap(statuses => {
        // Cache only a confirmed workflow; blocked storage must not undo API success.
        for (const kind of ['localStorage', 'sessionStorage'] as const) {
          try {
            const storage = typeof window !== 'undefined' ? window[kind] : undefined;
            for (const id of new Set([projectId, projectId.toLowerCase()])) {
              storage?.setItem(`projectmgmt.workflow-template.${id}`, templateId);
              storage?.setItem(`projectmgmt.workflow-name.${id}`, tabTitle);
            }
          } catch {
            // The in-memory project still reflects the persisted server workflow.
          }
        }
        this.currentProject.update(p => p.id === projectId ? ({
          ...p,
          type: mType,
          managementType: mType,
          boardName: bName,
          boardTabTitle: tabTitle,
          workflowName: tabTitle,
          workflowTemplateId: templateId
        }) : p);

        this.allProjectsList.update(list => list.map(item => item.id === projectId ? {
          ...item,
          type: mType,
          managementType: mType,
          boardName: bName,
          boardTabTitle: tabTitle,
          workflowName: tabTitle,
          workflowTemplateId: templateId
        } : item));

        if (this.currentProject().id === projectId) {
          this.projectStatuses.set(this.sortStatuses(statuses));
          this.loadWorkspace(projectId);
        }
      })
    );
  }

  getWorkflowTransitions(projectId: string): Observable<WorkflowTransition[]> {
    return this.http.get<WorkflowTransition[]>(`${this.baseUrl}/projects/${projectId}/workflow/transitions`);
  }

  createWorkflowTransition(projectId: string, req: CreateWorkflowTransitionRequest): Observable<WorkflowTransition> {
    return this.http.post<WorkflowTransition>(`${this.baseUrl}/projects/${projectId}/workflow/transitions`, req);
  }

  deleteWorkflowTransition(id: string): Observable<boolean> {
    return this.http.delete<void>(`${this.baseUrl}/workflow/transitions/${id}`).pipe(map(() => true));
  }

  getBoards(projectId: string): Observable<Board[]> {
    return this.http.get<Board[]>(`${this.baseUrl}/projects/${projectId}/boards`);
  }

  createBoard(projectId: string, req: CreateBoardRequest): Observable<Board> {
    return this.http.post<Board>(`${this.baseUrl}/projects/${projectId}/boards`, req);
  }

  getBoardColumns(boardId: string): Observable<BoardColumn[]> {
    return this.http.get<BoardColumn[]>(`${this.baseUrl}/boards/${boardId}/columns`);
  }

  createBoardColumn(boardId: string, req: CreateBoardColumnRequest): Observable<BoardColumn> {
    return this.http.post<BoardColumn>(`${this.baseUrl}/boards/${boardId}/columns`, req);
  }

  reorderBoardColumns(boardId: string, orderedIds: string[]): Observable<boolean> {
    return this.http.put<void>(`${this.baseUrl}/boards/${boardId}/columns/reorder`, { orderedColumnIds: orderedIds }).pipe(map(() => true));
  }

  deleteBoardColumn(id: string): Observable<boolean> {
    return this.http.delete<void>(`${this.baseUrl}/boards/columns/${id}`).pipe(map(() => true));
  }

  updateBoardColumn(id: string, req: UpdateBoardColumnRequest): Observable<BoardColumn> {
    return this.http.put<BoardColumn>(`${this.baseUrl}/boards/columns/${id}`, req);
  }
}
