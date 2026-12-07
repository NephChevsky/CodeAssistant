import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createHarness, findAll, flush, loadComponent, text } from './harness.mjs';

const summary = { runId: 'r1', planId: 'feature', planFileName: 'feature.plan.md', repository: 'Repo', title: 'Feature', state: 'running', active: true, resumable: false, taskCount: 1, doneCount: 0, cost: 0 };
const worktreePath = 'D:\\worktrees\\feature\\.tasks\\Repo\\T1';
const agentStarted = (seq, id, role, extra = {}) => ({ seq, type: 'agentStarted', data: { id, role, taskIds: [], model: 'm', reasoningEffort: 'high', ...extra } });

test('runs view shows the worktree path on implementer agent lines only', async () => {
  const events = [
    agentStarted(1, 'orchestrator', 'orchestrator'),
    agentStarted(2, 'impl-1', 'implementer', { taskIds: ['T1'], worktreePath }),
  ];
  const invoke = async (method) => (method === 'ListRuns' ? [summary] : method === 'AttachRun' ? { summary, events } : method === 'GetRunBranches' ? null : { plan: null });
  const harness = createHarness({ invoke, state: { runId: 'r1' } });
  const { RunsView } = await loadComponent('src/views/RunsView.tsx', harness.requireModule);

  harness.render(RunsView, { connected: true, active: true, epoch: 0 });
  harness.render(RunsView, { connected: true, active: true, epoch: 0 });
  await flush();
  const tree = harness.render(RunsView, { connected: true, active: true, epoch: 0 });

  const lines = findAll(tree, (node) => typeof node.props?.className === 'string' && node.props.className.startsWith('agent-label')).map(text);
  const implementer = lines.find((line) => line.includes('impl-1'));
  const orchestrator = lines.find((line) => line.includes('orchestrator'));
  assert.ok(implementer?.includes(worktreePath), implementer);
  assert.ok(orchestrator && !orchestrator.includes('.tasks'), orchestrator);
});

test('final review with a generating report has no report button and blocks approval', async () => {
  const events = [
    { seq: 1, type: 'finalReview', data: { summary: 'Done', diffStat: '1 file changed', plan: null, branch: 'feature', worktreePath, markdown: '# Review' } },
    { seq: 2, type: 'reportStarted', data: {} },
  ];
  const invoke = async (method) => (method === 'ListRuns' ? [summary] : method === 'AttachRun' ? { summary, events } : method === 'GetRunBranches' ? null : { plan: null });
  const harness = createHarness({ invoke, state: { runId: 'r1' } });
  const { RunsView } = await loadComponent('src/views/RunsView.tsx', harness.requireModule);

  harness.render(RunsView, { connected: true, active: true, epoch: 0 });
  harness.render(RunsView, { connected: true, active: true, epoch: 0 });
  await flush();
  const tree = harness.render(RunsView, { connected: true, active: true, epoch: 0 });

  const buttons = findAll(tree, (node) => node.type === 'button').map(text);
  assert.ok(!buttons.some((label) => label.includes('Generate report') || label.includes('Regenerate report')), buttons.join('|'));
  assert.ok(text(tree).includes('Generating report…'));
  const card = findAll(tree, (node) => typeof node.type === 'function' && node.type.name === 'ReviewCard')[0];
  assert.ok(card, 'ReviewCard rendered');
  assert.equal(card.props.disabled, true);
});

const ev = (seq, type, data = {}) => ({ seq, type, data });
const kinds = (items) => items.map((i) => (i.kind === 'reasoning' ? 'reasoning' : i.event.type));

async function loadGrouping() {
  const harness = createHarness({ invoke: async () => null, state: {} });
  return loadComponent('src/views/RunsView.tsx', harness.requireModule);
}

test('buildAgentTabs orders tabs orchestrator first then by start and labels them with task ids', async () => {
  const { buildAgentTabs, tabLabel } = await loadGrouping();
  const { tabs } = buildAgentTabs([
    agentStarted(1, 'impl-2', 'implementer', { taskIds: ['T1', 'T2'] }),
    agentStarted(2, 'orchestrator', 'orchestrator'),
    agentStarted(3, 'rev-1', 'reviewer'),
  ], false);
  assert.deepEqual(tabs.map((t) => t.id), ['orchestrator', 'impl-2', 'rev-1']);
  assert.deepEqual(tabs.map(tabLabel), ['Orchestrator', 'Implementer impl-2 · T1, T2', 'Reviewer rev-1']);
});

test('buildAgentTabs routes agent events to their tab and run-wide events to the orchestrator', async () => {
  const { buildAgentTabs } = await loadGrouping();
  const { timelines } = buildAgentTabs([
    agentStarted(1, 'impl-1', 'implementer'),
    ev(2, 'message', { agentId: 'impl-1', markdown: 'a' }),
    ev(3, 'reasoning', { agentId: 'impl-1', text: 'think' }),
    ev(4, 'tool', { agentId: 'impl-1', toolName: 'x', summary: 's' }),
    ev(5, 'message', { agentId: 'orchestrator', markdown: 'o' }),
    ev(6, 'question', { id: 'q1' }),
    ev(7, 'finalReview', { markdown: 'r' }),
    ev(8, 'reportStarted'),
    ev(9, 'state', { state: 'running' }),
    ev(10, 'finished', { outcome: 'completed', message: '' }),
  ], false);
  assert.deepEqual(kinds(timelines.get('impl-1')), ['agentStarted', 'message', 'reasoning', 'tool']);
  assert.deepEqual(kinds(timelines.get('orchestrator')), ['message', 'question', 'finalReview', 'reportStarted', 'state', 'finished']);
});

test('buildAgentTabs computes running, finished and current tool flags', async () => {
  const { buildAgentTabs } = await loadGrouping();
  const events = [
    agentStarted(1, 'impl-1', 'implementer'),
    agentStarted(2, 'impl-2', 'implementer'),
    ev(3, 'toolStarted', { agentId: 'impl-1', toolName: 'run_command' }),
    ev(4, 'agentFinished', { agentId: 'impl-2', summary: '' }),
  ];
  const byId = (tabs, id) => tabs.find((t) => t.id === id);
  const live = buildAgentTabs(events, false).tabs;
  assert.equal(byId(live, 'impl-1').running, true);
  assert.equal(byId(live, 'impl-1').currentTool, 'run_command');
  assert.equal(byId(live, 'impl-2').running, false);
  assert.equal(byId(live, 'impl-2').finished, true);
  const done = buildAgentTabs(events, true).tabs;
  assert.ok(done.every((t) => !t.running));
});

test('buildAgentTabs routes reports to the latest reporter tab or the orchestrator', async () => {
  const { buildAgentTabs } = await loadGrouping();
  const withReporters = buildAgentTabs([
    agentStarted(1, 'reporter-1', 'reporter'),
    ev(2, 'report', { verdict: 'acceptable', markdown: 'm', filePath: 'f' }),
    agentStarted(3, 'reporter-2', 'reporter'),
    ev(4, 'reportFailed', { message: 'bad' }),
  ], false).timelines;
  assert.deepEqual(kinds(withReporters.get('reporter-1')), ['agentStarted', 'report']);
  assert.deepEqual(kinds(withReporters.get('reporter-2')), ['agentStarted', 'reportFailed']);
  assert.deepEqual(kinds(withReporters.get('orchestrator')), []);
  const none = buildAgentTabs([ev(1, 'reportFailed', { message: 'bad' })], false).timelines;
  assert.deepEqual(kinds(none.get('orchestrator')), ['reportFailed']);
});

test('buildAgentTabs flags attention for pending questions and unreviewed final reviews', async () => {
  const { buildAgentTabs } = await loadGrouping();
  const q = ev(1, 'question', { id: 'q1' });
  const review = ev(3, 'finalReview', { markdown: 'r' });
  assert.equal(buildAgentTabs([q], false).attention, true);
  assert.equal(buildAgentTabs([q, ev(2, 'questionAnswered', { id: 'q1', answer: 'a' })], false).attention, false);
  assert.equal(buildAgentTabs([review], false).attention, true);
  assert.equal(buildAgentTabs([review, ev(4, 'reviewed', { approved: true, feedback: '' })], false).attention, false);
  assert.equal(buildAgentTabs([q, review], true).attention, false);
});

test('buildAgentTabs always has an orchestrator tab', async () => {
  const { buildAgentTabs } = await loadGrouping();
  const { tabs, timelines, attention } = buildAgentTabs([], false);
  assert.deepEqual(tabs.map((t) => t.id), ['orchestrator']);
  assert.deepEqual(timelines.get('orchestrator'), []);
  assert.equal(attention, false);
});
