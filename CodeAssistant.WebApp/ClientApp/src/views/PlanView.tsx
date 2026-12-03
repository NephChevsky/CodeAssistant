import { useEffect, useRef, useState } from 'react';
import { connection, errorMessage } from '../hub';
import type { FeaturePlan, PendingQuestion, PlanningPhase, RepositoryInfo, SavedPlan } from '../types';
import { Markdown } from '../components/Markdown';
import { PlanTasks } from '../components/PlanTasks';
import { QuestionCard } from '../components/QuestionCard';
import { ReviewCard } from '../components/ReviewCard';
import { SessionCost } from '../components/SessionCost';
import { ThinkingBlock } from '../components/ThinkingBlock';
import { defaultPlanModelSettings, ModelPicker, type ModelSettings } from '../components/ModelPicker';

type Entry =
  | { id: number; kind: 'message'; markdown: string }
  | { id: number; kind: 'tool'; name: string; summary: string }
  | { id: number; kind: 'question'; question: PendingQuestion; answer?: string }
  | { id: number; kind: 'review'; title: string; approveLabel: string; markdown: string; plans?: FeaturePlan[]; verdict?: string }
  | { id: number; kind: 'status'; tone: 'info' | 'success' | 'error'; text: string }
  | { id: number; kind: 'reasoning'; text: string; live: boolean };

type Status = 'idle' | 'running' | 'finished';

const phases: PlanningPhase[] = ['discovery', 'alignment', 'design', 'refinement', 'completed'];
const repositoryKey = 'codeassistant.plan.repositoryRoot';

let nextId = 0;

function capitalize(text: string) {
  return text.charAt(0).toUpperCase() + text.slice(1);
}

function endReasoning(entries: Entry[]): Entry[] {
  const last = entries[entries.length - 1];
  return last?.kind === 'reasoning' && last.live ? [...entries.slice(0, -1), { ...last, live: false }] : entries;
}

export function PlanView({ connected }: { connected: boolean }) {
  const [repositoryRoot, setRepositoryRoot] = useState(() => localStorage.getItem(repositoryKey) ?? '');
  const [repositories, setRepositories] = useState<RepositoryInfo[]>([]);
  const [description, setDescription] = useState('');
  const [settings, setSettings] = useState<ModelSettings>(defaultPlanModelSettings);
  const [status, setStatus] = useState<Status>('idle');
  const [sessionCost, setSessionCost] = useState(0);
  const [phase, setPhase] = useState<PlanningPhase | null>(null);
  const [entries, setEntries] = useState<Entry[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [activity, setActivity] = useState<string | null>(null);
  const bottom = useRef<HTMLDivElement>(null);

  useEffect(() => {
    bottom.current?.scrollIntoView({ block: 'end' });
  }, [entries]);

  useEffect(() => {
    if (!connected) {
      return;
    }
    connection
      .invoke<RepositoryInfo[]>('GetRepositories')
      .then((found) => {
        setRepositories(found);
        if (found.length > 0) {
          setRepositoryRoot((current) => found.find((r) => r.path.toLowerCase() === current.trim().toLowerCase())?.path ?? '');
        }
      })
      .catch((err) => setError(errorMessage(err)));
  }, [connected]);

  useEffect(() => {
    const add = (entry: Entry) => {
      setEntries((e) => [...endReasoning(e), entry]);
      setActivity(null);
    };
    const finish = (tone: 'info' | 'success' | 'error', text: string) => {
      add({ id: nextId++, kind: 'status', tone, text });
      setStatus('finished');
    };
    const reason = (text: string) => {
      setEntries((e) => {
        const last = e[e.length - 1];
        if (last?.kind === 'reasoning' && last.live) {
          return [...e.slice(0, -1), { ...last, text: last.text + text }];
        }
        return [...e, { id: nextId++, kind: 'reasoning', text, live: true }];
      });
      setActivity(null);
    };

    const handlers: [string, (...args: any[]) => void][] = [
      ['PlanPhase', (p: PlanningPhase) => {
        setPhase(p);
        setEntries(endReasoning);
      }],
      ['PlanReasoning', reason],
      ['PlanToolStarted', (name: string) => setActivity(`Running ${name}…`)],
      ['PlanUsage', (_responseCost: number, cost: number) => setSessionCost(cost)],
      ['PlanMessage', (markdown: string) => add({ id: nextId++, kind: 'message', markdown })],
      ['PlanTool', (name: string, summary: string) => add({ id: nextId++, kind: 'tool', name, summary })],
      ['PlanQuestion', (question: PendingQuestion) => add({ id: nextId++, kind: 'question', question })],
      ['PhaseReview', (p: PlanningPhase, markdown: string) =>
        add({ id: nextId++, kind: 'review', title: `${capitalize(p)} complete. Agree to move on?`, approveLabel: 'Continue', markdown })],
      ['PlanReview', (markdown: string, plans: FeaturePlan[]) =>
        add({ id: nextId++, kind: 'review', title: 'Plan for review', approveLabel: 'Approve, save and commit', markdown, plans })],
      ['PlanCompleted', (saved: SavedPlan[]) =>
        finish(
          saved.every((s) => s.commitHash) ? 'success' : 'info',
          `Saved ${saved.length} plan${saved.length === 1 ? '' : 's'}:\n${saved
            .map((s) => `${s.markdownPath} and ${s.jsonPath}${s.commitHash ? ` — committed ${s.commitHash}` : ` — ${s.commitError}`}`)
            .join('\n')}`)],
      ['PlanFailed', (message: string) => finish('error', `Planning failed: ${message}`)],
      ['PlanCancelled', () => finish('info', 'Planning cancelled.')],
    ];
    handlers.forEach(([name, handler]) => connection.on(name, handler));
    return () => handlers.forEach(([name, handler]) => connection.off(name, handler));
  }, []);

  function update(id: number, change: Partial<{ answer: string; verdict: string }>) {
    setEntries((e) => e.map((entry) => (entry.id === id ? ({ ...entry, ...change } as Entry) : entry)));
  }

  async function start() {
    setError(null);
    setEntries([]);
    setPhase(null);
    setSessionCost(0);
    setActivity(null);
    setStatus('running');
    try {
      await connection.invoke('StartPlan', { description, repositoryRoot, ...settings });
      localStorage.setItem(repositoryKey, repositoryRoot.trim());
    } catch (err) {
      setStatus('idle');
      setError(errorMessage(err));
    }
  }

  async function cancel() {
    try {
      await connection.invoke('CancelPlan');
    } catch (err) {
      setError(errorMessage(err));
    }
  }

  const running = status === 'running';
  const lastEntry = entries[entries.length - 1];
  const thinking = lastEntry?.kind === 'reasoning' && lastEntry.live;

  return (
    <div className="plan">
      <div className="plan-form" hidden={running}>
        <label className="wide">
          Repository
          {repositories.length > 0 ? (
            <select value={repositoryRoot} disabled={running} onChange={(e) => setRepositoryRoot(e.target.value)}>
              <option value="">Multi-Repository</option>
              {repositories.map((r) => (
                <option key={r.path} value={r.path}>
                  {r.name}
                </option>
              ))}
            </select>
          ) : (
            <input
              value={repositoryRoot}
              placeholder="Absolute path of the repository, e.g. D:\dev\MyProject"
              disabled={running}
              onChange={(e) => setRepositoryRoot(e.target.value)}
            />
          )}
        </label>
        <label className="wide">
          Feature
          <textarea
            value={description}
            rows={12}
            placeholder="Describe the feature to plan"
            disabled={running}
            onChange={(e) => setDescription(e.target.value)}
          />
        </label>
        <div className="toolbar">
          <ModelPicker value={settings} onChange={setSettings} disabled={running} />
          <button className="primary" onClick={start} disabled={!connected || (repositories.length === 0 && !repositoryRoot.trim()) || !description.trim()}>
            {status === 'finished' ? 'Plan again' : 'Start planning'}
          </button>
        </div>
        {error && <p className="error">{error}</p>}
      </div>

      {status !== 'idle' && (
        <div className="phase-row">
          <ol className="phases">
            {phases.map((p) => (
              <li key={p} className={phase === p ? 'current' : phase && phases.indexOf(p) < phases.indexOf(phase) ? 'done' : ''}>
                {p}
              </li>
            ))}
          </ol>
          <SessionCost cost={sessionCost} />
          {running && (
            <button className="cancel-button" onClick={cancel}>
              Cancel
            </button>
          )}
        </div>
      )}

      <div className="timeline">
        {entries.map((entry) => {
          switch (entry.kind) {
            case 'message':
              return (
                <div key={entry.id} className="message message-assistant">
                  <Markdown text={entry.markdown} />
                </div>
              );
            case 'tool':
              return (
                <div key={entry.id} className="message message-tool">
                  {entry.name}: {entry.summary}
                </div>
              );
            case 'question':
              return (
                <QuestionCard
                  key={entry.id}
                  question={entry.question}
                  answer={entry.answer}
                  active={running}
                  onAnswer={async (value) => {
                    await connection.invoke('AnswerQuestion', entry.question.id, value);
                    update(entry.id, { answer: value });
                  }}
                />
              );
            case 'review':
              return (
                <ReviewCard
                  key={entry.id}
                  title={entry.title}
                  markdown={entry.markdown}
                  verdict={entry.verdict}
                  active={running}
                  approveLabel={entry.approveLabel}
                  onReview={async (approved, feedback) => {
                    await connection.invoke('ReviewPlan', approved, approved ? null : feedback);
                    update(entry.id, { verdict: approved ? 'Agreed' : `Changes requested: ${feedback}` });
                  }}
                  extra={entry.plans?.map((plan, i) => (
                    <div key={i} className="review-plan">
                      {entry.plans!.length > 1 && (
                        <p className="review-plan-title">
                          {plan.title} <span className="hint">{plan.repositoryRoot}</span>
                        </p>
                      )}
                      <PlanTasks plan={plan} />
                    </div>
                  ))}
                />
              );
            case 'status':
              return (
                <div key={entry.id} className={`message message-status-${entry.tone}`}>
                  {entry.text}
                </div>
              );
            case 'reasoning':
              return <ThinkingBlock key={entry.id} text={entry.text} live={entry.live && running} />;
          }
        })}
        {running && activity && <div className="message message-thinking">{activity}</div>}
        {running && !activity && !thinking && <div className="message message-thinking">Working...</div>}
        <div ref={bottom} />
      </div>
    </div>
  );
}
