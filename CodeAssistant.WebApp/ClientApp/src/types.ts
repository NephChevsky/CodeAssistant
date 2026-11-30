export type ChatChunk = {
  kind: 'text' | 'tool' | 'usage';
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
};

export type RepositoryInfo = {
  name: string;
  path: string;
};

export type TaskComplexity = 'low' | 'medium' | 'high';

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

export type FeaturePlan = {
  title: string;
  repositoryRoot: string;
  summary: string;
  phases: PlanPhase[];
};

export type PlanSummary = {
  fileName: string;
  title: string;
  date: string | null;
  taskCount: number;
  doneCount: number;
  hasTasks: boolean;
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
};

export const models = ['claude-sonnet-5.5', 'claude-opus-5.5'];

export const reasoningEfforts = ['low', 'medium', 'high'];

export function defaultReasoningEffort(model: string): string {
  return model === 'claude-opus-5.5' ? 'high' : 'medium';
}
