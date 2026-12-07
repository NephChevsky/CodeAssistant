import { Fragment } from 'react';
import type { AgentInfo, PlanTask, RunEvent } from '../types';

export type TaskActivity = 'implementing' | 'inReview' | 'inProgress';

export type TaskProgress = {
  total: number;
  done: number;
  inProgress: number;
  failed: number;
  skipped: number;
  todo: number;
  active: { taskId: string; title: string; activity: TaskActivity }[];
};

export function buildTaskProgress(tasks: PlanTask[], events: RunEvent[], runActive: boolean): TaskProgress {
  const progress: TaskProgress = {
    total: tasks.length,
    done: 0,
    inProgress: 0,
    failed: 0,
    skipped: 0,
    todo: 0,
    active: [],
  };
  for (const t of tasks) progress[t.status]++;
  if (!runActive) return progress;

  const running = new Map<string, AgentInfo>();
  for (const e of events) {
    if (e.type === 'agentStarted') running.set(e.data.id, e.data);
    else if (e.type === 'agentFinished') running.delete(e.data.agentId);
  }
  const agents = [...running.values()];
  const has = (role: string, id: string) => agents.some((a) => a.role === role && a.taskIds.includes(id));

  for (const t of tasks) {
    if (t.status !== 'inProgress') continue;
    const activity: TaskActivity = has('reviewer', t.id) ? 'inReview' : has('implementer', t.id) ? 'implementing' : 'inProgress';
    progress.active.push({ taskId: t.id, title: t.title, activity });
  }
  return progress;
}

const activityText: Record<TaskActivity, string> = {
  implementing: 'implementing',
  inReview: 'in review',
  inProgress: 'in progress',
};

export function RunProgress({ progress }: { progress: TaskProgress }) {
  const { total, done, inProgress, failed, skipped, active } = progress;
  if (total === 0) return null;

  const segments: [string, number][] = [
    ['done', done],
    ['skipped', skipped],
    ['failed', failed],
    ['inProgress', inProgress],
  ];
  let count = `${done}/${total} done`;
  if (inProgress > 0) count += ` · ${inProgress} in progress`;
  if (failed > 0) count += ` · ${failed} failed`;
  if (skipped > 0) count += ` · ${skipped} skipped`;

  return (
    <div className="run-progress">
      <div
        className="run-progress-bar"
        role="progressbar"
        aria-valuemin={0}
        aria-valuemax={total}
        aria-valuenow={done}
        aria-label="Task progress"
      >
        {segments
          .filter(([, n]) => n > 0)
          .map(([name, n]) => (
            <span
              key={name}
              className={`run-progress-segment run-progress-${name}`}
              style={{ width: `${(n / total) * 100}%` }}
            />
          ))}
      </div>
      <span className="run-progress-count">{count}</span>
      {active.length > 0 && (
        <p className="run-progress-active">
          {active.map((a, i) => (
            <Fragment key={a.taskId}>
              {i > 0 && ' · '}
              <span className={`run-progress-task run-progress-task-${a.activity}`} title={a.title}>
                {`${a.taskId} ${activityText[a.activity]}`}
              </span>
            </Fragment>
          ))}
        </p>
      )}
    </div>
  );
}
