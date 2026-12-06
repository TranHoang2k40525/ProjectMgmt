import { TestBed } from '@angular/core/testing';
import { of } from 'rxjs';
import { vi } from 'vitest';
import { SprintAllocationModalComponent } from './sprint-allocation-modal';
import { AllocationService, SolveAllocationResponseDto } from '../../../../core/services/allocation.service';
import { ToastService } from '../../../../core/services/toast.service';

describe('SprintAllocationModalComponent', () => {
  const demoResponse: SolveAllocationResponseDto = {
    planId: 'alloc_demo',
    projectId: '11111111-1111-1111-1111-111111111111',
    organizationId: '99999999-9999-9999-9999-999999999999',
    userId: '88888888-8888-8888-8888-888888888888',
    status: 'pending',
    isDemoPreset: true,
    stagedInRedis: false,
    usedLlmContextScoring: false,
    isSuccess: true,
    solverStatus: 'Optimal',
    solveDurationMs: 12.5,
    objectiveValueZ: 29325,
    maxMemberLoadPercent: 100,
    teamLoadStdDevPercent: 0,
    totalSuitabilityValue: 343.25,
    appliedParameters: {
      alphaPriority: 0.45,
      betaSkill: 0.35,
      gammaContext: 0.2,
      loadBalancePenalty: 50,
      maxTasksPerMember: 4,
      maxTimeSeconds: 2,
      enforceRequiredSkill: true,
    },
    inputTasks: [],
    inputMembers: [],
    assignments: [],
    unassignedBacklog: [],
    memberLoads: [],
    matrixCells: [],
    baselineComparisons: [],
    warnings: [],
    createdAtUtc: new Date().toISOString(),
  };

  let mockAllocationService: {
    getTasks: ReturnType<typeof vi.fn>;
    getMembers: ReturnType<typeof vi.fn>;
    solve: ReturnType<typeof vi.fn>;
    apply: ReturnType<typeof vi.fn>;
  };

  beforeEach(async () => {
    mockAllocationService = {
      getTasks: vi.fn().mockReturnValue(of([])),
      getMembers: vi.fn().mockReturnValue(of([])),
      solve: vi.fn().mockReturnValue(of(demoResponse)),
      apply: vi.fn().mockReturnValue(of({ success: true, appliedCount: 0, message: 'OK' })),
    };

    await TestBed.configureTestingModule({
      imports: [SprintAllocationModalComponent],
      providers: [
        { provide: AllocationService, useValue: mockAllocationService },
        { provide: ToastService, useValue: { success: vi.fn(), error: vi.fn(), warning: vi.fn(), info: vi.fn() } },
      ],
    }).compileComponents();
  });

  it('loads 5x3 hand-calculation demo preset and keeps DB apply disabled in demo mode', async () => {
    const fixture = TestBed.createComponent(SprintAllocationModalComponent);
    fixture.componentInstance.projectId = '11111111-1111-1111-1111-111111111111';
    fixture.componentInstance.canApplyAllocation = true;
    fixture.detectChanges();
    await fixture.whenStable();

    const demoBtn = fixture.nativeElement.querySelector('[data-testid="btn-load-cpsat-demo"]') as HTMLButtonElement;
    expect(demoBtn).toBeTruthy();
    demoBtn.click();
    await fixture.whenStable();
    fixture.detectChanges();

    expect(mockAllocationService.solve).toHaveBeenCalledWith(
      '11111111-1111-1111-1111-111111111111',
      expect.objectContaining({ isHandCalcDemo: true }),
    );
    expect(fixture.componentInstance.solveResult()?.objectiveValueZ).toBe(29325);
    expect(fixture.componentInstance.canApplyCurrentPlan()).toBe(false);

    const applyBtn = fixture.nativeElement.querySelector('[data-testid="btn-apply-cpsat-allocation"]') as HTMLButtonElement;
    expect(applyBtn.disabled).toBe(true);
  });
});

