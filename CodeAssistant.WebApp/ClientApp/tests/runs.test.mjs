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
