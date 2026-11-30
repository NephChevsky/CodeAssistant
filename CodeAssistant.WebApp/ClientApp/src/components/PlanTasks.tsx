import type { FeaturePlan, PlanTask } from '../types';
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

function TaskItem({ task }: { task: PlanTask }) {
  const done = task.status === 'done';
  return (
    <li className={`plan-task plan-task-${task.status}`}>
      <div className="plan-task-header">
        <span className="plan-task-badge" title={done ? 'done' : 'todo'}>
          {done ? '✓' : '○'}
        </span>
        <span className="plan-task-id">{task.id}</span>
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
  return (
    <div className="plan-tasks">
      <p className="plan-tasks-count">{`Tasks: ${done}/${tasks.length} done`}</p>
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
