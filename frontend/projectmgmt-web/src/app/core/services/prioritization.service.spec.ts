import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { PrioritizationService } from './prioritization.service';
import { environment } from '../../../environments/environment';

describe('PrioritizationService', () => {
  let service: PrioritizationService;
  let http: HttpTestingController;
  const projectId = '11111111-1111-1111-1111-111111111111';

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    service = TestBed.inject(PrioritizationService);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    http.verify();
  });

  it('calls GET config, POST bwm-preview, POST rank and POST apply on expected routes', () => {
    let configRes: unknown;
    service.getConfig(projectId).subscribe(res => (configRes = res));
    const req1 = http.expectOne(`${environment.apiBaseUrl}/projects/${projectId}/prioritization/config`);
    expect(req1.request.method).toBe('GET');
    req1.flush({ projectId, isConsistent: true, weights: { BusinessValue: 0.4875 } });
    expect(configRes).toBeTruthy();

    const bwmInput = {
      bestCriterion: 'BusinessValue',
      worstCriterion: 'StoryPoints',
      bestToOthers: { BusinessValue: 1, TimeCriticality: 2, RiskReduction: 3, StoryPoints: 6 },
      othersToWorst: { BusinessValue: 6, TimeCriticality: 4, RiskReduction: 2, StoryPoints: 1 },
    };
    service.previewBwm(projectId, bwmInput).subscribe();
    const req2 = http.expectOne(`${environment.apiBaseUrl}/projects/${projectId}/prioritization/bwm-preview`);
    expect(req2.request.method).toBe('POST');
    expect(req2.request.body).toEqual(bwmInput);
    req2.flush({ projectId, isConsistent: true, xiStar: 0.0375 });

    service.rankTasks(projectId, { persistCriteria: false, tasks: [] }).subscribe();
    const req3 = http.expectOne(`${environment.apiBaseUrl}/projects/${projectId}/prioritization/rank`);
    expect(req3.request.method).toBe('POST');
    req3.flush({ projectId, rankedTasks: [] });

    service
      .applyRanking(projectId, { items: [], updatePriorityLabels: true, reorderBacklogRank: true })
      .subscribe();
    const req4 = http.expectOne(`${environment.apiBaseUrl}/projects/${projectId}/prioritization/apply`);
    expect(req4.request.method).toBe('POST');
    req4.flush({ updatedCount: 0, message: 'OK' });
  });
});
