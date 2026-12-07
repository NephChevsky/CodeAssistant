import type { AgentRole, AgentSessionCost, ImplementationRunCost, ImplementationRunOutcome, PlanCostReport, PlanningCost } from '../types';

function Amount({ value }: { value: number | null | undefined }) {
  return <span title="AI credits / 100">${(value ?? 0).toFixed(4)}</span>;
}

function capitalize(value: string | null | undefined) {
  return value ? value[0].toUpperCase() + value.slice(1) : '';
}

function formatDate(value: string | null | undefined) {
  if (!value) return '';
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? value : date.toLocaleString();
}

const outcomeLabels: Record<ImplementationRunOutcome, string> = {
  inProgress: 'In progress',
  completed: 'Completed',
  stopped: 'Stopped',
  mergeFailed: 'Merge failed',
  failed: 'Failed',
  cancelled: 'Cancelled',
};

const roleSubtotals: { role: AgentRole; label: string }[] = [
  { role: 'orchestrator', label: 'Orchestrator' },
  { role: 'implementer', label: 'Implementers' },
  { role: 'reviewer', label: 'Reviewers' },
  { role: 'reporter', label: 'Reporter' },
];

function PlanningSection({ planning }: { planning: PlanningCost }) {
  const phases = planning.phases ?? [];
  const sharedWith = planning.sharedWith ?? [];
  const settings = [planning.model, planning.reasoningEffort].filter(Boolean).join(' / ');
  return (
    <section className="plan-costs-section">
      <h3>Planning</h3>
      {phases.length > 0 && (
        <table>
          <thead>
            <tr>
              <th>Phase</th>
              <th>Cost</th>
            </tr>
          </thead>
          <tbody>
            {phases.map((phase, i) => (
              <tr key={`${i}-${phase.phase}`}>
                <td>{capitalize(phase.phase)}</td>
                <td className="plan-costs-amount">
                  <Amount value={phase.cost} />
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
      <p className="plan-costs-line">
        Planning total: <Amount value={planning.total} />
        {settings && <> · Model: {settings}</>}
      </p>
      {planning.shared && (
        <p className="hint" title={sharedWith.join('\n')}>
          Shared with {sharedWith.length} other plan(s) from the same planning session
        </p>
      )}
    </section>
  );
}

function SessionRow({ session }: { session: AgentSessionCost }) {
  const settings = [session.model, session.reasoningEffort].filter(Boolean).join(' / ');
  return (
    <tr>
      <td>{session.agentId}</td>
      <td>{session.role}</td>
      <td>{(session.taskIds ?? []).join(', ')}</td>
      <td>{settings}</td>
      <td className="plan-costs-amount">
        <Amount value={session.cost} />
      </td>
    </tr>
  );
}

function RunBlock({ run }: { run: ImplementationRunCost }) {
  const sessions = run.sessions ?? [];
  return (
    <div className="plan-costs-run">
      <p className="plan-costs-line">
        Started {formatDate(run.startedAt)} · {outcomeLabels[run.outcome] ?? run.outcome} · Total: <Amount value={run.total} />
      </p>
      <p className="hint">
        {roleSubtotals.map(({ role, label }, i) => (
          <span key={role}>
            {i > 0 && ' · '}
            {label}: <Amount value={sessions.filter((session) => session.role === role).reduce((sum, session) => sum + (session.cost ?? 0), 0)} />
          </span>
        ))}
      </p>
      {sessions.length > 0 && (
        <table>
          <thead>
            <tr>
              <th>Agent</th>
              <th>Role</th>
              <th>Tasks</th>
              <th>Model / effort</th>
              <th>Cost</th>
            </tr>
          </thead>
          <tbody>
            {sessions.map((session, i) => (
              <SessionRow key={`${i}-${session.agentId}`} session={session} />
            ))}
          </tbody>
        </table>
      )}
    </div>
  );
}

export function hasPlanCosts(costs: PlanCostReport | null | undefined): boolean {
  return !!costs && (!!costs.planning || (costs.implementation ?? []).length > 0);
}

export function planCostTotal(costs: PlanCostReport): number {
  return (costs.planning?.total ?? 0) + (costs.implementation ?? []).reduce((sum, run) => sum + (run.total ?? 0), 0);
}

/** Read-only cost breakdown of a plan: planning phases and implementation runs, in US dollars. */
export function PlanCosts({ costs }: { costs: PlanCostReport | null | undefined }) {
  if (!costs || !hasPlanCosts(costs)) {
    return null;
  }
  const runs = costs.implementation ?? [];
  const total = planCostTotal(costs);
  return (
    <div className="plan-costs">
      <p className="plan-costs-total">
        Total cost: <Amount value={total} />
      </p>
      {costs.planning && <PlanningSection planning={costs.planning} />}
      {runs.length > 0 && (
        <section className="plan-costs-section">
          <h3>Implementation</h3>
          {runs.map((run, i) => (
            <RunBlock key={i} run={run} />
          ))}
        </section>
      )}
    </div>
  );
}
