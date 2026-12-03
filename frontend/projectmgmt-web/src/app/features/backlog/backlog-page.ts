import { ChangeDetectionStrategy, Component, HostListener, inject, signal, computed, OnInit, AfterViewInit, OnDestroy, ElementRef } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ConnectedPosition, OverlayModule } from '@angular/cdk/overlay';
import { DragDropModule, CdkDragDrop, moveItemInArray } from '@angular/cdk/drag-drop';
import { ActivatedRoute, Router } from '@angular/router';
import { RealtimeService } from '../../core/realtime/realtime.service';
import { apiErrorMessage } from '../../core/http/api-error-message';
import { gsap } from 'gsap';
import {
  ProjectManagementService,
  WorkItem,
  Sprint,
  SprintMessage,
  PlanningPokerSession,
  SprintCloseSummary,
  SprintReviewItem,
  SprintRetrospectiveCard
} from '../../core/services/project-management.service';
import { IdentityService } from '../../core/services/identity.service';
import { ExcelDataService } from '../../core/services/excel-data.service';
import { ToastService } from '../../core/services/toast.service';
import { AiQuickActionService } from '../../core/services/ai-quick-action.service';
import { ContextMenuComponent, ContextMenuItemAction } from '../../shared/components/context-menu.component';

import { NoProjectStateComponent } from '../../shared/components/no-project-state/no-project-state.component';
import { AiDecomposeModalComponent } from './components/ai-decompose-modal/ai-decompose-modal';
import { PriorityRankingModalComponent } from './components/priority-ranking-modal/priority-ranking-modal';
import { SprintAllocationModalComponent } from './components/sprint-allocation-modal/sprint-allocation-modal';

@Component({
  selector: 'app-backlog-page',
  standalone: true,
  imports: [CommonModule, FormsModule, OverlayModule, DragDropModule, ContextMenuComponent, NoProjectStateComponent, AiDecomposeModalComponent, PriorityRankingModalComponent, SprintAllocationModalComponent],
  templateUrl: './backlog-page.html',
  styleUrl: './backlog-page.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class BacklogPage implements OnInit, AfterViewInit, OnDestroy {
  private el = inject<ElementRef<HTMLElement>>(ElementRef);
  private entranceTween: gsap.core.Tween | null = null;
  private readonly identityService = inject(IdentityService);
  readonly projectService = inject(ProjectManagementService);
  readonly excelService = inject(ExcelDataService);
  readonly toastService = inject(ToastService);
  readonly aiQuickAction = inject(AiQuickActionService);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly realtimeService = inject(RealtimeService);

  // Sprint Chat & Real-time Discussion State
  readonly sprintMessages = signal<SprintMessage[]>([]);
  readonly isChatLoading = signal<boolean>(false);
  readonly isSendingMessage = signal<boolean>(false);
  readonly chatInputText = signal<string>('');
  private sprintChatUnsubscribe?: () => void;

  readonly projectMembers = computed(() => this.projectService.currentProject()?.members ?? []);

  readonly canManageSprints = this.projectService.canManageSprints;
  readonly canUseAiAssistant = this.projectService.canUseAiAssistant;
  readonly canCreateIssue = this.projectService.canCreateIssue;
  readonly canEditIssue = this.projectService.canEditIssue;
  readonly canDeleteIssue = this.projectService.canDeleteIssue;
  readonly canTransitionIssue = this.projectService.canTransitionIssue;
  readonly canAssignIssue = this.projectService.canAssignIssue;
  readonly canRankBacklog = this.projectService.canRankBacklog;
  readonly canAiBreakdown = this.projectService.canAiBreakdown;
  readonly canAiAssign = this.projectService.canAiAssign;

  // Search & Filter State
  searchQuery = signal<string>('');
  selectedTypeFilter = signal<string | null>(null);
  selectedPriorityFilter = signal<string | null>(null);
  selectedAssigneeFilter = signal<string | null>(null);
  selectedEpicFilter = signal<string | null>(null);
  onlyMineFilter = signal<boolean>(false);

  // Context Menu State
  contextMenuVisible = signal<boolean>(false);
  contextMenuX = signal<number>(0);
  contextMenuY = signal<number>(0);
  contextMenuItem = signal<WorkItem | null>(null);

  // Filter Popover Menu Toggle
  isFilterMenuOpen = signal<boolean>(false);

  // Epic Panel State
  isEpicPanelOpen = signal<boolean>(false);
  showNewEpicModal = signal<boolean>(false);
  newEpicName = '';
  newEpicColor = 'purple';

  // AI Decompose & Prioritization Modal State
  showAiDecomposeModal = signal<boolean>(false);
  showPriorityRankingModal = signal<boolean>(false);
  showSprintAllocationModal = signal<boolean>(false);

  openAiDecomposeModal(): void {
    this.showAiDecomposeModal.set(true);
  }

  openPriorityRankingModal(): void {
    this.showPriorityRankingModal.set(true);
  }

  openSprintAllocationModal(): void {
    this.showSprintAllocationModal.set(true);
  }

  onAiProposalApplied(): void {
    this.showAiDecomposeModal.set(false);
    this.onAiDataChanged();
  }

  onPriorityRankingApplied(): void {
    this.showPriorityRankingModal.set(false);
    this.onAiDataChanged();
  }

  onSprintAllocationApplied(): void {
    this.showSprintAllocationModal.set(false);
    this.onAiDataChanged();
  }

  onAiDataChanged(): void {
    const proj = this.projectService.currentProject();
    if (proj?.id) {
      this.projectService.loadWorkspace(proj.id);
      this.projectService.loadProjectLabels(proj.id);
    }
  }

  // Sub-task Inline Expansion State
  expandedSubtasks = signal<Record<string, boolean>>({});
  activeSubtaskInputId = signal<string | null>(null);
  subtaskTitleMap: Record<string, string> = {};

  // Inline Quick Task Creation per Sprint
  inlineTaskTitleMap: Record<string, string> = {};
  inlineTaskTypeMap: Record<string, string> = { 'sp-backlog': 'Story' };
  activeInlineSprintId = signal<string | null>(null);

  toggleInlineCreate(sprintId: string): void {
    if (!this.canCreateIssue()) return;
    if (this.activeInlineSprintId() === sprintId) {
      this.activeInlineSprintId.set(null);
    } else {
      if (!this.inlineTaskTypeMap[sprintId]) {
        this.inlineTaskTypeMap[sprintId] = 'Story';
      }
      this.activeInlineSprintId.set(sprintId);
    }
  }

  getIssueTypeColorClass(type: string): string {
    switch ((type || '').toLowerCase()) {
      case 'story': return 'text-emerald-600';
      case 'task': return 'text-blue-600';
      case 'bug': return 'text-rose-600';
      case 'epic': return 'text-violet-600';
      case 'sub-task':
      case 'subtask': return 'text-slate-500';
      default: return 'text-blue-600';
    }
  }

  // Quick Action Row Dropdown Menu State
  activeMenuTaskId = signal<string | null>(null);
  activeStatusDropdownTaskId = signal<string | null>(null);
  activeEpicDropdownTaskId = signal<string | null>(null);

  readonly startAlignedOverlayPositions: ConnectedPosition[] = [
    { originX: 'start', originY: 'bottom', overlayX: 'start', overlayY: 'top', offsetY: 8 },
    { originX: 'start', originY: 'top', overlayX: 'start', overlayY: 'bottom', offsetY: -8 },
    { originX: 'end', originY: 'bottom', overlayX: 'end', overlayY: 'top', offsetY: 8 },
    { originX: 'end', originY: 'top', overlayX: 'end', overlayY: 'bottom', offsetY: -8 },
  ];

  readonly endAlignedOverlayPositions: ConnectedPosition[] = [
    { originX: 'end', originY: 'bottom', overlayX: 'end', overlayY: 'top', offsetY: 8 },
    { originX: 'end', originY: 'top', overlayX: 'end', overlayY: 'bottom', offsetY: -8 },
    { originX: 'start', originY: 'bottom', overlayX: 'start', overlayY: 'top', offsetY: 8 },
    { originX: 'start', originY: 'top', overlayX: 'start', overlayY: 'bottom', offsetY: -8 },
  ];

  readonly hasActivePopover = computed(() => {
    return !!(this.activeMenuTaskId() || this.activeStatusDropdownTaskId() || this.activeEpicDropdownTaskId());
  });

  isRowPopoverActive(taskId: string): boolean {
    return this.activeMenuTaskId() === taskId ||
      this.activeStatusDropdownTaskId() === taskId ||
      this.activeEpicDropdownTaskId() === taskId;
  }

  hasSprintActivePopover(sprintId: string): boolean {
    const activeId = this.activeMenuTaskId() || this.activeStatusDropdownTaskId() || this.activeEpicDropdownTaskId();
    if (!activeId) return false;
    const task = this.workItems().find(w => w.id === activeId);
    return task?.sprintId === sprintId;
  }


  // Inline Task Title Edit State
  editingTaskId = signal<string | null>(null);
  editingTaskTitle = signal<string>('');
  editingStoryPointsTaskId = signal<string | null>(null);
  editingStoryPointsValue = signal<number>(0);

  // Inline Sprint Edit State
  editingSprintId = signal<string | null>(null);
  editingSprintName = signal<string>('');
  editingSprintGoal = signal<string>('');
  editingStartDate = signal<string>('');
  editingEndDate = signal<string>('');

  // Bulk Selection State
  selectedTaskIds = signal<string[]>([]);

  // Service Signals
  readonly sprints = this.projectService.sprints;
  readonly workItems = this.projectService.workItems;
  readonly epics = this.projectService.epics;
  readonly workflowStatuses = this.projectService.orderedStatuses;
  readonly statusNames = computed(() => {
    const s = this.workflowStatuses().map(st => st.name);
    return s.length > 0 ? s : ['To Do', 'In Progress', 'Code Review', 'Done'];
  });
  readonly issueTypes = computed(() => {
    const custom = this.projectService.customIssueTypes().map(t => t.name);
    return custom.length > 0 ? custom : ['Story', 'Task', 'Bug', 'Epic', 'Sub-task'];
  });
  readonly creatableIssueTypes = computed(() => {
    const custom = this.projectService.customIssueTypes()
      .filter(t => !t.isSubtask && t.name.toLowerCase() !== 'epic' && t.name.toLowerCase() !== 'subtask' && t.name.toLowerCase() !== 'sub-task')
      .map(t => t.name);
    return custom.length > 0 ? custom : ['Story', 'Task', 'Bug'];
  });

  ngOnInit(): void {
    const currentProj = this.projectService.currentProject();
    if (currentProj?.id && (!currentProj.members || currentProj.members.length === 0)) {
      this.projectService.loadProjectMembers(currentProj.id).subscribe();
    }

    this.route.queryParams.subscribe(params => {
      const sprintId = params['sprintId'];
      const openChat = params['openChat'];
      if (sprintId && openChat === 'true') {
        const targetSprint = this.sprints().find(s => s.id === sprintId);
        if (targetSprint) {
          this.openSprintDetail(targetSprint);
        }
      }
    });
  }

  ngAfterViewInit(): void {
    if (!window.matchMedia('(prefers-reduced-motion: reduce)').matches) {
      const sections = this.el.nativeElement.querySelectorAll<HTMLElement>('.sprint-section');
      if (sections.length) {
        this.entranceTween = gsap.fromTo(
          sections,
          { opacity: 0, y: 16 },
          {
            opacity: 1,
            y: 0,
            duration: 0.4,
            stagger: 0.08,
            ease: 'power2.out',
            clearProps: 'transform,opacity'
          }
        );
      }
    }
  }

  ngOnDestroy(): void {
    this.entranceTween?.kill();
    this.closeSprintDetail();
  }

  // Has active filter applied
  readonly hasActiveFilters = computed(() => {
    return !!(
      this.selectedTypeFilter() ||
      this.selectedPriorityFilter() ||
      this.selectedAssigneeFilter() ||
      this.selectedEpicFilter() ||
      this.onlyMineFilter()
    );
  });

  // Filtered WorkItems List
  readonly filteredWorkItems = computed(() => {
    let items = this.workItems();
    const query = this.searchQuery().trim().toLowerCase();
    const typeFilter = this.selectedTypeFilter();
    const priorityFilter = this.selectedPriorityFilter();
    const assigneeFilter = this.selectedAssigneeFilter();
    const epicFilter = this.selectedEpicFilter();
    const onlyMine = this.onlyMineFilter();

    if (query) {
      items = items.filter(i =>
        i.title.toLowerCase().includes(query) ||
        i.issueKey.toLowerCase().includes(query) ||
        (i.epicName && i.epicName.toLowerCase().includes(query))
      );
    }

    if (onlyMine) {
      const myName = this.identityService.authState().currentUser?.displayName;
      if (myName) {
        items = items.filter(i => i.assigneeName === myName);
      }
    }

    if (assigneeFilter) {
      items = items.filter(i => i.assigneeName === assigneeFilter);
    }

    if (typeFilter) {
      items = items.filter(i => i.issueType === typeFilter);
    }

    if (priorityFilter) {
      items = items.filter(i => i.priority === priorityFilter);
    }

    if (epicFilter) {
      items = items.filter(i => i.epicName === epicFilter);
    }

    return items;
  });

  // CDK Drag and Drop across Sprints & Backlog:
  // Kéo thả thay đổi vị trí trong Sprint hoặc di chuyển qua lại giữa các Sprint & Backlog;
  // Nếu thả ra ngoài danh sách, CDK tự động hoàn vị trí ban đầu.
  onSprintDrop(event: CdkDragDrop<WorkItem[]>, targetSprintId: string, targetSprintName: string): void {
    if (event.previousContainer === event.container) {
      if (!this.canRankBacklog()) {
        event.item.reset();
        return;
      }
      if (event.previousIndex !== event.currentIndex) {
        const list = [...event.container.data];
        moveItemInArray(list, event.previousIndex, event.currentIndex);
        this.projectService.reorderWorkItems(list.map(i => i.id));
      } else {
        event.item.reset();
      }
      return;
    }

    if (!this.canEditIssue() && !this.canManageSprints()) {
      event.item.reset();
      return;
    }

    const item = event.item.data as WorkItem;
    if (!item) {
      event.item.reset();
      return;
    }

    const newSprintId = targetSprintId === 'sp-backlog' ? '' : targetSprintId;
    const newSprintName = targetSprintId === 'sp-backlog' ? 'Backlog Pool' : targetSprintName;

    this.projectService.updateWorkItemSprint(item.id, newSprintId, newSprintName);
  }

  // Context Menu Handlers
  onContextMenu(event: MouseEvent, item: WorkItem): void {
    event.preventDefault();
    event.stopPropagation();
    this.contextMenuX.set(event.clientX);
    this.contextMenuY.set(event.clientY);
    this.contextMenuItem.set(item);
    this.contextMenuVisible.set(true);
  }

  onContextMenuAction(event: ContextMenuItemAction): void {
    const item = this.contextMenuItem();
    if (!item) return;

    switch (event.action) {
      case 'status':
        if (event.value && this.canTransitionIssue()) {
          this.projectService.updateWorkItemStatus(item.id, event.value);
        }
        break;

      case 'assign': {
        if (!this.canAssignIssue()) break;
        const myName = this.identityService.authState().currentUser?.displayName || 'Tôi';
        this.projectService.updateWorkItemAssignee(item.id, myName);
        break;
      }

      case 'ai-breakdown':
        if (!this.canAiBreakdown()) break;
        this.aiQuickAction.triggerBreakdown(item);
        break;

      case 'ai-assign':
        if (!this.canAiAssign()) break;
        this.aiQuickAction.triggerAssignSuggestion(item);
        break;

      case 'copy':
        navigator.clipboard?.writeText?.(`${item.issueKey}: ${item.title}`);
        this.toastService.success('Đã sao chép', `Đã sao chép [${item.issueKey}] vào bộ nhớ tạm.`);
        break;

      case 'delete':
        if (!this.canDeleteIssue()) break;
        this.projectService.deleteWorkItem(item.id);
        this.toastService.warning('Đã Xóa', `Đã xóa [${item.issueKey}]`);
        break;
    }
  }

  resetFilters(): void {
    this.selectedTypeFilter.set(null);
    this.selectedPriorityFilter.set(null);
    this.selectedAssigneeFilter.set(null);
    this.selectedEpicFilter.set(null);
    this.onlyMineFilter.set(false);
    this.searchQuery.set('');
    this.isFilterMenuOpen.set(false);
  }

  closeAllPopups(): void {
    this.isFilterMenuOpen.set(false);
    this.isEpicPanelOpen.set(false);
    this.contextMenuVisible.set(false);
    this.activeMenuTaskId.set(null);
    this.activeStatusDropdownTaskId.set(null);
    this.activeEpicDropdownTaskId.set(null);
    this.activeInlineSprintId.set(null);
    this.activeSubtaskInputId.set(null);
    this.editingSprintId.set(null);
    this.editingTaskId.set(null);
    this.editingStoryPointsTaskId.set(null);
  }

  startEditingTaskTitle(item: WorkItem, event?: Event): void {
    if (event) event.stopPropagation();
    if (!this.canEditIssue()) return;
    this.editingTaskId.set(item.id);
    this.editingTaskTitle.set(item.title);
  }

  saveEditingTaskTitle(taskId: string): void {
    if (!this.canEditIssue()) {
      this.editingTaskId.set(null);
      return;
    }
    const title = this.editingTaskTitle().trim();
    if (title) {
      const item = this.workItems().find(task => task.id === taskId);
      if (item) this.projectService.updateWorkItem({ ...item, title });
    }
    this.editingTaskId.set(null);
  }

  startEditingStoryPoints(item: WorkItem, event?: Event): void {
    event?.stopPropagation();
    if (!this.canEditIssue()) return;
    this.editingStoryPointsTaskId.set(item.id);
    this.editingStoryPointsValue.set(item.storyPoints ?? 0);
  }

  saveStoryPoints(taskId: string, event?: Event): void {
    event?.stopPropagation();
    if (!this.canEditIssue()) {
      this.editingStoryPointsTaskId.set(null);
      return;
    }
    const value = Math.max(0, Math.min(999, Number(this.editingStoryPointsValue()) || 0));
    this.projectService.updateWorkItemStoryPoints(taskId, value);
    this.editingStoryPointsTaskId.set(null);
  }

  updateInlinePriorityNext(taskId: string, currentPriority: WorkItem['priority'], event?: Event): void {
    if (event) event.stopPropagation();
    if (!this.canEditIssue()) return;
    const priorities = this.projectService.projectPriorities();
    if (priorities && priorities.length > 0) {
      const names = priorities.map(p => p.name);
      const idx = names.findIndex(n => n.toLowerCase() === (currentPriority || '').toLowerCase());
      const nextIdx = (idx + 1) % names.length;
      this.projectService.updateWorkItemPriority(taskId, names[nextIdx] as any);
    } else {
      const map: Record<string, string> = {
        'Low': 'Medium',
        'Medium': 'High',
        'High': 'Urgent',
        'Urgent': 'Low',
        'Highest': 'High',
        'Lowest': 'Low'
      };
      const nextP = map[currentPriority] || 'Medium';
      this.projectService.updateWorkItemPriority(taskId, nextP as any);
    }
  }

  toggleStatusDropdown(taskId: string, event: Event): void {
    event.stopPropagation();
    if (!this.canTransitionIssue()) return;
    this.activeStatusDropdownTaskId.update(curr => curr === taskId ? null : taskId);
    this.activeEpicDropdownTaskId.set(null);
    this.activeMenuTaskId.set(null);
    this.isFilterMenuOpen.set(false);
    this.contextMenuVisible.set(false);
  }

  toggleEpicDropdown(taskId: string, event: Event): void {
    event.stopPropagation();
    event.preventDefault();
    if (!this.canEditIssue()) return;
    this.activeEpicDropdownTaskId.update(curr => curr === taskId ? null : taskId);
    this.activeStatusDropdownTaskId.set(null);
    this.activeMenuTaskId.set(null);
    this.isFilterMenuOpen.set(false);
    this.contextMenuVisible.set(false);
  }

  toggleFilterMenu(event?: Event): void {
    event?.stopPropagation();
    this.isFilterMenuOpen.update(value => !value);
    this.activeStatusDropdownTaskId.set(null);
    this.activeEpicDropdownTaskId.set(null);
    this.activeMenuTaskId.set(null);
    this.contextMenuVisible.set(false);
  }

  selectTaskEpic(taskId: string, epicName: string | null, event?: Event): void {
    if (event) {
      event.stopPropagation();
      event.preventDefault();
    }
    if (!this.canEditIssue()) return;
    const epic = this.epics().find(e => e.name === epicName);
    this.projectService.updateWorkItemEpic(taskId, epicName || '', epic?.color || 'indigo');
    this.activeEpicDropdownTaskId.set(null);
    this.toastService.info('Cập Nhật Epic', epicName ? `Gán vào Epic: ${epicName}` : 'Đã bỏ gán Epic');
  }

  getIssueTypeIcon(itemOrType: WorkItem | string): string {
    const isObj = typeof itemOrType !== 'string';
    const typeName = isObj ? (itemOrType.issueType || '') : (itemOrType || '');
    const typeId = isObj ? itemOrType.issueTypeId : undefined;

    const custom = this.projectService.customIssueTypes().find(t =>
      (typeId && t.id === typeId) ||
      t.name.toLowerCase() === typeName.toLowerCase() ||
      ((typeName.toLowerCase() === 'sub-task' || typeName.toLowerCase() === 'subtask') && (t.isSubtask || t.name.toLowerCase() === 'subtask' || t.name.toLowerCase() === 'sub-task'))
    );
    if (custom?.icon && custom.icon !== 'task') return custom.icon;
    if (isObj && itemOrType.issueTypeIcon && itemOrType.issueTypeIcon !== 'task') return itemOrType.issueTypeIcon;

    const map: Record<string, string> = {
      'story': 'bookmark',
      'task': 'task_alt',
      'bug': 'bug_report',
      'use-case': 'schema',
      'epic': 'bolt',
      'sub-task': 'subdirectory_arrow_right',
      'subtask': 'subdirectory_arrow_right'
    };
    return map[typeName.toLowerCase()] || custom?.icon || (isObj ? itemOrType.issueTypeIcon : '') || 'task_alt';
  }

  getIssueTypeColor(itemOrType: WorkItem | string): string {
    const isObj = typeof itemOrType !== 'string';
    const typeName = isObj ? (itemOrType.issueType || '') : (itemOrType || '');
    const typeId = isObj ? itemOrType.issueTypeId : undefined;

    const custom = this.projectService.customIssueTypes().find(t =>
      (typeId && t.id === typeId) ||
      t.name.toLowerCase() === typeName.toLowerCase() ||
      ((typeName.toLowerCase() === 'sub-task' || typeName.toLowerCase() === 'subtask') && (t.isSubtask || t.name.toLowerCase() === 'subtask' || t.name.toLowerCase() === 'sub-task'))
    );
    if (custom?.color) return custom.color;
    if (isObj && itemOrType.issueTypeColor) return itemOrType.issueTypeColor;

    const map: Record<string, string> = {
      'story': '#65BA43',
      'task': '#4BADE8',
      'bug': '#E5493A',
      'epic': '#904EE2',
      'sub-task': '#4BADE8',
      'subtask': '#4BADE8'
    };
    return map[typeName.toLowerCase()] || '#4BADE8';
  }

  getStatusColor(statusName: string, fallbackColor?: string): string {
    const st = this.projectService.projectStatuses().find(s => s.name.toLowerCase() === (statusName || '').toLowerCase());
    if (st?.colorHex) return st.colorHex;
    if (fallbackColor) return fallbackColor;
    const lower = (statusName || '').toLowerCase();
    if (lower === 'done') return '#22C55E';
    if (lower === 'to do' || lower === 'backlog') return '#42526E';
    return '#0052CC';
  }

  isDoneStatus(statusName?: string | null): boolean {
    return this.projectService.isDoneStatusName(statusName);
  }

  getStatusPillClass(statusName?: string | null): string {
    const normalized = (statusName || '').trim().toLowerCase();
    const matched = this.projectService.projectStatuses().find(s => s.name.trim().toLowerCase() === normalized);
    const category = (matched?.category || '').toLowerCase();
    if (matched?.isDone || category === 'done' || normalized === 'done' || normalized === 'released' || normalized === 'closed') {
      return 'status-done';
    }
    if (normalized.includes('review') || normalized.includes('qa') || normalized.includes('test')) {
      return 'status-review';
    }
    if (matched?.isActiveWork || category === 'in progress' || normalized === 'in progress' || normalized.includes('dev')) {
      return 'status-progress';
    }
    return 'status-todo';
  }

  isUrgentPriority(priority?: string | null): boolean {
    const normalized = (priority || '').trim().toLowerCase();
    if (!normalized) return false;
    const matched = this.projectService.projectPriorities().find(p => p.name.trim().toLowerCase() === normalized);
    if (matched) return matched.level <= 1;
    return normalized === 'urgent' || normalized === 'highest' || normalized === 'blocker' || normalized === 'critical';
  }

  isHighPriority(priority?: string | null): boolean {
    const normalized = (priority || '').trim().toLowerCase();
    if (!normalized || this.isUrgentPriority(priority)) return false;
    const matched = this.projectService.projectPriorities().find(p => p.name.trim().toLowerCase() === normalized);
    if (matched) return matched.level === 2;
    return normalized === 'high' || normalized === 'major';
  }

  isItemReady(item: WorkItem): boolean {
    return (item.storyPoints > 0) && !!item.description?.trim() && !item.isBlocked;
  }

  // --- Scrum Ceremonies: Planning Poker ---
  readonly showPokerModal = signal<boolean>(false);
  readonly activePokerSession = signal<PlanningPokerSession | null>(null);
  readonly myPokerVote = signal<number | null>(null);
  readonly pokerPointsOptions = [1, 2, 3, 5, 8, 13, 21];

  openPoker(item: WorkItem, sprintId?: string, event?: Event): void {
    if (event) event.stopPropagation();
    const targetSprintId = sprintId || item.sprintId || this.sprints().find(s => s.status === 'active')?.id || this.sprints()[0]?.id;
    if (!targetSprintId) {
      this.toastService.warning('Chưa có Sprint', 'Cần có ít nhất một Sprint để mở phòng Planning Poker.');
      return;
    }
    this.projectService.createOrGetPokerSession(targetSprintId, item.id).subscribe({
      next: (session) => {
        this.activePokerSession.set(session);
        this.myPokerVote.set(null);
        this.showPokerModal.set(true);
      },
      error: (err) => this.toastService.error('Lỗi', apiErrorMessage(err, 'Không thể mở phòng Planning Poker.'))
    });
  }

  votePoker(points: number): void {
    const session = this.activePokerSession();
    if (!session) return;
    this.myPokerVote.set(points);
    this.projectService.submitPokerVote(session.id, points).subscribe({
      next: () => {
        this.toastService.success('Đã Bỏ Phiếu', `Bạn đã chọn ${points} Story Points.`);
        this.reloadPokerSession(session.id);
      },
      error: (err) => this.toastService.error('Lỗi', apiErrorMessage(err, 'Không thể gửi phiếu bầu.'))
    });
  }

  revealPoker(): void {
    const session = this.activePokerSession();
    if (!session) return;
    this.projectService.revealPokerVotes(session.id).subscribe({
      next: (revealed) => {
        this.activePokerSession.set(revealed);
        this.toastService.info('Lật Bài', 'Tất cả phiếu bầu đã được công khai.');
      },
      error: (err) => this.toastService.error('Lỗi', apiErrorMessage(err, 'Không thể lật bài.'))
    });
  }

  finalizePoker(points: number): void {
    const session = this.activePokerSession();
    if (!session) return;
    this.projectService.finalizePoker(session.id, points).subscribe({
      next: () => {
        this.showPokerModal.set(false);
        this.toastService.success('Chốt Điểm', `Đã áp dụng ${points} SP cho ${session.issueKey || 'công việc'}.`);
      },
      error: (err) => this.toastService.error('Lỗi', apiErrorMessage(err, 'Không thể chốt điểm.'))
    });
  }

  reloadPokerSession(sessionId: string): void {
    this.projectService.getPokerSession(sessionId).subscribe({
      next: (s) => this.activePokerSession.set(s)
    });
  }

  // --- Scrum Ceremonies: Complete Sprint Rollover Wizard ---
  readonly showRolloverModal = signal<boolean>(false);
  readonly rolloverSprint = signal<Sprint | null>(null);
  readonly closeSummary = signal<SprintCloseSummary | null>(null);
  rolloverDestination: 'next' | 'backlog' = 'next';
  selectedNextSprintId: string | null = null;
  rolloverStep = 1;

  openRolloverWizard(sprint: Sprint, event?: Event): void {
    if (event) event.stopPropagation();
    this.rolloverSprint.set(sprint);
    this.rolloverStep = 1;
    this.projectService.getSprintCloseSummary(sprint.id).subscribe({
      next: (summary) => {
        this.closeSummary.set(summary);
        this.selectedNextSprintId = summary.nextSprints[0]?.id || null;
        this.rolloverDestination = summary.nextSprints.length > 0 ? 'next' : 'backlog';
        this.showRolloverModal.set(true);
      },
      error: (err) => this.toastService.error('Lỗi', apiErrorMessage(err, 'Không thể lấy thông tin đóng Sprint.'))
    });
  }

  confirmCompleteSprint(): void {
    const sprint = this.rolloverSprint();
    if (!sprint) return;

    const req = {
      moveToSprintId: this.rolloverDestination === 'next' ? this.selectedNextSprintId : null,
      moveToBacklog: this.rolloverDestination === 'backlog'
    };

    this.projectService.completeSprintAndRollover(sprint.id, req).subscribe({
      next: (res) => {
        this.showRolloverModal.set(false);
        this.toastService.success('Hoàn Thành Sprint', `Đã đóng Sprint "${sprint.name}". Đã chuyển ${res.rolledOverCount} việc dở dang.`);
      },
      error: (err) => this.toastService.error('Lỗi Đóng Sprint', apiErrorMessage(err, 'Không thể đóng sprint.'))
    });
  }

  // --- Scrum Ceremonies: Sprint Review & PO Sign-off ---
  readonly showReviewModal = signal<boolean>(false);
  readonly reviewSprint = signal<Sprint | null>(null);
  readonly reviewItems = signal<SprintReviewItem[]>([]);
  rejectReason = '';
  rejectingItemId: string | null = null;

  openSprintReview(sprint: Sprint, event?: Event): void {
    if (event) event.stopPropagation();
    this.reviewSprint.set(sprint);
    this.projectService.getSprintReviewItems(sprint.id).subscribe({
      next: (items) => {
        this.reviewItems.set(items);
        this.showReviewModal.set(true);
      },
      error: (err) => this.toastService.error('Lỗi', apiErrorMessage(err, 'Không thể tải danh sách Review.'))
    });
  }

  acceptStory(item: SprintReviewItem): void {
    this.projectService.acceptStory(item.id).subscribe({
      next: () => {
        this.reviewItems.update(list => list.map(i => i.id === item.id ? { ...i, isDone: true } : i));
        this.toastService.success('Đã Nghiệm Thu', `PO đã duyệt hoàn thành "${item.issueKey}".`);
      },
      error: (err) => this.toastService.error('Lỗi', apiErrorMessage(err, 'Không thể nghiệm thu story.'))
    });
  }

  rejectStory(item: SprintReviewItem): void {
    if (!this.rejectReason.trim()) return;
    this.projectService.rejectStory(item.id, this.rejectReason).subscribe({
      next: () => {
        this.reviewItems.update(list => list.map(i => i.id === item.id ? { ...i, isDone: false } : i));
        this.rejectingItemId = null;
        this.rejectReason = '';
        this.toastService.warning('Từ Chối Nghiệm Thu', `Đã trả lại "${item.issueKey}" với lý do.`);
      },
      error: (err) => this.toastService.error('Lỗi', apiErrorMessage(err, 'Không thể từ chối story.'))
    });
  }

  // --- Scrum Ceremonies: Sprint Retrospective ---
  readonly showRetroModal = signal<boolean>(false);
  readonly retroSprint = signal<Sprint | null>(null);
  readonly retroCards = signal<SprintRetrospectiveCard[]>([]);
  newRetroCategory: 'WentWell' | 'CouldImprove' | 'ActionItem' = 'WentWell';
  newRetroContent = '';
  newRetroIsAnonymous = false;

  openSprintRetro(sprint: Sprint, event?: Event): void {
    if (event) event.stopPropagation();
    this.retroSprint.set(sprint);
    this.loadRetroCards(sprint.id);
    this.showRetroModal.set(true);
  }

  loadRetroCards(sprintId: string): void {
    this.projectService.getRetroCards(sprintId).subscribe({
      next: (cards) => this.retroCards.set(cards),
      error: (err) => this.toastService.error('Lỗi', apiErrorMessage(err, 'Không thể tải Retrospective cards.'))
    });
  }

  addRetroCard(): void {
    const sprint = this.retroSprint();
    const content = this.newRetroContent.trim();
    if (!sprint || !content) return;
    this.projectService.createRetroCard(sprint.id, this.newRetroCategory, content, this.newRetroIsAnonymous).subscribe({
      next: (card) => {
        this.retroCards.update(cards => [...cards, card]);
        this.newRetroContent = '';
        this.toastService.success('Đã Thêm Ý Kiến', 'Ý kiến Retrospective đã được ghi nhận.');
      },
      error: (err) => this.toastService.error('Lỗi', apiErrorMessage(err, 'Không thể tạo ý kiến retro.'))
    });
  }

  voteRetro(card: SprintRetrospectiveCard): void {
    this.projectService.voteRetroCard(card.id).subscribe({
      next: (res) => {
        this.retroCards.update(cards => cards.map(c => c.id === card.id ? { ...c, votesCount: res.votesCount } : c));
      },
      error: (err) => this.toastService.error('Lỗi', apiErrorMessage(err, 'Không thể vote.'))
    });
  }

  convertRetroToTask(card: SprintRetrospectiveCard): void {
    const currentProj = this.projectService.currentProject();
    if (!currentProj?.id) return;
    this.projectService.convertRetroCardToTask(card.id, currentProj.id).subscribe({
      next: (res) => {
        this.retroCards.update(cards => cards.map(c => c.id === card.id ? { ...c, convertedIssueId: res.task.id, convertedIssueKey: res.task.issueKey } : c));
        this.toastService.success('Đã Tạo Action Item', `Đã chuyển ý kiến cải tiến thành Task ${res.task.issueKey} trong Backlog.`);
      },
      error: (err) => this.toastService.error('Lỗi', apiErrorMessage(err, 'Không thể chuyển thành task.'))
    });
  }

  readonly activeSprintDetail = signal<Sprint | null>(null);
  readonly deletingSprint = signal<Sprint | null>(null);

  promptDeleteSprint(sprint: Sprint, event?: Event): void {
    if (event) event.stopPropagation();
    if (!this.canManageSprints()) return;
    this.deletingSprint.set(sprint);
  }

  confirmDeleteSprint(): void {
    const sprint = this.deletingSprint();
    if (!sprint) return;
    const sprintName = sprint.name;
    if (this.activeSprintDetail()?.id === sprint.id) {
      this.closeSprintDetail();
    }
    this.projectService.deleteSprint(sprint.id);
    this.deletingSprint.set(null);
    this.toastService.success('Đã Xóa Sprint', `Chu kỳ "${sprintName}" đã được xóa; các công việc bên trong đã chuyển về kho Backlog.`);
  }

  onSprintHeaderClick(sprint: Sprint, event: MouseEvent): void {
    const target = event.target as HTMLElement;
    if (target.closest('.sprint-actions') || target.closest('.sprint-edit-row') || target.closest('input') || target.closest('select')) {
      return;
    }
    this.openSprintDetail(sprint);
  }

  onWorkItemRowClick(item: WorkItem, event: MouseEvent): void {
    const target = event.target as HTMLElement;
    if (
      target.closest('.no-drawer') ||
      target.closest('input') ||
      target.closest('select') ||
      target.closest('textarea') ||
      target.closest('.cell-select') ||
      target.closest('.cell-epic') ||
      target.closest('.cell-priority') ||
      target.closest('.cell-points') ||
      target.closest('.cell-status') ||
      target.closest('.cell-menu') ||
      target.closest('.edit-title-button')
    ) {
      return;
    }
    this.openTask(item, event);
  }

  openSprintDetail(sprint: Sprint, event?: Event): void {
    if (event) event.stopPropagation();
    this.activeSprintDetail.set(sprint);
    this.editingSprintName.set(sprint.name);
    this.editingSprintGoal.set(sprint.goal || '');
    this.editingStartDate.set(sprint.startDate || '');
    this.editingEndDate.set(sprint.endDate || '');

    // Tự động kết nối và tải luồng Trao đổi & Bình luận của Sprint
    this.loadSprintDiscussion(sprint.id);
  }

  saveSprintDetail(): void {
    if (!this.canManageSprints()) return;
    const sprint = this.activeSprintDetail();
    if (!sprint) return;
    const name = this.editingSprintName().trim();
    if (name) {
      this.projectService.updateSprintInfo(
        sprint.id,
        name,
        this.editingStartDate(),
        this.editingEndDate(),
        this.editingSprintGoal()
      );
      this.toastService.success('Cập nhật Sprint', `Đã lưu thông tin chu kỳ "${name}".`);
    }
  }

  closeSprintDetail(): void {
    const sp = this.activeSprintDetail();
    if (sp) {
      void this.realtimeService.leaveSprint(sp.id);
    }
    if (this.sprintChatUnsubscribe) {
      this.sprintChatUnsubscribe();
      this.sprintChatUnsubscribe = undefined;
    }
    this.activeSprintDetail.set(null);
    this.sprintMessages.set([]);
    this.chatInputText.set('');
  }

  loadSprintDiscussion(sprintId: string): void {
    this.isChatLoading.set(true);
    this.chatInputText.set('');

    void this.realtimeService.joinSprint(sprintId);

    if (this.sprintChatUnsubscribe) {
      this.sprintChatUnsubscribe();
    }

    const offMsg = this.realtimeService.on<SprintMessage>('ReceiveSprintMessage', (msg) => {
      if (msg.sprintId === this.activeSprintDetail()?.id) {
        this.sprintMessages.update(list => {
          if (list.some(m => m.id === msg.id)) return list;
          return [...list, msg];
        });
        this.scrollChatToBottom();
      }
    });

    const offDel = this.realtimeService.on<string>('SprintMessageDeleted', (msgId) => {
      this.sprintMessages.update(list => list.filter(m => m.id !== msgId));
    });

    this.sprintChatUnsubscribe = () => {
      offMsg();
      offDel();
    };

    this.projectService.getSprintMessages(sprintId).subscribe({
      next: (messages) => {
        this.sprintMessages.set(messages);
        this.isChatLoading.set(false);
        this.scrollChatToBottom();
      },
      error: () => {
        this.isChatLoading.set(false);
      }
    });
  }

  sendSprintChatMessage(): void {
    const sp = this.activeSprintDetail();
    const text = this.chatInputText().trim();
    if (!sp || !text || this.isSendingMessage()) return;

    this.isSendingMessage.set(true);
    this.projectService.sendSprintMessage(sp.id, text).subscribe({
      next: (sent) => {
        this.chatInputText.set('');
        this.isSendingMessage.set(false);
        this.sprintMessages.update(list => {
          if (list.some(m => m.id === sent.id)) return list;
          return [...list, sent];
        });
        this.scrollChatToBottom();
      },
      error: (err) => {
        this.isSendingMessage.set(false);
        this.toastService.error('Không thể gửi bình luận', err?.error?.message || 'Lỗi kết nối máy chủ.');
      }
    });
  }

  deleteChatMessage(messageId: string): void {
    const sp = this.activeSprintDetail();
    if (!sp) return;
    this.projectService.deleteSprintMessage(sp.id, messageId).subscribe({
      next: () => {
        this.sprintMessages.update(list => list.filter(m => m.id !== messageId));
        this.toastService.info('Xóa bình luận', 'Bình luận đã được xóa khỏi chu kỳ Sprint.');
      },
      error: () => {
        this.toastService.error('Lỗi', 'Không thể xóa bình luận.');
      }
    });
  }

  readonly currentUserInitial = computed(() => {
    const name = this.identityService.authState().currentUser?.displayName || this.identityService.authState().currentUser?.email;
    return name ? name.charAt(0).toUpperCase() : 'U';
  });

  onChatKeydown(event: Event): void {
    const kEvent = event as KeyboardEvent;
    if (kEvent.key === 'Enter' && !kEvent.shiftKey) {
      kEvent.preventDefault();
      this.sendSprintChatMessage();
    }
  }

  private scrollChatToBottom(): void {
    setTimeout(() => {
      const container = this.el.nativeElement.querySelector('.sprint-chat-messages');
      if (container) {
        container.scrollTop = container.scrollHeight;
      }
    }, 50);
  }

  startEditingSprint(sprint: Sprint, event?: Event): void {
    if (event) event.stopPropagation();
    if (!this.canManageSprints()) return;
    this.editingSprintId.set(sprint.id);
    this.editingSprintName.set(sprint.name);
    this.editingSprintGoal.set(sprint.goal || '');
    this.editingStartDate.set(sprint.startDate || '');
    this.editingEndDate.set(sprint.endDate || '');
  }

  saveEditingSprint(sprintId: string): void {
    if (!this.canManageSprints()) {
      this.editingSprintId.set(null);
      return;
    }
    const name = this.editingSprintName().trim();
    if (name) {
      this.projectService.updateSprintInfo(sprintId, name, this.editingStartDate(), this.editingEndDate(), this.editingSprintGoal());
      this.toastService.success('Cập nhật Sprint', `Đã cập nhật thông tin Sprint "${name}".`);
    }
    this.editingSprintId.set(null);
  }

  @HostListener('document:click', ['$event'])
  onDocumentClick(event: MouseEvent): void {
    const target = event.target as HTMLElement;
    if (!target.closest('.no-drawer') && !target.closest('button') && !target.closest('select') && !target.closest('input')) {
      this.closeAllPopups();
    }
  }

  @HostListener('document:keydown.escape')
  onEscape(): void {
    this.closeAllPopups();
    this.showNewEpicModal.set(false);
    this.deletingSprint.set(null);
  }

  openTask(item: WorkItem, event?: Event): void {
    event?.stopPropagation();
    this.projectService.activeDrawerTask.set(item);
  }

  createSprint(): void {
    if (!this.canManageSprints()) return;
    this.projectService.addNewSprint();
    this.toastService.success('Tạo Sprint', 'Đã thêm Sprint mới.');
  }

  getAssigneeInitials(name?: string): string {
    if (!name) return 'U';
    const parts = name.trim().split(' ');
    if (parts.length === 1) return parts[0].substring(0, 2).toUpperCase();
    return (parts[parts.length - 2][0] + parts[parts.length - 1][0]).toUpperCase();
  }

  getAssigneeAvatar(name?: string, itemAvatar?: string): string | null {
    return this.projectService.getMemberAvatar(name, itemAvatar);
  }

  getSprintAssignees(sprintId: string): string[] {
    const items = this.workItems().filter(i => i.sprintId === sprintId && i.assigneeName);
    const set = new Set<string>();
    items.forEach(i => {
      if (i.assigneeName) set.add(i.assigneeName);
    });
    return Array.from(set);
  }

  // --- Epic Sidebar Methods ---
  toggleEpicPanel(): void {
    this.isEpicPanelOpen.update(v => !v);
  }

  filterByEpic(epicName: string | null): void {
    if (epicName === null) {
      this.selectedEpicFilter.set(null);
      this.toastService.info('Tất Cả Công Việc', 'Đã bỏ bộ lọc Epic');
    } else if (this.selectedEpicFilter() === epicName) {
      this.selectedEpicFilter.set(null);
    } else {
      this.selectedEpicFilter.set(epicName);
      this.toastService.info('Lọc theo Epic', `Đang xem công việc thuộc Epic: ${epicName}`);
    }
  }

  createEpic(): void {
    if (!this.canCreateIssue() || !this.newEpicName.trim()) return;
    const name = this.newEpicName.trim();
    this.projectService.addEpic(name, this.newEpicColor);
    this.toastService.success('Tạo Epic', `Đã tạo Epic "${name}".`);
    this.newEpicName = '';
    this.showNewEpicModal.set(false);
  }

  getEpicProgress(epicName: string): { total: number; done: number; percent: number; points: number } {
    const items = this.workItems().filter(i => i.epicName === epicName);
    const total = items.length;
    const done = items.filter(i => i.statusName === 'Done').length;
    const points = items.reduce((acc, curr) => acc + (curr.storyPoints || 0), 0);
    const percent = total > 0 ? Math.round((done / total) * 100) : 0;
    return { total, done, percent, points };
  }

  // --- Sprint & Task Filtering ---
  getSprintItems(sprintId: string): WorkItem[] {
    return this.filteredWorkItems().filter(item => item.sprintId === sprintId && !item.parentId && item.issueType !== 'Epic');
  }

  getBacklogItems(): WorkItem[] {
    return this.filteredWorkItems().filter(item => (!item.sprintId || item.sprintId === 'sp-backlog') && !item.parentId && item.issueType !== 'Epic');
  }

  // --- Sub-task Methods ---
  getSubtasks(parentId: string): WorkItem[] {
    return this.workItems().filter(item => item.parentId === parentId);
  }

  getSubtaskProgress(parentId: string): { total: number; done: number; percent: number } {
    const subs = this.getSubtasks(parentId);
    const total = subs.length;
    const done = subs.filter(s => s.statusName === 'Done').length;
    const percent = total > 0 ? Math.round((done / total) * 100) : 0;
    return { total, done, percent };
  }

  toggleSubtasks(taskId: string, event?: Event): void {
    if (event) event.stopPropagation();
    this.expandedSubtasks.update(map => ({
      ...map,
      [taskId]: !map[taskId]
    }));
  }

  openSubtaskInput(taskId: string, event?: Event): void {
    if (event) event.stopPropagation();
    if (!this.canCreateIssue()) return;
    this.activeSubtaskInputId.set(taskId);
    if (!this.expandedSubtasks()[taskId]) {
      this.expandedSubtasks.update(m => ({ ...m, [taskId]: true }));
    }
  }

  createInlineSubtask(parentId: string): void {
    if (!this.canCreateIssue()) return;
    const title = this.subtaskTitleMap[parentId];
    if (!title || !title.trim()) return;

    this.projectService.createSubTask(parentId, title.trim());
    this.toastService.success('Thêm việc con', 'Đã thêm công việc con.');
    this.subtaskTitleMap[parentId] = '';
    this.activeSubtaskInputId.set(null);
  }

  // --- Inline Quick Task Creation per Sprint ---
  createInlineSprintTask(sprintId: string, sprintName: string): void {
    if (!this.canCreateIssue()) return;
    const title = this.inlineTaskTitleMap[sprintId];
    if (!title || !title.trim()) return;

    const currentUserName = this.identityService.authState().currentUser?.displayName || '';
    const normalizedSprintId = sprintId === 'sp-backlog' ? undefined : sprintId;
    const selectedType = this.inlineTaskTypeMap[sprintId] || 'Story';

    this.projectService.addWorkItem({
      title: title.trim(),
      sprintId: normalizedSprintId,
      sprintName: normalizedSprintId ? sprintName : 'Backlog Pool',
      statusName: 'To Do',
      issueType: selectedType,
      priority: 'Medium',
      storyPoints: 3,
      assigneeName: currentUserName
    });

    this.toastService.success('Thêm công việc', 'Đã thêm công việc mới.');
    this.inlineTaskTitleMap[sprintId] = '';
    this.inlineTaskTypeMap[sprintId] = 'Story';
    this.activeInlineSprintId.set(null);
  }

  // --- Sprint Header Controls ---
  toggleSprintStatus(sprint: Sprint, event?: Event): void {
    if (event) event.stopPropagation();
    if (!this.canManageSprints()) return;
    if (sprint.status === 'future') {
      this.projectService.updateSprintStatus(sprint.id, 'active');
      this.toastService.success('Kích hoạt Sprint', `Sprint "${sprint.name}" đã bắt đầu.`);
    } else if (sprint.status === 'active') {
      this.openRolloverWizard(sprint, event);
    } else {
      this.projectService.updateSprintStatus(sprint.id, 'future');
      this.toastService.info('Mở Lại Sprint', `Sprint "${sprint.name}" đưa về kế hoạch.`);
    }
  }

  moveSprintToBacklog(sprint: Sprint, event?: Event): void {
    if (event) event.stopPropagation();
    if (!this.canManageSprints()) return;
    this.projectService.moveSprintItemsToBacklog(sprint.id);
    this.toastService.info('Chuyển Công Việc', `Công việc trong ${sprint.name} đã chuyển về Backlog.`);
  }

  // --- Inline Row Actions ---
  selectIssue(issue: WorkItem, event?: Event): void {
    if (event) {
      const target = event.target as HTMLElement;
      if (target.closest('select') || target.closest('button') || target.closest('input') || target.closest('.no-drawer')) {
        return;
      }
    }
    this.projectService.activeDrawerTask.set(issue);
  }

  updateInlineStatus(taskId: string, statusName: string, event?: Event): void {
    if (event) event.stopPropagation();
    if (!this.canTransitionIssue()) return;
    this.projectService.updateWorkItemStatus(taskId, statusName);
  }

  updateInlineAssignee(taskId: string, assigneeName: string, event?: Event): void {
    if (event) event.stopPropagation();
    this.projectService.updateWorkItemAssignee(taskId, assigneeName);
  }

  updateInlinePriority(taskId: string, priority: WorkItem['priority'], event?: Event): void {
    if (event) event.stopPropagation();
    this.projectService.updateWorkItemPriority(taskId, priority);
  }

  updateInlineType(taskId: string, issueType: WorkItem['issueType'], event?: Event): void {
    if (event) event.stopPropagation();
    this.projectService.updateWorkItemIssueType(taskId, issueType);
  }

  updateInlineEpic(taskId: string, epicName: string, event?: Event): void {
    if (event) event.stopPropagation();
    const epic = this.epics().find(e => e.name === epicName);
    this.projectService.updateWorkItemEpic(taskId, epicName, epic?.color || 'indigo');
  }

  updateWorkItemSprint(taskId: string, sprintId: string, sprintName: string, event?: Event): void {
    if (event) event.stopPropagation();
    if (!this.canEditIssue() && !this.canManageSprints()) return;
    this.projectService.updateWorkItemSprint(taskId, sprintId, sprintName);
    this.toastService.info('Chuyển Sprint', `Đã gán vào ${sprintName}`);
  }

  toggleRowMenu(taskId: string, event: Event): void {
    event.stopPropagation();
    this.activeMenuTaskId.update(curr => curr === taskId ? null : taskId);
    this.activeStatusDropdownTaskId.set(null);
    this.activeEpicDropdownTaskId.set(null);
    this.isFilterMenuOpen.set(false);
    this.contextMenuVisible.set(false);
  }

  assignToMe(taskId: string, event?: Event): void {
    if (event) event.stopPropagation();
    if (!this.canAssignIssue()) return;
    const myName = this.identityService.authState().currentUser?.displayName || 'Tôi';
    this.projectService.updateWorkItemAssignee(taskId, myName);
    this.activeMenuTaskId.set(null);
  }

  cloneItem(taskId: string, event?: Event): void {
    if (event) event.stopPropagation();
    if (!this.canCreateIssue()) return;
    const cloned = this.projectService.cloneWorkItem(taskId);
    if (cloned) {
      this.toastService.success('Nhân bản', 'Đã tạo bản sao công việc thành công.');
    }
    this.activeMenuTaskId.set(null);
  }

  deleteItem(taskId: string, event?: Event): void {
    if (event) event.stopPropagation();
    if (!this.canDeleteIssue()) return;
    this.projectService.deleteWorkItem(taskId);
    this.toastService.warning('Đã Xóa Công Việc', 'Đã xóa công việc khỏi hệ thống.');
    this.activeMenuTaskId.set(null);
  }

  // --- Bulk Operations ---
  toggleTaskSelection(taskId: string, event?: Event): void {
    if (event) event.stopPropagation();
    this.selectedTaskIds.update(list =>
      list.includes(taskId) ? list.filter(id => id !== taskId) : [...list, taskId]
    );
  }

  isTaskSelected(taskId: string): boolean {
    return this.selectedTaskIds().includes(taskId);
  }

  clearSelection(): void {
    this.selectedTaskIds.set([]);
  }

  bulkChangeStatus(newStatus: string): void {
    if (!this.canTransitionIssue()) return;
    const ids = this.selectedTaskIds();
    if (ids.length === 0) return;
    this.projectService.bulkUpdateStatus(ids, newStatus);
    this.toastService.success('Cập nhật hàng loạt', `Đã chuyển ${ids.length} việc sang ${newStatus}.`);
    this.clearSelection();
  }

  bulkChangeSprint(sprintId: string, fallbackSprintName: string = 'Sprint đã chọn'): void {
    if (!this.canEditIssue() && !this.canManageSprints()) return;
    const ids = this.selectedTaskIds();
    if (ids.length === 0) return;
    const sprintName = this.sprints().find(s => s.id === sprintId)?.name ?? fallbackSprintName;
    this.projectService.bulkUpdateSprint(ids, sprintId, sprintName);
    this.toastService.success('Chuyển Sprint hàng loạt', `Đã chuyển ${ids.length} việc sang ${sprintName}.`);
    this.clearSelection();
  }

  bulkDeleteTasks(): void {
    if (!this.canDeleteIssue()) return;
    const ids = this.selectedTaskIds();
    if (ids.length === 0) return;
    this.projectService.bulkDelete(ids);
    this.toastService.warning('Xóa Hàng Loạt', `Đã xóa ${ids.length} công việc.`);
    this.clearSelection();
  }

  // --- Quick Exports ---
  exportExcel(): void {
    const proj = this.projectService.currentProject();
    const projectKey = proj.projectKey || 'ProjectMgmt';
    const projectName = proj.name || projectKey;
    const statuses = this.projectService.projectStatuses();
    const dateStr = new Date().toISOString().slice(0, 10).replace(/-/g, '');
    const selectedIds = this.selectedTaskIds();

    if (selectedIds.length > 0) {
      const filename = `${projectKey}_Cong_Viec_Chon_${dateStr}.xlsx`;
      this.excelService.exportWithOptions(this.workItems(), this.sprints(), {
        scope: 'filtered_tasks',
        flatOnly: true,
        filename,
        title: `DANH SÁCH CÔNG VIỆC ĐÃ CHỌN (${selectedIds.length} MỤC) - ${projectName.toUpperCase()}`,
        issueIds: selectedIds,
        includeSubtasks: true,
        includeLegend: true,
        projectName,
        projectKey,
        projectStatuses: statuses,
      });
      this.toastService.success('Xuất Excel thành công', `Đã xuất ${selectedIds.length} công việc đã chọn ra tệp: ${filename}`);
      return;
    }

    if (this.hasActiveFilters()) {
      const filtered = this.filteredWorkItems();
      const filename = `${projectKey}_Backlog_Loc_${dateStr}.xlsx`;
      this.excelService.exportWithOptions(filtered, this.sprints(), {
        scope: 'filtered_tasks',
        flatOnly: true,
        filename,
        title: `DANH SÁCH CÔNG VIỆC THEO BỘ LỌC - ${projectName.toUpperCase()}`,
        includeSubtasks: true,
        includeLegend: true,
        projectName,
        projectKey,
        projectStatuses: statuses,
      });
      this.toastService.success('Xuất Excel thành công', `Đã xuất danh sách đang lọc (${filtered.length} mục): ${filename}`);
      return;
    }

    const filename = `${projectKey}_Bao_Cao_Du_An_${dateStr}.xlsx`;
    this.excelService.exportWithOptions(this.workItems(), this.sprints(), {
      scope: 'project_all',
      filename,
      includeSubtasks: true,
      includeLegend: true,
      projectName,
      projectKey,
      projectStatuses: statuses,
    });
    this.toastService.success('Xuất Excel thành công', `Đã tải xuống bảng Excel: ${filename}`);
  }

  exportSprintExcel(sprint: Sprint, event?: Event): void {
    event?.stopPropagation();
    const proj = this.projectService.currentProject();
    const projectKey = proj.projectKey || 'ProjectMgmt';
    const projectName = proj.name || projectKey;
    const dateStr = new Date().toISOString().slice(0, 10).replace(/-/g, '');
    const safeSprint = (sprint.name || 'Sprint').replace(/[^\w\-]+/g, '_').replace(/^_+|_+$/g, '').slice(0, 28) || 'Sprint';
    const filename = `${projectKey}_${safeSprint}_${dateStr}.xlsx`;
    this.excelService.exportWithOptions(this.workItems(), this.sprints(), {
      scope: 'single_sprint',
      filename,
      sprintIds: [sprint.id],
      sprintNames: [sprint.name],
      includeSubtasks: true,
      includeLegend: true,
      projectName,
      projectKey,
      projectStatuses: this.projectService.projectStatuses(),
    });
    this.toastService.success('Xuất Excel Sprint', `Đã tải xuống báo cáo ${sprint.name}: ${filename}`);
  }

  exportBacklogPoolExcel(event?: Event): void {
    event?.stopPropagation();
    const proj = this.projectService.currentProject();
    const projectKey = proj.projectKey || 'ProjectMgmt';
    const projectName = proj.name || projectKey;
    const dateStr = new Date().toISOString().slice(0, 10).replace(/-/g, '');
    const filename = `${projectKey}_Kho_Backlog_${dateStr}.xlsx`;
    this.excelService.exportWithOptions(this.workItems(), this.sprints(), {
      scope: 'backlog_only',
      filename,
      includeSubtasks: true,
      includeLegend: true,
      projectName,
      projectKey,
      projectStatuses: this.projectService.projectStatuses(),
    });
    this.toastService.success('Xuất Excel Kho Backlog', `Đã tải xuống bảng Kho Product Backlog: ${filename}`);
  }
}

