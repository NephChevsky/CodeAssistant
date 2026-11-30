import type { FeaturePlan, PlanTask, PlanTaskStatus } from '../types';
import { Markdown } from './Markdown';

function MetaItem({ label, values, code = false }: { label: string; values: string[]; code?: boolean }) {
  if (values.length === 0) {
    return null;
  }
  return (
    <span>
      {label}:{' '}
      {code
        ? values.map((value, i) => (
            <span key={i}>
              {i > 0 && ', '}
              <code>{value}</code>
            </span>
          ))
        : values.join(', ')}
    </span>
  );
}

const statusBadges: Record<PlanTaskStatus, { symbol: string; label: string }> = {
  todo: { symbol: '○', label: 'Todo' },
  inProgress: { symbol: '◐', label: 'In progress' },
  done: { symbol: '✓', label: 'Done' },
  failed: { symbol: '✗', label: 'Failed' },
  skipped: { symbol: '↷', label: 'Skipped' },
};

function TaskItem({ task }: { task: PlanTask }) {
  const status = statusBadges[task.status];
  const complexity = task.complexity ?? 'medium';
  return (
    <li className={`plan-task plan-task-${task.status}`}>
      <div className="plan-task-header">
        <span className="plan-task-badge" title={status.label}>
          {status.symbol}
        </span>
        <span className="plan-task-id">{task.id}</span>
        <span className="plan-task-complexity">{complexity}</span>
        <strong className="plan-task-title">{task.title}</strong>
      </div>
      {task.description && <Markdown text={task.description} />}
      <div className="plan-task-meta">
        <MetaItem label="Files" values={task.files} code />
        <MetaItem label="Depends on" values={task.dependsOn} />
        <MetaItem label="Parallel with" values={task.parallelWith} />
        <MetaItem label="Criteria" values={task.acceptanceCriterionIds} />
      </div>
    </li>
  );
}

/** Read-only task list of a plan, grouped by phase. */
export function PlanTasks({ plan }: { plan: FeaturePlan }) {
  const tasks = plan.phases.flatMap((phase) => phase.tasks);
  const done = tasks.filter((task) => task.status === 'done').length;
  const failed = tasks.filter((task) => task.status === 'failed').length;
  const skipped = tasks.filter((task) => task.status === 'skipped').length;
  const countParts = [`Tasks: ${done}/${tasks.length} done`];
  if (failed > 0) countParts.push(`${failed} failed`);
  if (skipped > 0) countParts.push(`${skipped} skipped`);
  return (
    <div className="plan-tasks">
      <p className="plan-tasks-count">{countParts.join(' · ')}</p>
      {plan.phases.map((phase, i) => (
        <section key={`${i}-${phase.name}`} className="plan-phase">
          <h3>{phase.name}</h3>
          {phase.goal && <p className="hint">{phase.goal}</p>}
          <ul className="plan-task-list">
            {phase.tasks.map((task, j) => (
              <TaskItem key={`${j}-${task.id}`} task={task} />
            ))}
          </ul>
        </section>
      ))}
    </div>
  );
}
