import { useEffect, useRef, useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { connection, errorMessage } from '../hub';
import type { PlanDocument, RepositoryPlans } from '../types';
import { Markdown } from '../components/Markdown';
import { Modal } from '../components/Modal';
import { hasPlanCosts, planCostTotal, PlanCosts } from '../components/PlanCosts';
import { PlanTasks } from '../components/PlanTasks';

type Selection = { repository: string; fileName: string };

function isSame(a: Selection | null, b: Selection | null) {
  return !!a && !!b && a.repository === b.repository && a.fileName === b.fileName;
}

/** Browses the plans saved in Plans/ by the git repositories under DevFolder. */
export function PlansView({ connected, active }: { connected: boolean; active: boolean }) {
  const [repositories, setRepositories] = useState<RepositoryPlans[]>([]);
  const [selected, setSelected] = useState<Selection | null>(null);
  const [document, setDocument] = useState<PlanDocument | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const navigate = useNavigate();
  // Only the latest GetPlan response is shown, whatever order the responses arrive in.
  const latestRequest = useRef(0);
  const [showFinished, setShowFinished] = useState(false);
  const [costsOpen, setCostsOpen] = useState(false);

  useEffect(() => {
    if (connected && active) {
      refresh();
    }
  }, [connected, active]);

  async function refresh() {
    setLoading(true);
    setError(null);
    const startRequest = latestRequest.current;
    try {
      const found = await connection.invoke<RepositoryPlans[]>('ListPlans');
      setRepositories(found);
      // A plan opened while the list was loading takes precedence over the selection this refresh started with.
      if (selected && latestRequest.current === startRequest) {
        if (found.some((r) => r.name === selected.repository && r.plans.some((p) => p.fileName === selected.fileName))) {
          await open(selected);
        } else {
          latestRequest.current++;
          setSelected(null);
          setCostsOpen(false);
          setDocument(null);
        }
      }
    } catch (err) {
      setError(errorMessage(err));
    } finally {
      setLoading(false);
    }
  }

  async function open(selection: Selection) {
    const request = ++latestRequest.current;
    setSelected(selection);
    setCostsOpen(false);
    setError(null);
    try {
      const found = await connection.invoke<PlanDocument>('GetPlan', selection.repository, selection.fileName);
      if (request === latestRequest.current) {
        setDocument(found);
      }
    } catch (err) {
      if (request === latestRequest.current) {
        setDocument(null);
        setError(errorMessage(err));
      }
    }
  }

  const shown = document && isSame(selected, { repository: document.repository, fileName: document.fileName }) ? document : null;
  const selectedPlan = selected && repositories.find((repository) => repository.name === selected.repository)?.plans.find((plan) => plan.fileName === selected.fileName);
  const costs = shown?.plan?.costs;
  const hasCosts = hasPlanCosts(costs);
  const canImplement = !!selectedPlan && !selectedPlan.finished;
  const inWorktree = !!selectedPlan?.inWorktree || shown?.worktreePath != null;
  const finishedCount = repositories.reduce((sum, repository) => sum + repository.plans.filter((plan) => plan.finished).length, 0);
  const visibleRepositories = repositories
    .map((repository) => ({ ...repository, plans: repository.plans.filter((plan) => showFinished || !plan.finished) }))
    .filter((repository) => repository.plans.length > 0);

  async function startImplementation() {
    if (!connected || !selectedPlan?.hasTasks || selectedPlan.finished || !selected) return;
    setError(null);
    try {
      const runId = await connection.invoke<string>('StartImplementation', { repository: selected.repository, fileName: selected.fileName });
      navigate('/runs', { state: { runId } });
    } catch (err) {
      setError(errorMessage(err));
    }
  }

  return (
    <div className="plans">
      <aside className="plans-list">
        {finishedCount > 0 && (
          <div className="plans-toolbar">
            <label className="plans-show-finished">
              <input
                type="checkbox"
                role="switch"
                className="toggle-switch"
                checked={showFinished}
                aria-checked={showFinished}
                onChange={(e) => setShowFinished(e.target.checked)}
              />
              <span>Show finished plans ({finishedCount})</span>
            </label>
          </div>
        )}
        {!loading && repositories.length === 0 && <p className="hint">No plans found in DevFolder repositories.</p>}
        {!loading && repositories.length > 0 && visibleRepositories.length === 0 && <p className="hint">All plans are finished.</p>}
        {visibleRepositories.map((repository) => (
          <section key={repository.path} className="plans-group">
            <h3 title={repository.path}>{repository.name}</h3>
            {repository.plans.map((plan) => {
              const selection = { repository: repository.name, fileName: plan.fileName };
              return (
                <button key={plan.fileName} className={isSame(selected, selection) ? 'active' : ''} title={plan.fileName} onClick={() => open(selection)}>
                  <span className="plans-item-title">{plan.title}</span>
                  <span className="plans-item-meta">
                    {[
                      plan.date,
                      plan.hasTasks ? `${plan.doneCount}/${plan.taskCount}` : 'no tasks',
                      plan.inWorktree ? 'in worktree' : null,
                      typeof plan.totalCost === 'number' ? `$${plan.totalCost.toFixed(4)}` : null,
                    ]
                      .filter(Boolean)
                      .join(' · ')}
                  </span>
                </button>
              );
            })}
          </section>
        ))}
      </aside>
      <section className="plans-detail">
        {error && <p className="error">{error}</p>}
        {!selected ? (
          <p className="hint">Select a plan.</p>
        ) : shown ? (
          <>
            {(canImplement || hasCosts) && (
              <div className="plans-detail-toolbar">
                {canImplement && (
                  <button onClick={startImplementation} disabled={!connected || !selectedPlan.hasTasks}>
                    {inWorktree ? 'Resume implementation' : 'Implement'}
                  </button>
                )}
                {hasCosts && <button onClick={() => setCostsOpen(true)}>Costs (${planCostTotal(costs!).toFixed(4)})</button>}
              </div>
            )}
            <div className="plan-document">
              <Markdown text={shown.markdown} />
            </div>
            {shown.plan ? <PlanTasks plan={shown.plan} /> : <p className="hint">{shown.planError}</p>}
            {costsOpen && hasCosts && (
              <Modal title="Plan costs" onClose={() => setCostsOpen(false)}>
                <PlanCosts costs={costs} />
              </Modal>
            )}
          </>
        ) : (
          !error && <p className="hint">Loading...</p>
        )}
      </section>
    </div>
  );
}
