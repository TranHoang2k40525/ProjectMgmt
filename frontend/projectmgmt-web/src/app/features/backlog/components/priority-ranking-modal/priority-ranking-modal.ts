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
  BwmConfigInputDto,
  BwmConfigResponseDto,
  CriterionDefinitionDto,
  PrioritizationService,
  PrioritizationTaskItemInputDto,
  RankTasksResponseDto,
} from '../../../../core/services/prioritization.service';
import { Sprint } from '../../../../core/services/project-management.service';
import { ToastService } from '../../../../core/services/toast.service';
import { apiErrorMessage } from '../../../../core/http/api-error-message';

@Component({
  selector: 'app-priority-ranking-modal',
  standalone: true,
  imports: [CommonModule, FormsModule],
  templateUrl: './priority-ranking-modal.html',
  styleUrl: './priority-ranking-modal.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class PriorityRankingModalComponent implements OnInit {
  private readonly prioritizationService = inject(PrioritizationService);
  private readonly toast = inject(ToastService);

  @Input({ required: true }) projectId!: string;
  @Input() sprints: Sprint[] = [];
  @Input() canManageConfig = false;
  @Input() canApplyRanking = false;

  @Output() closeModal = new EventEmitter<void>();
  @Output() rankingApplied = new EventEmitter<void>();

  readonly activeTab = signal<'ranking' | 'bwm'>('ranking');
  readonly selectedScope = signal<string>('all'); // 'all' | 'backlog' | 'demo_handcalc' | sprintId
  readonly isLoading = signal<boolean>(false);
  readonly isSavingConfig = signal<boolean>(false);
  readonly isRanking = signal<boolean>(false);
  readonly isApplying = signal<boolean>(false);
  readonly showHandCalcDetails = signal<boolean>(false);

  readonly bwmConfig = signal<BwmConfigResponseDto | null>(null);
  readonly editableBwm = signal<BwmConfigInputDto>({
    bestCriterion: 'BusinessValue',
    worstCriterion: 'StoryPoints',
    bestToOthers: { BusinessValue: 1, TimeCriticality: 2, RiskReduction: 3, StoryPoints: 6 },
    othersToWorst: { BusinessValue: 6, TimeCriticality: 4, RiskReduction: 2, StoryPoints: 1 },
  });

  readonly taskInputs = signal<PrioritizationTaskItemInputDto[]>([]);
  readonly rankingResult = signal<RankTasksResponseDto | null>(null);

  readonly fibonacciOptions = [1, 2, 3, 5, 8, 13];
  readonly saatyScale = [1, 2, 3, 4, 5, 6, 7, 8, 9];

  readonly criteria = computed<CriterionDefinitionDto[]>(() => {
    return this.bwmConfig()?.criteria ?? [
      { code: 'BusinessValue', nameVi: 'Giá trị nghiệp vụ', direction: 'Benefit' },
      { code: 'TimeCriticality', nameVi: 'Tính cấp bách thời gian', direction: 'Benefit' },
      { code: 'RiskReduction', nameVi: 'Giảm thiểu rủi ro', direction: 'Benefit' },
      { code: 'StoryPoints', nameVi: 'Chi phí / Story Points', direction: 'Cost' },
    ];
  });

  readonly canApplyToDb = computed(() => {
    if (!this.canApplyRanking) return false;
    if (this.selectedScope() === 'demo_handcalc') return false;
    const tasks = this.rankingResult()?.rankedTasks ?? [];
    return tasks.some(t => this.isValidGuid(t.taskId));
  });

  async ngOnInit(): Promise<void> {
    await this.loadInitialData();
  }

  async loadInitialData(): Promise<void> {
    if (!this.projectId) return;
    this.isLoading.set(true);
    try {
      const cfg = await firstValueFrom(this.prioritizationService.getConfig(this.projectId));
      this.bwmConfig.set(cfg);
      this.editableBwm.set({
        bestCriterion: cfg.input.bestCriterion,
        worstCriterion: cfg.input.worstCriterion,
        bestToOthers: { ...cfg.input.bestToOthers },
        othersToWorst: { ...cfg.input.othersToWorst },
      });
      await this.loadScopeTasks();
    } catch (err) {
      this.toast.error('Không tải được cấu hình BWM', apiErrorMessage(err, 'Vui lòng thử lại sau.'));
    } finally {
      this.isLoading.set(false);
    }
  }

  async onScopeChange(scope: string): Promise<void> {
    this.selectedScope.set(scope);
    await this.loadScopeTasks();
  }

  async loadScopeTasks(): Promise<void> {
    const scope = this.selectedScope();
    if (scope === 'demo_handcalc') {
      this.taskInputs.set([
        { taskId: 'T1', issueKey: 'DEMO-1', title: 'Đăng nhập & JWT Rotation', businessValue: 8, timeCriticality: 8, riskReduction: 5, storyPoints: 3, currentPriority: 'High' },
        { taskId: 'T2', issueKey: 'DEMO-2', title: 'Cổng thanh toán VNPay', businessValue: 13, timeCriticality: 5, riskReduction: 8, storyPoints: 8, currentPriority: 'High' },
        { taskId: 'T3', issueKey: 'DEMO-3', title: 'Xuất báo cáo PDF/Excel', businessValue: 5, timeCriticality: 3, riskReduction: 2, storyPoints: 2, currentPriority: 'Medium' },
        { taskId: 'T4', issueKey: 'DEMO-4', title: 'Refactor log hệ thống cũ', businessValue: 3, timeCriticality: 2, riskReduction: 3, storyPoints: 5, currentPriority: 'Low' },
      ]);
      await this.runRanking();
      return;
    }

    this.isLoading.set(true);
    try {
      const sprintId = scope !== 'all' && scope !== 'backlog' ? scope : null;
      const backlogOnly = scope === 'backlog';
      const items = await firstValueFrom(this.prioritizationService.getTasks(this.projectId, sprintId, backlogOnly));
      this.taskInputs.set(items);
      if (items.length > 0) {
        await this.runRanking();
      } else {
        this.rankingResult.set(null);
      }
    } catch (err) {
      this.toast.error('Không tải được danh sách công việc', apiErrorMessage(err, 'Vui lòng thử lại sau.'));
    } finally {
      this.isLoading.set(false);
    }
  }

  async loadHandCalculationPreset(): Promise<void> {
    const preset: BwmConfigInputDto = {
      bestCriterion: 'BusinessValue',
      worstCriterion: 'StoryPoints',
      bestToOthers: { BusinessValue: 1, TimeCriticality: 2, RiskReduction: 3, StoryPoints: 6 },
      othersToWorst: { BusinessValue: 6, TimeCriticality: 4, RiskReduction: 2, StoryPoints: 1 },
    };
    this.editableBwm.set(preset);
    await this.previewBwmWeights();
    this.selectedScope.set('demo_handcalc');
    await this.loadScopeTasks();
    this.showHandCalcDetails.set(true);
    this.toast.success('Đã nạp bộ số mẫu Giải tay BWM + TOPSIS');
  }

  onBestOrWorstChanged(): void {
    const cur = this.editableBwm();
    const b = cur.bestCriterion;
    const w = cur.worstCriterion;
    if (b === w) {
      const alt = this.criteria().find(c => c.code !== b)?.code ?? 'StoryPoints';
      cur.worstCriterion = alt;
    }
    cur.bestToOthers[cur.bestCriterion] = 1;
    cur.othersToWorst[cur.worstCriterion] = 1;
    const bw = cur.bestToOthers[cur.worstCriterion] || 6;
    cur.bestToOthers[cur.worstCriterion] = bw;
    cur.othersToWorst[cur.bestCriterion] = bw;
    this.editableBwm.set({ ...cur });
    void this.previewBwmWeights();
  }

  updateBestToOther(code: string, val: number): void {
    const cur = this.editableBwm();
    const num = Number(val);
    cur.bestToOthers[code] = num;
    if (code === cur.worstCriterion) {
      cur.othersToWorst[cur.bestCriterion] = num;
    }
    this.editableBwm.set({ ...cur, bestToOthers: { ...cur.bestToOthers }, othersToWorst: { ...cur.othersToWorst } });
    void this.previewBwmWeights();
  }

  updateOtherToWorst(code: string, val: number): void {
    const cur = this.editableBwm();
    const num = Number(val);
    cur.othersToWorst[code] = num;
    if (code === cur.bestCriterion) {
      cur.bestToOthers[cur.worstCriterion] = num;
    }
    this.editableBwm.set({ ...cur, bestToOthers: { ...cur.bestToOthers }, othersToWorst: { ...cur.othersToWorst } });
    void this.previewBwmWeights();
  }

  async previewBwmWeights(): Promise<void> {
    try {
      const res = await firstValueFrom(this.prioritizationService.previewBwm(this.projectId, this.editableBwm()));
      this.bwmConfig.set(res);
    } catch {
      // Bỏ qua lỗi xem trước tức thời khi người dùng đang đổi dở Best/Worst
    }
  }

  async saveBwmConfig(): Promise<void> {
    if (!this.canManageConfig) return;
    this.isSavingConfig.set(true);
    try {
      const saved = await firstValueFrom(this.prioritizationService.saveConfig(this.projectId, this.editableBwm()));
      this.bwmConfig.set(saved);
      this.toast.success('Đã lưu cấu hình trọng số BWM');
      if (this.taskInputs().length > 0) {
        await this.runRanking();
      }
    } catch (err) {
      this.toast.error('Chưa lưu được cấu hình BWM', apiErrorMessage(err, 'Vui lòng kiểm tra quyền hoặc dữ liệu nhập.'));
    } finally {
      this.isSavingConfig.set(false);
    }
  }

  async runRanking(): Promise<void> {
    const tasks = this.taskInputs();
    if (tasks.length === 0) return;

    this.isRanking.set(true);
    try {
      const isDemo = this.selectedScope() === 'demo_handcalc';
      const res = await firstValueFrom(
        this.prioritizationService.rankTasks(this.projectId, {
          persistCriteria: !isDemo,
          bwmOverride: this.editableBwm(),
          tasks,
        }),
      );
      this.rankingResult.set(res);
    } catch (err) {
      this.toast.error('Lỗi tính xếp hạng TOPSIS', apiErrorMessage(err, 'Không thể hoàn tất tính toán TOPSIS.'));
    } finally {
      this.isRanking.set(false);
    }
  }

  async applyRankingToProject(): Promise<void> {
    if (!this.canApplyToDb()) return;
    const ranked = this.rankingResult()?.rankedTasks ?? [];
    const inputById = new Map(this.taskInputs().map(t => [t.taskId, t]));

    const items = ranked
      .filter(r => this.isValidGuid(r.taskId))
      .map(r => {
        const src = inputById.get(r.taskId);
        return {
          issueId: r.taskId,
          rank: r.rank,
          topsisScore: r.topsisScore,
          mappedPriorityLabel: r.mappedPriorityLabel,
          businessValue: src?.businessValue ?? 5,
          timeCriticality: src?.timeCriticality ?? 5,
          riskReduction: src?.riskReduction ?? 3,
          storyPoints: src?.storyPoints ?? 3,
        };
      });

    if (items.length === 0) return;

    this.isApplying.set(true);
    try {
      const res = await firstValueFrom(
        this.prioritizationService.applyRanking(this.projectId, {
          items,
          updatePriorityLabels: true,
          reorderBacklogRank: true,
        }),
      );
      this.toast.success(res.message || 'Đã áp dụng xếp hạng TOPSIS');
      this.rankingApplied.emit();
    } catch (err) {
      this.toast.error('Không áp dụng được thứ hạng', apiErrorMessage(err, 'Bạn cần quyền sắp xếp Backlog và sửa công việc.'));
    } finally {
      this.isApplying.set(false);
    }
  }

  criterionName(code: string): string {
    return this.criteria().find(c => c.code === code)?.nameVi ?? code;
  }

  formatPercent(weight: number | undefined): string {
    return `${((weight ?? 0) * 100).toFixed(2)}%`;
  }

  getPriorityClass(label: string): string {
    const low = (label || '').toLowerCase();
    if (['urgent', 'highest', 'critical', 'blocker'].includes(low)) return 'badge-urgent';
    if (low === 'high') return 'badge-high';
    if (['low', 'lowest', 'minor'].includes(low)) return 'badge-low';
    return 'badge-medium';
  }

  private isValidGuid(val: string): boolean {
    return /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(val || '');
  }
}
