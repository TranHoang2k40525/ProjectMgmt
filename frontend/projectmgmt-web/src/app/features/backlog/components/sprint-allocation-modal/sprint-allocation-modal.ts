import {
  ChangeDetectionStrategy,
  Component,
  EventEmitter,
  Input,
  OnInit,
  Output,
  computed,
  inject,
  signal,
} from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';
import {
  AllocationMemberSnapshotDto,
  AllocationParametersDto,
  AllocationService,
  AllocationTaskPreviewDto,
  ApplyAllocationSelectionItemDto,
  SolveAllocationResponseDto,
  TaskAssignmentAuditDto,
  TaskMemberCellBreakdownDto,
} from '../../../../core/services/allocation.service';
import { Sprint } from '../../../../core/services/project-management.service';
import { ToastService } from '../../../../core/services/toast.service';
import { apiErrorMessage } from '../../../../core/http/api-error-message';

export type AllocationTab = 'allocation' | 'math';

interface AssignmentOverrideState {
  selectedUserId: string;
  overrideReason: string;
}

@Component({
  selector: 'app-sprint-allocation-modal',
  standalone: true,
  imports: [CommonModule, FormsModule],
  templateUrl: './sprint-allocation-modal.html',
  styleUrl: './sprint-allocation-modal.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class SprintAllocationModalComponent implements OnInit {
  private readonly allocationService = inject(AllocationService);
  private readonly toast = inject(ToastService);

  @Input({ required: true }) projectId!: string;
  @Input() sprints: Sprint[] = [];
  @Input() canApplyAllocation = false;
  @Input() canManageParameters = false;

  @Output() closeModal = new EventEmitter<void>();
  @Output() allocationApplied = new EventEmitter<void>();

  readonly activeTab = signal<AllocationTab>('allocation');
  readonly selectedScope = signal<string>('unassigned');
  readonly useLlmContextScoring = signal<boolean>(false);

  readonly isLoadingInputs = signal<boolean>(false);
  readonly isSolving = signal<boolean>(false);
  readonly isApplying = signal<boolean>(false);

  readonly previewTasks = signal<AllocationTaskPreviewDto[]>([]);
  readonly previewMembers = signal<AllocationMemberSnapshotDto[]>([]);
  readonly solveResult = signal<SolveAllocationResponseDto | null>(null);
  readonly overrides = signal<Record<string, AssignmentOverrideState>>({});

  readonly params = signal<AllocationParametersDto>({
    alphaPriority: 0.45,
    betaSkill: 0.35,
    gammaContext: 0.2,
    loadBalancePenalty: 50,
    maxTasksPerMember: 6,
    maxTimeSeconds: 2.0,
    enforceRequiredSkill: true,
  });

  readonly weightSum = computed(() => {
    const p = this.params();
    return Number((p.alphaPriority + p.betaSkill + p.gammaContext).toFixed(2));
  });

  readonly isWeightSumValid = computed(() => Math.abs(this.weightSum() - 1.0) <= 0.02);

  readonly isDemoMode = computed(() => this.selectedScope() === 'demo_handcalc');

  readonly canApplyCurrentPlan = computed(() => {
    const res = this.solveResult();
    if (!res || !this.canApplyAllocation || res.isDemoPreset || res.status === 'applied') return false;
    return res.assignments.some(a => this.isValidGuid(a.taskId));
  });

  readonly overriddenCount = computed(() => {
    const res = this.solveResult();
    if (!res) return 0;
    const map = this.overrides();
    return res.assignments.filter(a => {
      const state = map[a.taskId];
      return !!state && state.selectedUserId !== a.assignedUserId;
    }).length;
  });

  ngOnInit(): void {
    void this.loadScopeAndSolve();
  }

  setTab(tab: AllocationTab): void {
    this.activeTab.set(tab);
  }

  async onScopeChange(scope: string): Promise<void> {
    this.selectedScope.set(scope);
    if (scope === 'demo_handcalc') {
      await this.loadHandCalcPreset();
      return;
    }
    await this.loadScopeAndSolve();
  }

  async loadHandCalcPreset(): Promise<void> {
    this.selectedScope.set('demo_handcalc');
    this.useLlmContextScoring.set(false);
    this.params.set({
      alphaPriority: 0.45,
      betaSkill: 0.35,
      gammaContext: 0.2,
      loadBalancePenalty: 50,
      maxTasksPerMember: 4,
      maxTimeSeconds: 2.0,
      enforceRequiredSkill: true,
    });
    await this.runSolve(true);
  }

  async loadScopeAndSolve(): Promise<void> {
    const scope = this.selectedScope();
    if (scope === 'demo_handcalc') {
      await this.loadHandCalcPreset();
      return;
    }

    this.isLoadingInputs.set(true);
    try {
      const { sprintId, backlogOnly, unassignedOnly } = this.parseScope(scope);
      const [tasks, members] = await Promise.all([
        firstValueFrom(this.allocationService.getTasks(this.projectId, sprintId, backlogOnly, unassignedOnly)),
        firstValueFrom(this.allocationService.getMembers(this.projectId, sprintId)),
      ]);
      this.previewTasks.set(tasks);
      this.previewMembers.set(members);

      if (tasks.length > 0 && members.length > 0) {
        await this.runSolve(false);
      } else {
        this.solveResult.set(null);
      }
    } catch (err) {
      this.toast.error('Không tải được dữ liệu điều phối', apiErrorMessage(err, 'Vui lòng kiểm tra quyền dự án hoặc kết nối API.'));
    } finally {
      this.isLoadingInputs.set(false);
    }
  }

  async runSolve(forceDemo?: boolean): Promise<void> {
    const isDemo = forceDemo ?? this.isDemoMode();
    if (!this.isWeightSumValid()) {
      this.toast.warning('Tổng trọng số phải bằng 1.00', `Hiện tại alpha + beta + gamma = ${this.weightSum().toFixed(2)}.`);
      return;
    }

    const { sprintId, backlogOnly, unassignedOnly } = this.parseScope(this.selectedScope());
    this.isSolving.set(true);
    try {
      const response = await firstValueFrom(
        this.allocationService.solve(this.projectId, {
          sprintId: isDemo ? null : sprintId,
          includeBacklogOnly: isDemo ? false : backlogOnly,
          unassignedOnly: isDemo ? false : unassignedOnly,
          useLlmContextScoring: !isDemo && this.useLlmContextScoring(),
          isHandCalcDemo: isDemo,
          parameters: { ...this.params() },
        }),
      );
      this.solveResult.set(response);
      this.syncOverridesFromResult(response);
    } catch (err) {
      this.toast.error('Lỗi giải bài toán CP-SAT', apiErrorMessage(err, 'Không thể chạy bộ giải OR-Tools CP-SAT.'));
    } finally {
      this.isSolving.set(false);
    }
  }

  updateParam<K extends keyof AllocationParametersDto>(key: K, value: AllocationParametersDto[K]): void {
    this.params.update(cur => ({
      ...cur,
      [key]: typeof cur[key] === 'number' ? Number(value) : value,
    }));
  }

  getSelectedAssigneeId(row: TaskAssignmentAuditDto): string {
    return this.overrides()[row.taskId]?.selectedUserId ?? row.assignedUserId;
  }

  isRowOverridden(row: TaskAssignmentAuditDto): boolean {
    const state = this.overrides()[row.taskId];
    return !!state && state.selectedUserId !== row.assignedUserId;
  }

  getOverrideReason(taskId: string): string {
    return this.overrides()[taskId]?.overrideReason ?? '';
  }

  setRowAssignee(row: TaskAssignmentAuditDto, newUserId: string): void {
    this.overrides.update(map => ({
      ...map,
      [row.taskId]: {
        selectedUserId: newUserId,
        overrideReason: newUserId === row.assignedUserId ? '' : (map[row.taskId]?.overrideReason ?? ''),
      },
    }));
  }

  setRowOverrideReason(taskId: string, reason: string): void {
    this.overrides.update(map => {
      const current = map[taskId];
      if (!current) return map;
      return {
        ...map,
        [taskId]: {
          ...current,
          overrideReason: reason,
        },
      };
    });
  }

  async applyAllocationToProject(): Promise<void> {
    const result = this.solveResult();
    if (!result || !this.canApplyCurrentPlan()) return;

    const map = this.overrides();
    const selections: ApplyAllocationSelectionItemDto[] = result.assignments
      .filter(a => this.isValidGuid(a.taskId))
      .map(a => {
        const chosenUserId = map[a.taskId]?.selectedUserId ?? a.assignedUserId;
        const overridden = chosenUserId !== a.assignedUserId;
        return {
          issueId: a.taskId,
          assigneeUserId: chosenUserId,
          overrideReason: overridden ? (map[a.taskId]?.overrideReason?.trim() || 'Điều phối viên điều chỉnh thủ công') : null,
        };
      })
      .filter(s => this.isValidGuid(s.assigneeUserId));

    if (selections.length === 0) return;

    this.isApplying.set(true);
    try {
      const res = await firstValueFrom(
        this.allocationService.apply(this.projectId, {
          planId: result.planId,
          selections,
        }),
      );
      if (res.success) {
        this.toast.success(res.message || `Đã phân công ${res.appliedCount} công việc.`);
        this.allocationApplied.emit();
      } else {
        this.toast.error('Chưa thể áp dụng phân công', res.message);
      }
    } catch (err) {
      this.toast.error('Không áp dụng được phân công', apiErrorMessage(err, 'Bạn cần quyền giao việc và chỉnh sửa công việc.'));
    } finally {
      this.isApplying.set(false);
    }
  }

  getMemberCandidates(row: TaskAssignmentAuditDto): AllocationMemberSnapshotDto[] {
    const members = this.solveResult()?.inputMembers ?? [];
    if (members.length > 0) return members;
    return this.previewMembers();
  }

  formatSkillList(skills: string[]): string {
    return skills.length > 0 ? skills.join(', ') : 'Chung (Mọi vai trò kỹ thuật)';
  }

  matrixCellLookup(taskId: string, userId: string): TaskMemberCellBreakdownDto | undefined {
    return this.solveResult()?.matrixCells.find(c => c.taskId === taskId && c.userId === userId);
  }

  private syncOverridesFromResult(result: SolveAllocationResponseDto): void {
    const initial: Record<string, AssignmentOverrideState> = {};
    for (const row of result.assignments) {
      initial[row.taskId] = {
        selectedUserId: row.assignedUserId,
        overrideReason: '',
      };
    }
    this.overrides.set(initial);
  }

  private parseScope(scope: string): { sprintId: string | null; backlogOnly: boolean; unassignedOnly: boolean } {
    if (scope === 'unassigned') return { sprintId: null, backlogOnly: false, unassignedOnly: true };
    if (scope === 'backlog') return { sprintId: null, backlogOnly: true, unassignedOnly: false };
    if (scope.startsWith('sprint:')) {
      return { sprintId: scope.slice('sprint:'.length), backlogOnly: false, unassignedOnly: false };
    }
    return { sprintId: null, backlogOnly: false, unassignedOnly: false };
  }

  private isValidGuid(val: string): boolean {
    return /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(val || '');
  }
}

