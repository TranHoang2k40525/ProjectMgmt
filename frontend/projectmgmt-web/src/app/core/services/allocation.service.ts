import { Injectable, inject } from '@angular/core';
import { HttpClient, HttpParams } from '@angular/common/http';
import { Observable } from 'rxjs';
import { environment } from '../../../environments/environment';

export interface AllocationParametersDto {
  alphaPriority: number;
  betaSkill: number;
  gammaContext: number;
  loadBalancePenalty: number;
  maxTasksPerMember: number;
  maxTimeSeconds: number;
  enforceRequiredSkill: boolean;
}

export interface AllocationTaskPreviewDto {
  taskId: string;
  issueKey?: string | null;
  title: string;
  issueType: string;
  moduleName?: string | null;
  requiredSkills: string[];
  storyPoints: number;
  topsisPriorityScore: number;
  priorityLabel: string;
  statusName: string;
  sprintId?: string | null;
  currentAssigneeId?: string | null;
  currentAssigneeName?: string | null;
}

export interface AllocationMemberSnapshotDto {
  userId: string;
  fullName: string;
  jobTitle?: string | null;
  seniorityLevel?: string | null;
  roles: string[];
  skills: string[];
  sprintCapacityHours: number;
  currentActiveHours: number;
  availableHours: number;
  currentActiveTaskCount: number;
  hoursPerPointVelocity: number;
  recentHistoryCount: number;
}

export interface SolveAllocationRequestDto {
  sprintId?: string | null;
  includeBacklogOnly?: boolean;
  unassignedOnly?: boolean;
  useLlmContextScoring?: boolean;
  isHandCalcDemo?: boolean;
  taskIds?: string[] | null;
  parameters?: AllocationParametersDto | null;
}

export interface CounterfactualCandidateDto {
  userId: string;
  userName: string;
  suitabilityScore: number;
  estimatedHoursForUser: number;
  projectedTotalHours: number;
  maxCapacity: number;
  rejectionReason: string;
}

export interface TaskAssignmentAuditDto {
  taskId: string;
  issueKey?: string | null;
  taskTitle: string;
  requiredSkillSummary: string;
  storyPoints: number;
  topsisPriorityScore: number;
  assignedUserId: string;
  assignedUserName: string;
  estimatedHoursForUser: number;
  userHoursBefore: number;
  userHoursAfter: number;
  userMaxCapacity: number;
  finalSuitabilityScore: number;
  skillMatchScore: number;
  contextContinuityScore: number;
  contextEvidenceTaskId?: string | null;
  contextJustification: string;
  runnerUps: CounterfactualCandidateDto[];
}

export interface UnassignedTaskNoticeDto {
  taskId: string;
  issueKey?: string | null;
  title: string;
  topsisPriorityScore: number;
  reason: string;
}

export interface MemberLoadSummaryDto {
  userId: string;
  fullName: string;
  sprintCapacityHours: number;
  hoursBefore: number;
  addedHours: number;
  hoursAfter: number;
  availableHoursBefore: number;
  utilizationPercent: number;
  assignedTaskCountAfter: number;
}

export interface TaskMemberCellBreakdownDto {
  taskId: string;
  userId: string;
  hasRequiredSkill: boolean;
  estimatedHours: number;
  priorityComponent: number;
  skillMatchScore: number;
  skillComponent: number;
  contextContinuityScore: number;
  contextComponent: number;
  finalSuitabilityScore: number;
  scaledObjectiveWeight: number;
  matchedContextTaskId?: string | null;
  contextJustification: string;
}

export interface AlgorithmBaselineMetricsDto {
  algorithmName: string;
  assignedTasksCount: number;
  totalTasksCount: number;
  totalSuitabilityValue: number;
  maxMemberLoadPercent: number;
  teamLoadStdDevPercent: number;
  skillViolationCount: number;
  capacityViolationCount: number;
  constraintViolationRatePercent: number;
  solveDurationMs: number;
  summaryVi: string;
}

export interface SolveAllocationResponseDto {
  planId: string;
  projectId: string;
  organizationId: string;
  userId: string;
  status: string;
  isDemoPreset: boolean;
  stagedInRedis: boolean;
  usedLlmContextScoring: boolean;
  isSuccess: boolean;
  solverStatus: string;
  solveDurationMs: number;
  objectiveValueZ: number;
  maxMemberLoadPercent: number;
  teamLoadStdDevPercent: number;
  totalSuitabilityValue: number;
  appliedParameters: AllocationParametersDto;
  inputTasks: AllocationTaskPreviewDto[];
  inputMembers: AllocationMemberSnapshotDto[];
  assignments: TaskAssignmentAuditDto[];
  unassignedBacklog: UnassignedTaskNoticeDto[];
  memberLoads: MemberLoadSummaryDto[];
  matrixCells: TaskMemberCellBreakdownDto[];
  baselineComparisons: AlgorithmBaselineMetricsDto[];
  warnings: string[];
  createdAtUtc: string;
}

export interface ApplyAllocationSelectionItemDto {
  issueId: string;
  assigneeUserId: string;
  overrideReason?: string | null;
}

export interface ApplyAllocationRequestDto {
  planId: string;
  selections: ApplyAllocationSelectionItemDto[];
}

export interface ApplyAllocationResponseDto {
  success: boolean;
  errorCode?: string | null;
  planId: string;
  runId: string;
  appliedCount: number;
  acceptedAiCount: number;
  overriddenCount: number;
  message: string;
}

@Injectable({ providedIn: 'root' })
export class AllocationService {
  private readonly http = inject(HttpClient);
  private readonly baseUrl = environment.apiBaseUrl;

  getTasks(
    projectId: string,
    sprintId?: string | null,
    backlogOnly = false,
    unassignedOnly = false,
  ): Observable<AllocationTaskPreviewDto[]> {
    let params = new HttpParams();
    if (sprintId) params = params.set('sprintId', sprintId);
    if (backlogOnly) params = params.set('backlogOnly', 'true');
    if (unassignedOnly) params = params.set('unassignedOnly', 'true');
    return this.http.get<AllocationTaskPreviewDto[]>(`${this.baseUrl}/projects/${projectId}/allocation/tasks`, { params });
  }

  getMembers(projectId: string, sprintId?: string | null): Observable<AllocationMemberSnapshotDto[]> {
    let params = new HttpParams();
    if (sprintId) params = params.set('sprintId', sprintId);
    return this.http.get<AllocationMemberSnapshotDto[]>(`${this.baseUrl}/projects/${projectId}/allocation/members`, { params });
  }

  solve(projectId: string, payload: SolveAllocationRequestDto): Observable<SolveAllocationResponseDto> {
    return this.http.post<SolveAllocationResponseDto>(`${this.baseUrl}/projects/${projectId}/allocation/solve`, payload);
  }

  apply(projectId: string, payload: ApplyAllocationRequestDto): Observable<ApplyAllocationResponseDto> {
    return this.http.post<ApplyAllocationResponseDto>(`${this.baseUrl}/projects/${projectId}/allocation/apply`, payload);
  }
}

