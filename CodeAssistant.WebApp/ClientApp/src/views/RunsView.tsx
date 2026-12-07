import { useEffect, useMemo, useRef, useState } from 'react';
import { useLocation } from 'react-router-dom';
import { connection, errorMessage } from '../hub';
import type { AgentInfo, FeaturePlan, PlanDocument, PlanTaskStatus, RunBranches, RunEvent, RunSnapshot, RunSummary } from '../types';
import { openCompareWindow } from '../compare';
import { Markdown } from '../components/Markdown';
import { PlanTasks } from '../components/PlanTasks';
import { RunProgress, buildTaskProgress } from '../components/RunProgress';
import { QuestionCard } from '../components/QuestionCard';
import { ReviewCard } from '../components/ReviewCard';
import { SessionCost } from '../components/SessionCost';
import { ThinkingBlock } from '../components/ThinkingBlock';

type AttachedRun = { runId: string; summary: RunSummary; events: RunEvent[] };

export type TimelineItem =
  | { kind: 'event'; key: string; event: RunEvent; index: number }
  | { kind: 'reasoning'; key: string; agentId: string; text: string; open: boolean };

type Timeline = { items: TimelineItem[]; activity: [agentId: string, toolName: string][] };

function buildTimeline(events: RunEvent[], finished: boolean): Timeline {
  const items: TimelineItem[] = [];
  const openItems = new Map<string, number>();
  const activity = new Map<string, string>();

  function close(agentId: string) {
    const index = openItems.get(agentId);
    if (index === undefined) return;
    const item = items[index];
    if (item.kind === 'reasoning') items[index] = { ...item, open: false };
    openItems.delete(agentId);
  }
  function closeAll() {
    for (const agentId of [...openItems.keys()]) close(agentId);
    activity.clear();
  }

  events.forEach((event, index) => {
    switch (event.type) {
      case 'reasoning': {
        const { agentId, text } = event.data;
        const openIndex = openItems.get(agentId);
        const item = openIndex === undefined ? undefined : items[openIndex];
        if (openIndex !== undefined && item?.kind === 'reasoning') {
          items[openIndex] = { ...item, text: item.text + text };
        } else {
          openItems.set(agentId, items.length);
          items.push({ kind: 'reasoning', key: `r-${event.seq}`, agentId, text, open: true });
        }
        return;
      }
      case 'toolStarted':
        activity.delete(event.data.agentId);
        activity.set(event.data.agentId, event.data.toolName);
        return;
      case 'message':
      case 'tool':
      case 'agentFinished':
        close(event.data.agentId);
        activity.delete(event.data.agentId);
        break;
      case 'finished':
        closeAll();
        break;
    }
    items.push({ kind: 'event', key: String(event.seq), event, index });
  });
  if (finished) closeAll();
  return { items, activity: [...activity] };
}

function label(value: string) {
  const spaced = value.replace(/([a-z])([A-Z])/g, '$1 $2');
  return spaced.charAt(0).toUpperCase() + spaced.slice(1);
}

export type AgentTab = { id: string; info?: AgentInfo; running: boolean; finished: boolean; currentTool?: string };

export function tabLabel(tab: Pick<AgentTab, 'id' | 'info'>) {
  if (tab.id === 'orchestrator') return 'Orchestrator';
  if (!tab.info) return tab.id;
  const tasks = tab.info.taskIds.length > 0 ? ` · ${tab.info.taskIds.join(', ')}` : '';
  return `${label(tab.info.role)} ${tab.id}${tasks}`;
}

export function buildAgentTabs(events: RunEvent[], finished: boolean) {
  const { items, activity } = buildTimeline(events, finished);
  const order: string[] = ['orchestrator'];
  const infos = new Map<string, AgentInfo>();
  const ended = new Set<string>();
  const reportTargets = new Map<number, string>();
  let reporter: string | undefined;
  const attentionQuestion = new Set<string>();
  let lastReview = -1;
  let lastReviewed = -1;

  function note(id: string) {
    if (!order.includes(id)) order.push(id);
  }
  events.forEach((event, index) => {
    switch (event.type) {
      case 'agentStarted':
        note(event.data.id);
        infos.set(event.data.id, event.data);
        if (event.data.role === 'reporter') reporter = event.data.id;
        break;
      case 'agentFinished': note(event.data.agentId); ended.add(event.data.agentId); break;
      case 'message': case 'tool': case 'reasoning': case 'toolStarted': note(event.data.agentId); break;
      case 'report': case 'reportFailed': reportTargets.set(index, reporter ?? 'orchestrator'); break;
      case 'question': attentionQuestion.add(event.data.id); break;
      case 'questionAnswered': attentionQuestion.delete(event.data.id); break;
      case 'finalReview': lastReview = index; break;
      case 'reviewed': lastReviewed = index; break;
    }
  });

  const timelines = new Map<string, TimelineItem[]>(order.map((id) => [id, []]));
  for (const item of items) {
    let target = 'orchestrator';
    if (item.kind === 'reasoning') target = item.agentId;
    else {
      const event = item.event;
      switch (event.type) {
        case 'agentStarted': target = event.data.id; break;
        case 'agentFinished': case 'message': case 'tool': target = event.data.agentId; break;
        case 'report': case 'reportFailed': target = reportTargets.get(item.index) ?? 'orchestrator'; break;
      }
    }
    timelines.get(target)!.push(item);
  }

  const tools = new Map(activity);
  const tabs: AgentTab[] = order.map((id) => {
    const isEnded = ended.has(id);
    return {
      id,
      info: infos.get(id),
      running: infos.has(id) && !isEnded && !finished,
      finished: isEnded,
      currentTool: tools.get(id),
    };
  });
  const attention = !finished && (attentionQuestion.size > 0 || (lastReview >= 0 && lastReviewed < lastReview));
  return { tabs, timelines, attention };
}

export function RunsView({ connected, active, epoch }: { connected: boolean; active: boolean; epoch: number }) {
  const location = useLocation();
  const navigationRunId = (location.state as { runId?: unknown } | null)?.runId;
  const [runs, setRuns] = useState<RunSummary[]>([]);
  const [selected, setSelected] = useState<string | null>(null);
  const [attached, setAttached] = useState<AttachedRun | null>(null);
  const [plan, setPlan] = useState<FeaturePlan | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [starting, setStarting] = useState(false);
  const [branches, setBranches] = useState<RunBranches | null>(null);
  const [selectedAgent, setSelectedAgent] = useState('orchestrator');
  const listRequest = useRef(0);
  // Serialize group membership changes so a late attach cannot undo a later detach.
  const membership = useRef<Promise<void>>(Promise.resolve());

  async function refresh() {
    const request = ++listRequest.current;
    try {
      const found = await connection.invoke<RunSummary[]>('ListRuns');
      if (request === listRequest.current) setRuns(found);
    } catch (err) {
      if (request === listRequest.current) setError(errorMessage(err));
    }
  }

  useEffect(() => {
    if (connected && active) void refresh();
  }, [connected, active]);

  useEffect(() => {
    if (typeof navigationRunId === 'string' && navigationRunId) {
      setSelected(navigationRunId);
      if (connected) void refresh();
    }
  }, [navigationRunId, location.key]);

  useEffect(() => {
    if (!connected || !selected) return;
    const runId = selected;
    let disposed = false;
    let ready = false;
    let lastSeq = 0;
    let buffered: RunEvent[] = [];
    setAttached(null);
    setPlan(null);
    setError(null);

    function merge(events: RunEvent[]) {
      const accepted = events.slice().sort((a, b) => a.seq - b.seq).filter((event) => {
        if (event.seq <= lastSeq) return false;
        lastSeq = event.seq;
        return true;
      });
      if (!accepted.length) return;
      setAttached((current) => current?.runId === runId ? { ...current, events: [...current.events, ...accepted] } : current);
      if (accepted.some((event) => event.type === 'finished')) void refresh();
    }
    function onEvent(eventRunId: string, event: RunEvent) {
      if (disposed || eventRunId !== runId) return;
      if (!ready) buffered.push(event);
      else merge([event]);
    }
    connection.on('RunEvent', onEvent);
    membership.current = membership.current.catch(() => {}).then(async () => {
      if (disposed) return;
      try {
        const snapshot = await connection.invoke<RunSnapshot>('AttachRun', runId);
        if (disposed) return;
        setAttached({ runId, summary: snapshot.summary, events: [] });
        ready = true;
        merge([...snapshot.events, ...buffered]);
        buffered = [];
      } catch (err) {
        if (!disposed) setError(errorMessage(err));
      }
    });
    return () => {
      disposed = true;
      connection.off('RunEvent', onEvent);
      membership.current = membership.current.catch(() => {}).then(async () => {
        try { await connection.invoke('DetachRun', runId); } catch { /* The connection may already have closed. */ }
      });
    };
  }, [selected, connected, epoch]);

  const shown = attached?.runId === selected ? attached : null;
  const review = shown?.events.findLast((event) => event.type === 'finalReview');
  useEffect(() => {
    if (!shown || review || !connected) return;
    let disposed = false;
    // Snapshots contain events, not a plan: fetch the saved/worktree plan until finalReview supplies one.
    connection.invoke<PlanDocument>('GetPlan', shown.summary.repository, shown.summary.planFileName).then(
      (document) => { if (!disposed) setPlan(document.plan); },
      (err) => { if (!disposed) setError(errorMessage(err)); },
    );
    return () => { disposed = true; };
  }, [shown?.runId, shown?.summary.repository, shown?.summary.planFileName, !!review, connected]);

  async function resume(run: RunSummary) {
    setStarting(true);
    setError(null);
    try {
      const runId = await connection.invoke<string>('StartImplementation', { repository: run.repository, fileName: run.planFileName });
      setSelected(runId);
      await refresh();
    } catch (err) {
      setError(errorMessage(err));
    } finally {
      setStarting(false);
    }
  }

  const events = shown?.events ?? [];
  const statuses = new Map<string, PlanTaskStatus>();
  const agents = new Map<string, AgentInfo>();
  const answers = new Map<string, string>();
  let state = shown?.summary.state;
  let cost = shown?.summary.cost ?? 0;
  let finished = shown ? !shown.summary.active : false;
  for (const event of events) {
    switch (event.type) {
      case 'state': state = event.data.state; break;
      case 'usage': cost = event.data.cost; break;
      case 'taskStatus': statuses.set(event.data.taskId, event.data.status); break;
      case 'agentStarted': agents.set(event.data.id, event.data); break;
      case 'questionAnswered': answers.set(event.data.id, event.data.answer); break;
      case 'finished': state = event.data.outcome; finished = true; break;
    }
  }
  const sourcePlan = review?.data.plan ?? plan;
  const livePlan = sourcePlan && {
    ...sourcePlan,
    phases: sourcePlan.phases.map((phase) => ({
      ...phase,
      tasks: phase.tasks.map((task) => ({ ...task, status: statuses.get(task.id) ?? task.status })),
    })),
  };
  const shownTasks = livePlan?.phases.flatMap((phase) => phase.tasks);
  const runActive = !!shown && !finished;
  const progress = shownTasks ? buildTaskProgress(shownTasks, events, runActive) : null;
  useEffect(() => { setBranches(null); }, [shown?.runId]);
  useEffect(() => { setSelectedAgent('orchestrator'); }, [shown?.runId]);
  useEffect(() => {
    if (!shown || !connected) return;
    let disposed = false;
    connection.invoke<RunBranches>('GetRunBranches', shown.runId).then(
      (result) => { if (!disposed) setBranches(result); },
      () => { if (!disposed) setBranches(null); },
    );
    return () => { disposed = true; };
  }, [shown?.runId, state, connected]);
  const lastReportEvent = events.findLast((event) => event.type === 'reportStarted' || event.type === 'report' || event.type === 'reportFailed');
  const generating = lastReportEvent ? lastReportEvent.type === 'reportStarted' : !!shown?.summary.reportGenerating;
  const grouped = useMemo(() => buildAgentTabs(events, finished), [events, finished]);
  const activeAgent = grouped.tabs.some((tab) => tab.id === selectedAgent) ? selectedAgent : 'orchestrator';
  const timelineItems = grouped.timelines.get(activeAgent) ?? [];
  const activeTab = grouped.tabs.find((tab) => tab.id === activeAgent);
  const runningAgents = grouped.tabs.filter((tab) => tab.id === 'orchestrator' || tab.running);
  function activityText(tab: AgentTab) {
    return tab.currentTool ? `Running ${tab.currentTool}…` : 'Working…';
  }

  function agentLabel(id: string) {
    const agent = agents.get(id);
    return agent ? `${label(agent.role)} ${agent.id}` : id;
  }
  function roleClass(id: string) {
    return agents.get(id)?.role ?? 'unknown';
  }

  return (
    <div className="runs">
      <aside className="runs-list">
        <button onClick={refresh} disabled={!connected}>Refresh</button>
        {runs.length === 0 && <p className="hint">No runs found.</p>}
        {runs.map((run) => {
          const isShown = !!run.runId && run.runId === shown?.runId;
          const runState = isShown ? state ?? run.state : run.state;
          const done = isShown && shownTasks ? shownTasks.filter((task) => task.status === 'done').length : run.doneCount;
          return (
            <div className={`run-list-item${run.runId && run.runId === selected ? ' active' : ''}`} key={run.runId ?? `${run.repository}:${run.planId}`}>
              <button className="run-select" disabled={!run.runId} onClick={() => setSelected(run.runId)}>
                <strong>{run.title}</strong>
                <span className="run-meta">{run.repository}</span>
                <span className="run-meta"><span className={`run-state run-state-${runState}`}>{label(runState)}</span> · {done}/{run.taskCount} · ${(isShown ? cost : run.cost).toFixed(4)}</span>
              </button>
              {run.resumable && <button onClick={() => resume(run)} disabled={!connected || starting}>Resume</button>}
            </div>
          );
        })}
      </aside>
      <section className="runs-detail">
        {error && <p className="error">{error}</p>}
        {!selected ? <p className="hint">Select a run.</p> : !shown ? !error && <p className="hint">Loading...</p> : (
          <>
            <header className="run-header">
              <h2>{shown.summary.title}</h2>
              <span className={`run-state run-state-${state}`}>{label(state ?? shown.summary.state)}</span>
              <SessionCost cost={cost} />
              {branches?.branchExists && branches.sourceBranch && <button onClick={() => openCompareWindow(branches.repository, branches.sourceBranch!, branches.branch)} disabled={!connected}>View diff</button>}
              {runActive && <button className="cancel-button" disabled={!connected} onClick={async () => {
                try { await connection.invoke('CancelRun', shown.runId); } catch (err) { setError(errorMessage(err)); }
              }}>Cancel</button>}
            </header>
            {progress && <RunProgress progress={progress} />}
            <details className="run-tasks">
              <summary>Tasks</summary>
              {livePlan ? <PlanTasks plan={livePlan} /> : <p className="hint">Plan tasks are unavailable.</p>}
            </details>
            <div className="run-agent-tabs" role="tablist">
              {grouped.tabs.map((tab) => {
                const role = tab.id === 'orchestrator' ? 'orchestrator' : tab.info?.role ?? 'unknown';
                const isRunning = tab.running && runActive;
                return (
                  <button key={tab.id} role="tab" aria-selected={tab.id === activeAgent} onClick={() => setSelectedAgent(tab.id)}
                    className={`run-agent-tab agent-${role}${tab.id === activeAgent ? ' active' : ''}${isRunning ? ' running' : ''}${tab.finished ? ' finished' : ''}`}>
                    {tabLabel(tab)}
                    {isRunning && <span className="run-agent-running-dot" aria-label="running" />}
                    {tab.finished && <span className="run-agent-done" title="Finished">✓</span>}
                    {tab.id === 'orchestrator' && grouped.attention && <span className="run-agent-attention" title="Needs your input">!</span>}
                  </button>
                );
              })}
            </div>
            <div className="timeline run-timeline">
              {activeAgent === 'orchestrator' && runActive && (
                <div className="run-running-agents">
                  <strong>Running agents</strong>
                  {runningAgents.length === 0 ? <p className="hint">No agents running</p> : runningAgents.map((tab) => (
                    <button key={tab.id} className={`run-running-agent agent-${tab.id === 'orchestrator' ? 'orchestrator' : tab.info?.role ?? 'unknown'}`} onClick={() => setSelectedAgent(tab.id)}>
                      <span className="run-running-agent-label">{tabLabel(tab)}</span>
                      {tab.info && <span className="run-meta"> · {tab.info.model}</span>}
                      <span className="run-agent-activity"> · {activityText(tab)}</span>
                    </button>
                  ))}
                </div>
              )}
              {timelineItems.map((item) => {
                if (item.kind === 'reasoning') {
                  return <ThinkingBlock key={item.key} label={<span className={`agent-label agent-${roleClass(item.agentId)}`}>{agentLabel(item.agentId)}</span>} text={item.text} live={item.open && !finished} />;
                }
                const { event, index } = item;
                switch (event.type) {
                  case 'agentStarted':
                    return <div key={event.seq} className={`agent-label agent-${event.data.role}`}>{label(event.data.role)} {event.data.id}{event.data.taskIds.length > 0 && ` · ${event.data.taskIds.join(', ')}`} · {event.data.model}/{event.data.reasoningEffort}{event.data.worktreePath && <> · <code>{event.data.worktreePath}</code></>}</div>;
                  case 'message':
                    return <div key={event.seq} className="message message-assistant"><span className={`agent-label agent-${roleClass(event.data.agentId)}`}>{agentLabel(event.data.agentId)}</span><Markdown text={event.data.markdown} /></div>;
                  case 'tool':
                    return <div key={event.seq} className="message message-tool"><span className={`agent-label agent-${roleClass(event.data.agentId)}`}>{agentLabel(event.data.agentId)}</span> · {event.data.toolName}: {event.data.summary}</div>;
                  case 'agentFinished':
                    return <div key={event.seq} className="message message-status-info">{agentLabel(event.data.agentId)} finished: {event.data.summary}</div>;
                  case 'question':
                    return <QuestionCard key={event.seq} question={event.data} answer={answers.get(event.data.id)} active={connected && runActive} onAnswer={async (answer) => { await connection.invoke('AnswerRunQuestion', shown.runId, event.data.id, answer); }} />;
                  case 'finalReview': {
                    const verdictEvent = events.slice(index + 1).find((next) => next.type === 'reviewed' || next.type === 'finalReview');
                    const verdict = verdictEvent?.type === 'reviewed' ? `${verdictEvent.data.approved ? 'Approved' : 'Changes requested'}${verdictEvent.data.feedback ? `: ${verdictEvent.data.feedback}` : ''}` : undefined;
                    const canReview = connected && runActive && !verdictEvent;
                    return <ReviewCard key={event.seq} title="Final review" markdown={event.data.markdown} extra={<pre className="run-diff"><code>{event.data.diffStat}</code></pre>} active={canReview} verdict={verdict} disabled={generating} approveLabel="Approve and merge" onReview={async (approved, feedback) => { await connection.invoke('ReviewRun', shown.runId, approved, feedback); }} />;
                  }
                  case 'report':
                    return (
                      <div key={event.seq} className="card report-card">
                        <p className="card-title">Run report<span className={`verdict-badge verdict-${event.data.verdict}`}>{event.data.verdict === 'acceptable' ? 'Acceptable' : 'Needs changes'}</span></p>
                        <div className="plan-document"><Markdown text={event.data.markdown} /></div>
                        <p className="report-path">Saved to {event.data.filePath}</p>
                      </div>
                    );
                  case 'reportStarted':
                    return <div key={event.seq} className="message message-status-info">Generating report…</div>;
                  case 'reportFailed':
                    return <div key={event.seq} className="message message-status-error">Report failed: {event.data.message}</div>;
                  case 'finished':
                    return <div key={event.seq} className={`message message-status-${event.data.outcome === 'completed' ? 'success' : event.data.outcome === 'failed' || event.data.outcome === 'mergeFailed' ? 'error' : 'info'}`}>{label(event.data.outcome)}: {event.data.message}</div>;
                  case 'state':
                    return <div key={event.seq} className="message message-status-info">{label(event.data.state)}</div>;
                  default: return null;
                }
              })}
              {runActive && activeTab?.currentTool && (
                <div key={`activity-${activeAgent}`} className="hint run-activity">{agentLabel(activeAgent)} · Running {activeTab.currentTool}…</div>
              )}
            </div>
          </>
        )}
      </section>
    </div>
  );
}
