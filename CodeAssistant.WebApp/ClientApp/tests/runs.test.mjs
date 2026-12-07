import { test } from 'node:test';
import assert from 'node:assert/strict';
import { byComponent, createHarness, find, findAll, flush, loadComponent, require, text } from './harness.mjs';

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
  let tree = harness.render(RunsView, { connected: true, active: true, epoch: 0 });

  const agentLines = (root) => findAll(root, (node) => typeof node.props?.className === 'string' && node.props.className.startsWith('agent-label')).map(text);
  const orchestrator = agentLines(tree).find((line) => line.includes('orchestrator'));
  assert.ok(orchestrator && !orchestrator.includes('.tasks'), orchestrator);

  const tab = findAll(tree, (node) => node.props?.role === 'tab').find((node) => text(node).includes('impl-1'));
  tab.props.onClick();
  tree = harness.render(RunsView, { connected: true, active: true, epoch: 0 });
  const implementer = agentLines(tree).find((line) => line.includes('impl-1'));
  assert.ok(implementer?.includes(worktreePath), implementer);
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

const msg = (seq, agentId, markdown) => ev(seq, 'message', { agentId, markdown });
const props = { connected: true, active: true, epoch: 0 };
const markdowns = (tree) => findAll(tree, (n) => n.type?.name === 'Markdown').map((n) => n.props.text);
const tabs = (tree) => findAll(tree, (n) => n.props?.role === 'tab');
const tabByName = (tree, name) => tabs(tree).find((n) => text(n).includes(name));
const classOf = (node) => node.props.className.split(' ');

async function mountRun(events, { runs = [summary], active = true, plan = null } = {}) {
  const run = { ...summary, active };
  const invoke = async (method, id) => (method === 'ListRuns' ? runs : method === 'AttachRun' ? { summary: { ...run, runId: id }, events } : method === 'GetRunBranches' ? null : { plan });
  const harness = createHarness({ invoke, state: { runId: 'r1' } });
  const { RunsView } = await loadComponent('src/views/RunsView.tsx', harness.requireModule);
  const render = () => harness.render(RunsView, props);
  render(); render();
  await flush();
  if (plan) { render(); await flush(); }
  return { harness, render, tree: render() };
}

test('default tab shows only orchestrator messages', async () => {
  const { tree } = await mountRun([agentStarted(1, 'orchestrator', 'orchestrator'), agentStarted(2, 'impl-1', 'implementer', { taskIds: ['T1'] }), msg(3, 'orchestrator', 'orch says'), msg(4, 'impl-1', 'impl says')]);
  const shown = markdowns(tree);
  assert.ok(shown.includes('orch says'));
  assert.ok(!shown.includes('impl says'));
  assert.ok(classOf(tabByName(tree, 'Orchestrator')).includes('active'));
});

test('clicking the impl-1 tab shows its messages and not the orchestrator ones', async () => {
  const { tree, render } = await mountRun([agentStarted(1, 'orchestrator', 'orchestrator'), agentStarted(2, 'impl-1', 'implementer', { taskIds: ['T1'] }), msg(3, 'orchestrator', 'orch says'), msg(4, 'impl-1', 'impl says')]);
  tabByName(tree, 'impl-1').props.onClick();
  const shown = markdowns(render());
  assert.ok(shown.includes('impl says'));
  assert.ok(!shown.includes('orch says'));
});

test('running agents panel selects an agent tab and finished tabs are marked', async () => {
  const { tree, render } = await mountRun([
    agentStarted(1, 'orchestrator', 'orchestrator'),
    agentStarted(2, 'impl-1', 'implementer', { taskIds: ['T1'] }),
    agentStarted(3, 'rev-1', 'reviewer', { taskIds: ['T1'] }),
    msg(4, 'impl-1', 'impl says'),
    ev(5, 'agentFinished', { agentId: 'rev-1', summary: 'ok' }),
    ev(6, 'toolStarted', { agentId: 'impl-1', toolName: 'run_command' }),
  ]);
  const panel = findAll(tree, (n) => n.props?.className === 'run-running-agents')[0];
  assert.ok(panel, 'panel rendered');
  const entry = findAll(panel, (n) => n.type === 'button').find((n) => text(n).includes('impl-1'));
  assert.ok(text(entry).includes('Running run_command…'), text(entry));
  assert.ok(!findAll(panel, (n) => n.type === 'button').some((n) => text(n).includes('rev-1')));

  const reviewerTab = tabByName(tree, 'rev-1');
  assert.ok(classOf(reviewerTab).includes('finished'));
  assert.equal(findAll(reviewerTab, (n) => n.props?.className === 'run-agent-running-dot').length, 0);
  assert.equal(findAll(tabByName(tree, 'impl-1'), (n) => n.props?.className === 'run-agent-running-dot').length, 1);

  entry.props.onClick();
  const next = render();
  assert.ok(classOf(tabByName(next, 'impl-1')).includes('active'));
  assert.ok(markdowns(next).includes('impl says'));
  assert.equal(findAll(next, (n) => n.props?.className === 'run-running-agents').length, 0);
});

test('report card renders only in the reporter tab', async () => {
  const { tree, render } = await mountRun([
    agentStarted(1, 'orchestrator', 'orchestrator'),
    agentStarted(2, 'reporter-1', 'reporter'),
    ev(3, 'report', { verdict: 'acceptable', markdown: 'rep', filePath: 'f.md' }),
  ]);
  const cards = (t) => findAll(t, (n) => typeof n.props?.className === 'string' && n.props.className.includes('report-card'));
  assert.equal(cards(tree).length, 0);
  tabByName(tree, 'reporter-1').props.onClick();
  assert.equal(cards(render()).length, 1);
});

test('orchestrator tab shows the attention badge for an unanswered question', async () => {
  const { tree } = await mountRun([agentStarted(1, 'orchestrator', 'orchestrator'), ev(2, 'question', { id: 'q1', question: 'Q?', options: [] })]);
  const badge = findAll(tabByName(tree, 'Orchestrator'), (n) => n.props?.className === 'run-agent-attention');
  assert.equal(badge.length, 1);
  assert.equal(text(badge[0]), '!');
});

test('selecting another run resets to the orchestrator tab', async () => {
  const other = { ...summary, runId: 'r2', title: 'Other' };
  const { tree, render, harness } = await mountRun([agentStarted(1, 'orchestrator', 'orchestrator'), agentStarted(2, 'impl-1', 'implementer', { taskIds: ['T1'] })], { runs: [summary, other] });
  tabByName(tree, 'impl-1').props.onClick();
  const picked = render();
  assert.ok(classOf(tabByName(picked, 'impl-1')).includes('active'));
  const select = findAll(picked, (n) => n.props?.className === 'run-select')[1];
  select.props.onClick();
  render();
  await flush();
  render();
  const after = render();
  assert.ok(classOf(tabByName(after, 'Orchestrator')).includes('active'));
  assert.ok(!classOf(tabByName(after, 'impl-1')).includes('active'));
});

const React = require('react');
const { renderToStaticMarkup } = require('react-dom/server');
const progressTask = (id, status) => ({ id, title: `Title ${id}`, description: '', status, files: [], dependsOn: [], parallelWith: [], acceptanceCriterionIds: [] });
const started = (seq, id, role, taskIds) => ({ seq, type: 'agentStarted', data: { id, role, taskIds, model: 'm', reasoningEffort: 'high' } });
const finished = (seq, agentId) => ({ seq, type: 'agentFinished', data: { agentId } });
const loadProgress = () => loadComponent('src/components/RunProgress.tsx');

test('buildTaskProgress counts every status', async () => {
  const { buildTaskProgress } = await loadProgress();
  const tasks = [progressTask('T1', 'done'), progressTask('T2', 'done'), progressTask('T3', 'inProgress'), progressTask('T4', 'failed'), progressTask('T5', 'skipped'), progressTask('T6', 'todo')];
  const p = buildTaskProgress(tasks, [], true);
  assert.deepEqual([p.total, p.done, p.inProgress, p.failed, p.skipped, p.todo], [6, 2, 1, 1, 1, 1]);
});

test('buildTaskProgress derives activity from agent events', async () => {
  const { buildTaskProgress } = await loadProgress();
  const tasks = [progressTask('T1', 'inProgress')];
  const activity = (events) => buildTaskProgress(tasks, events, true).active.map((a) => a.activity);
  assert.deepEqual(activity([started(1, 'i1', 'implementer', ['T1'])]), ['implementing']);
  assert.deepEqual(activity([started(1, 'i1', 'implementer', ['T1']), started(2, 'r1', 'reviewer', ['T1'])]), ['inReview']);
  assert.deepEqual(activity([started(1, 'i1', 'implementer', ['T1']), started(2, 'r1', 'reviewer', ['T1']), finished(3, 'r1'), finished(4, 'i1')]), ['inProgress']);
});

test('buildTaskProgress has no active tasks when the run is not active', async () => {
  const { buildTaskProgress } = await loadProgress();
  const p = buildTaskProgress([progressTask('T1', 'inProgress')], [started(1, 'i1', 'implementer', ['T1'])], false);
  assert.deepEqual(p.active, []);
});

test('RunsView renders RunProgress from the plan and taskStatus events, keeping Tasks collapsed', async () => {
  const plan = { phases: [{ tasks: [progressTask('T1', 'todo'), progressTask('T2', 'todo')] }] };
  const { tree } = await mountRun([
    agentStarted(1, 'impl-1', 'implementer', { taskIds: ['T2'] }),
    ev(2, 'taskStatus', { taskId: 'T1', status: 'done' }),
    ev(3, 'taskStatus', { taskId: 'T2', status: 'inProgress' }),
  ], { plan });
  const node = find(tree, byComponent('RunProgress'));
  assert.ok(node);
  assert.equal(node.props.progress.done, 1);
  assert.equal(node.props.progress.total, 2);
  assert.deepEqual(node.props.progress.active, [{ taskId: 'T2', title: 'Title T2', activity: 'implementing' }]);
  const details = find(tree, (n) => n.props?.className === 'run-tasks');
  assert.equal(details.props.open, undefined);
});

test('RunsView does not render RunProgress without a plan', async () => {
  const { tree } = await mountRun([agentStarted(1, 'orchestrator', 'orchestrator')]);
  assert.equal(find(tree, byComponent('RunProgress')), undefined);
});

test('RunProgress renders counts and the active line', async () => {
  const { RunProgress, buildTaskProgress } = await loadProgress();
  const tasks = [progressTask('T1', 'done'), progressTask('T2', 'done'), progressTask('T3', 'inProgress'), progressTask('T4', 'failed'), progressTask('T5', 'todo')];
  const markup = renderToStaticMarkup(React.createElement(RunProgress, { progress: buildTaskProgress(tasks, [started(1, 'i1', 'implementer', ['T3'])], true) }));
  assert.ok(markup.includes('2/5 done · 1 in progress · 1 failed'), markup);
  assert.ok(!markup.includes('skipped'));
  assert.ok(markup.includes('T3 implementing'), markup);

  const idle = renderToStaticMarkup(React.createElement(RunProgress, { progress: buildTaskProgress(tasks, [], false) }));
  assert.ok(!idle.includes('run-progress-active'));
  assert.equal(renderToStaticMarkup(React.createElement(RunProgress, { progress: buildTaskProgress([], [], true) })), '');
});
