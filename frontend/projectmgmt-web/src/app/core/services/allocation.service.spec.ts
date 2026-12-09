import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { AllocationService } from './allocation.service';
import { environment } from '../../../environments/environment';

describe('AllocationService', () => {
  let service: AllocationService;
  let http: HttpTestingController;
  const projectId = '22222222-2222-2222-2222-222222222222';

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    service = TestBed.inject(AllocationService);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    http.verify();
  });

  it('calls GET tasks, GET members, POST solve and POST apply on expected routes', () => {
    const sprintId = '33333333-3333-3333-3333-333333333333';

    service.getTasks(projectId, sprintId, false, true).subscribe();
    const req1 = http.expectOne(
      `${environment.apiBaseUrl}/projects/${projectId}/allocation/tasks?sprintId=${sprintId}&unassignedOnly=true`,
    );
    expect(req1.request.method).toBe('GET');
    req1.flush([]);

    service.getMembers(projectId, sprintId).subscribe();
    const req2 = http.expectOne(`${environment.apiBaseUrl}/projects/${projectId}/allocation/members?sprintId=${sprintId}`);
    expect(req2.request.method).toBe('GET');
    req2.flush([]);

    let solveRes: unknown;
    service
      .solve(projectId, {
        isHandCalcDemo: true,
        parameters: {
          alphaPriority: 0.45,
          betaSkill: 0.35,
          gammaContext: 0.2,
          loadBalancePenalty: 50,
          maxTasksPerMember: 4,
          maxTimeSeconds: 2,
          enforceRequiredSkill: true,
        },
      })
      .subscribe(res => (solveRes = res));
    const req3 = http.expectOne(`${environment.apiBaseUrl}/projects/${projectId}/allocation/solve`);
    expect(req3.request.method).toBe('POST');
    expect(req3.request.body.isHandCalcDemo).toBe(true);
    req3.flush({ planId: 'alloc_demo', isSuccess: true, objectiveValueZ: 29325 });
    expect(solveRes).toBeTruthy();

    service
      .apply(projectId, {
        planId: 'alloc_123',
        selections: [{ issueId: '44444444-4444-4444-4444-444444444444', assigneeUserId: '55555555-5555-5555-5555-555555555555' }],
      })
      .subscribe();
    const req4 = http.expectOne(`${environment.apiBaseUrl}/projects/${projectId}/allocation/apply`);
    expect(req4.request.method).toBe('POST');
    expect(req4.request.body.planId).toBe('alloc_123');
    req4.flush({ success: true, appliedCount: 1 });
  });
});

