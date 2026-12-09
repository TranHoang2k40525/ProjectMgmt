import { Injectable, inject } from '@angular/core';
import { HttpClient, HttpParams } from '@angular/common/http';
import { Observable } from 'rxjs';
import { environment } from '../../../environments/environment';

export interface BwmConfigInputDto {
  bestCriterion: string;
  worstCriterion: string;
  bestToOthers: Record<string, number>;
  othersToWorst: Record<string, number>;
}

export interface CriterionDefinitionDto {
  code: string;
  nameVi: string;
  direction: 'Benefit' | 'Cost' | string;
}

export interface BwmConfigResponseDto {
  projectId: string;
  isSavedCustom: boolean;
  input: BwmConfigInputDto;
  weights: Record<string, number>;
  xiStar: number;
  inputConsistencyRatio: number;
  ratioConsistencyIndex: number;
  isConsistent: boolean;
  consistencyNoteVi: string;
  solveDurationMs: number;
  criteria: CriterionDefinitionDto[];
}

export interface PrioritizationTaskItemInputDto {
  taskId: string;
  issueKey?: string | null;
  title: string;
  businessValue: number;
  timeCriticality: number;
  riskReduction: number;
  storyPoints: number;
  currentPriority?: string | null;
  statusName?: string | null;
  sprintId?: string | null;
}

export interface RankTasksRequestDto {
  sprintId?: string | null;
  includeBacklogOnly?: boolean;
  persistCriteria?: boolean;
  bwmOverride?: BwmConfigInputDto | null;
  tasks?: PrioritizationTaskItemInputDto[] | null;
}

export interface TopsisCriterionBreakdownDto {
  criterionCode: string;
  rawValue: number;
  normalizedR: number;
  weight: number;
  weightedV: number;
  idealBestV: number;
  idealWorstV: number;
}

export interface TopsisRankedTaskItemDto {
  taskId: string;
  issueKey?: string | null;
  title: string;
  rank: number;
  topsisScore: number;
  distanceToIdealBest: number;
  distanceToIdealWorst: number;
  mappedPriorityLabel: string;
  currentPriority?: string | null;
  wsjfScore: number;
  wsjfRank: number;
  breakdown: Record<string, TopsisCriterionBreakdownDto>;
}

export interface StabilityComparisonDto {
  perturbedTaskId: string;
  perturbedTaskTitle: string;
  originalStoryPoints: number;
  perturbedStoryPoints: number;
  topsisKendallsTau: number;
  wsjfKendallsTau: number;
  summaryVi: string;
}

export interface RankTasksResponseDto {
  projectId: string;
  bwm: BwmConfigResponseDto;
  columnNorms: Record<string, number>;
  idealBest: Record<string, number>;
  idealWorst: Record<string, number>;
  rankedTasks: TopsisRankedTaskItemDto[];
  stabilityCheck?: StabilityComparisonDto | null;
  solveDurationMs: number;
}

export interface ApplyPrioritizationItemDto {
  issueId: string;
  rank: number;
  topsisScore: number;
  mappedPriorityLabel: string;
  businessValue: number;
  timeCriticality: number;
  riskReduction: number;
  storyPoints: number;
}

export interface ApplyPrioritizationRequestDto {
  items: ApplyPrioritizationItemDto[];
  updatePriorityLabels: boolean;
  reorderBacklogRank: boolean;
}

export interface ApplyPrioritizationResponseDto {
  updatedCount: number;
  message: string;
}

@Injectable({ providedIn: 'root' })
export class PrioritizationService {
  private readonly http = inject(HttpClient);
  private readonly baseUrl = environment.apiBaseUrl;

  getConfig(projectId: string): Observable<BwmConfigResponseDto> {
    return this.http.get<BwmConfigResponseDto>(`${this.baseUrl}/projects/${projectId}/prioritization/config`);
  }

  previewBwm(projectId: string, payload: BwmConfigInputDto): Observable<BwmConfigResponseDto> {
    return this.http.post<BwmConfigResponseDto>(`${this.baseUrl}/projects/${projectId}/prioritization/bwm-preview`, payload);
  }

  saveConfig(projectId: string, payload: BwmConfigInputDto): Observable<BwmConfigResponseDto> {
    return this.http.put<BwmConfigResponseDto>(`${this.baseUrl}/projects/${projectId}/prioritization/config`, payload);
  }

  getTasks(projectId: string, sprintId?: string | null, backlogOnly = false): Observable<PrioritizationTaskItemInputDto[]> {
    let params = new HttpParams();
    if (sprintId) params = params.set('sprintId', sprintId);
    if (backlogOnly) params = params.set('backlogOnly', 'true');
    return this.http.get<PrioritizationTaskItemInputDto[]>(`${this.baseUrl}/projects/${projectId}/prioritization/tasks`, { params });
  }

  rankTasks(projectId: string, payload: RankTasksRequestDto): Observable<RankTasksResponseDto> {
    return this.http.post<RankTasksResponseDto>(`${this.baseUrl}/projects/${projectId}/prioritization/rank`, payload);
  }

  applyRanking(projectId: string, payload: ApplyPrioritizationRequestDto): Observable<ApplyPrioritizationResponseDto> {
    return this.http.post<ApplyPrioritizationResponseDto>(`${this.baseUrl}/projects/${projectId}/prioritization/apply`, payload);
  }
}
