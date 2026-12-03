export type ChatChunk = {
  kind: 'text' | 'tool' | 'usage' | 'reasoning' | 'toolStarted';
  text: string;
  toolName?: string | null;
  responseCost?: number | null;
  sessionCost?: number | null;
};

export type PlanningPhase = 'discovery' | 'alignment' | 'design' | 'refinement' | 'completed';

export type PendingQuestion = {
  id: string;
  question: string;
  choices: string[];
  allowFreeform: boolean;
};

export type SavedPlan = {
  markdownPath: string;
  jsonPath: string;
  commitHash?: string | null;
  commitError?: string | null;
};

export type RepositoryInfo = {
  name: string;
  path: string;
};

export type TaskComplexity = 'low' | 'medium' | 'high';

export type RunState =
  | 'preparing'
  | 'running'
  | 'awaitingFinalReview'
  | 'merging'
  | 'completed'
  | 'stopped'
  | 'mergeFailed'
  | 'cancelled'
  | 'failed';

export type AgentRole = 'orchestrator' | 'implementer' | 'reviewer' | 'reporter';

export type AgentInfo = {
  id: string;
  role: AgentRole;
  taskIds: string[];
  model: string;
  reasoningEffort: string;
  worktreePath?: string | null;
};

export type PlanTaskStatus = 'todo' | 'inProgress' | 'done' | 'failed' | 'skipped';

export type PlanTask = {
  id: string;
  title: string;
  description: string;
  status: PlanTaskStatus;
  complexity?: TaskComplexity;
  files: string[];
  dependsOn: string[];
  parallelWith: string[];
  acceptanceCriterionIds: string[];
};

export type PlanPhase = {
  name: string;
  goal: string;
  tasks: PlanTask[];
};

export type PlanningPhaseCost = {
  phase: PlanningPhase;
  cost: number;
};

export type PlanningCost = {
  total: number;
  phases: PlanningPhaseCost[];
  model?: string | null;
  reasoningEffort?: string | null;
  shared: boolean;
  sharedWith: string[];
  completedAt: string;
  sessionId?: string | null;
};

export type AgentSessionCost = {
  agentId: string;
  role: AgentRole;
  taskIds: string[];
  model: string;
  reasoningEffort: string;
  cost: number;
  sessionId?: string | null;
};

export type ImplementationRunOutcome = 'inProgress' | 'completed' | 'stopped' | 'mergeFailed' | 'failed' | 'cancelled';

export type ImplementationRunCost = {
  startedAt: string;
  finishedAt?: string | null;
  outcome: ImplementationRunOutcome;
  total: number;
  sessions: AgentSessionCost[];
};

/** App-owned cost data of a plan, in US dollars. */
export type PlanCostReport = {
  planning?: PlanningCost | null;
  implementation: ImplementationRunCost[];
};

export type FeaturePlan = {
  title: string;
  repositoryRoot: string;
  summary: string;
  phases: PlanPhase[];
  costs?: PlanCostReport | null;
};

export type RunReview = {
  summary: string;
  diffStat: string;
  plan: FeaturePlan;
  branch: string;
  worktreePath: string;
};

export type RunSummary = {
  runId: string | null;
  planId: string;
  repository: string;
  planFileName: string;
  title: string;
  state: RunState;
  startedAt: string | null;
  cost: number;
  taskCount: number;
  doneCount: number;
  active: boolean;
  resumable: boolean;
  reportGenerating?: boolean;
};

export type RunEvent =
  | { seq: number; type: 'state'; data: { state: RunState } }
  | { seq: number; type: 'agentStarted'; data: AgentInfo }
  | { seq: number; type: 'agentFinished'; data: { agentId: string; summary: string } }
  | { seq: number; type: 'message'; data: { agentId: string; markdown: string } }
  | { seq: number; type: 'tool'; data: { agentId: string; toolName: string; summary: string } }
  | { seq: number; type: 'usage'; data: { cost: number } }
 | { seq: number; type: 'reasoning'; data: { agentId: string; text: string } }
 | { seq: number; type: 'toolStarted'; data: { agentId: string; toolName: string } }
  | { seq: number; type: 'taskStatus'; data: { taskId: string; status: PlanTaskStatus } }
  | { seq: number; type: 'question'; data: PendingQuestion }
  | { seq: number; type: 'questionAnswered'; data: { id: string; answer: string } }
  | { seq: number; type: 'finalReview'; data: RunReview & { markdown: string } }
  | { seq: number; type: 'reviewed'; data: { approved: boolean; feedback: string } }
  | { seq: number; type: 'reportStarted'; data: Record<string, never> }
  | { seq: number; type: 'report'; data: { verdict: 'acceptable' | 'needs_changes'; markdown: string; filePath: string } }
  | { seq: number; type: 'reportFailed'; data: { message: string } }
  | { seq: number; type: 'finished'; data: { outcome: RunState; message: string } };

export type RunSnapshot = {
  summary: RunSummary;
  events: RunEvent[];
};

export type PlanSummary = {
  fileName: string;
  title: string;
  date: string | null;
  taskCount: number;
  doneCount: number;
  hasTasks: boolean;
  inWorktree: boolean;
  totalCost?: number | null;
  finished?: boolean;
};

export type RepositoryPlans = {
  name: string;
  path: string;
  plans: PlanSummary[];
};

export type PlanDocument = {
  repository: string;
  fileName: string;
  markdown: string;
  plan: FeaturePlan | null;
  planError: string | null;
  worktreePath: string | null;
};

export type BranchList = {
  repository: string;
  branches: string[];
  currentBranch: string | null;
};

export type BranchComparison = {
  baseBranch: string;
  headBranch: string;
  mergeBase: string;
  headCommit: string;
  commits: number;
  filesChanged: number;
  insertions: number;
  deletions: number;
  patch: string;
  truncated: boolean;
};

export type RunBranches = {
  repository: string;
  sourceBranch: string | null;
  branch: string;
  branchExists: boolean;
};

export type DiffViewMode = 'unified' | 'split';

export const models = ['claude-sonnet-5.5', 'claude-opus-5.5'];

export const reasoningEfforts = ['low', 'medium', 'high'];

export function defaultReasoningEffort(model: string): string {
  return model === 'claude-opus-5.5' ? 'high' : 'medium';
}
