import { test } from 'node:test';
import assert from 'node:assert/strict';
import { byComponent, createHarness, find, findAll, flush, loadComponent, require, text } from './harness.mjs';

const React = require('react');
const { renderToStaticMarkup } = require('react-dom/server');

const task = (id, status = 'todo', extra = {}) => ({ id, title: `Title ${id}`, description: `Description of ${id}`, status, files: [], dependsOn: [], parallelWith: [], acceptanceCriterionIds: [], ...extra });

const plan = {
  title: 'Example plan',
  repositoryRoot: 'D:\\dev\\Example',
  summary: 'Summary',
  phases: [
    { name: 'First phase', goal: 'First goal', tasks: [task('T1.1', 'done', { files: ['src/a.ts'], acceptanceCriterionIds: ['AC-01'] }), task('T1.2', 'todo', { dependsOn: ['T1.1'] })] },
    { name: 'Second phase', goal: '', tasks: [task('T2.1')] },
  ],
};

test('plan tasks render phases, tasks, statuses and the done count', async () => {
  const Markdown = ({ text }) => React.createElement('div', { className: 'markdown' }, text);
  const { PlanTasks } = await loadComponent('src/components/PlanTasks.tsx', (name) => (name === './Markdown' ? { Markdown } : require(name)));
  const markup = renderToStaticMarkup(React.createElement(PlanTasks, { plan }));

  for (const expected of ['First phase', 'Second phase', 'First goal', 'T1.1', 'T1.2', 'T2.1', 'Title T1.2', 'Description of T2.1', 'Tasks: 1/3 done', '<code>src/a.ts</code>', 'Depends on: T1.1', 'Criteria: AC-01']) {
    assert.ok(markup.includes(expected), `missing ${expected}`);
  }
  assert.equal(markup.match(/plan-task-done/g)?.length, 1);
  assert.equal(markup.match(/plan-task-todo/g)?.length, 2);
  assert.ok(!markup.includes('Parallel with'));
  assert.ok(!markup.includes('<input') && !markup.includes('<button'));
});

const repositories = [
  { name: 'CodeAssistant', path: 'D:\\dev\\CodeAssistant', plans: [{ fileName: '20261130-browse.plan.md', title: 'Browse plans', date: '2026-11-30', taskCount: 3, doneCount: 1, hasTasks: true }] },
  { name: 'GenericLibs.Net', path: 'D:\\dev\\GenericLibs.Net', plans: [{ fileName: '20261125-cost.plan.md', title: 'Cost reporting', date: '2026-11-25', taskCount: 0, doneCount: 0, hasTasks: false }] },
];

const planButton = (tree, title) => find(tree, (node) => node.type === 'button' && find(node.props.children, (child) => child.props?.className === 'plans-item-title' && child.props.children === title));

test('plans view lists plans by repository and shows the selected plan', async () => {
  const documents = {
    '20261130-browse.plan.md': { repository: 'CodeAssistant', fileName: '20261130-browse.plan.md', markdown: '# Plan: Browse plans', plan, planError: null },
    '20261125-cost.plan.md': { repository: 'GenericLibs.Net', fileName: '20261125-cost.plan.md', markdown: '# Plan: Cost reporting', plan: null, planError: 'No task data (missing .plan.json).' },
  };
  const harness = createHarness({ invoke: async (method, _repository, fileName) => (method === 'ListPlans' ? repositories : documents[fileName]) });
  const { PlansView } = await loadComponent('src/views/PlansView.tsx', harness.requireModule);

  let tree = harness.render(PlansView, { connected: true, active: false });
  assert.deepEqual(harness.invocations, []);
  tree = harness.render(PlansView, { connected: true, active: true });
  await flush();
  tree = harness.render(PlansView, { connected: true, active: true });
  assert.deepEqual(harness.invocations, [['ListPlans']]);

  assert.deepEqual(findAll(tree, (node) => node.type === 'h3').map(text), ['CodeAssistant', 'GenericLibs.Net']);
  assert.equal(text(planButton(tree, 'Browse plans')), 'Browse plans2026-11-30 · 1/3');
  assert.equal(text(planButton(tree, 'Cost reporting')), 'Cost reporting2026-11-25 · no tasks');
  assert.ok(text(find(tree, (node) => node.props?.className === 'plans-detail')).includes('Select a plan.'));

  await planButton(tree, 'Browse plans').props.onClick();
  tree = harness.render(PlansView, { connected: true, active: true });
  assert.deepEqual(harness.invocations.at(-1), ['GetPlan', 'CodeAssistant', '20261130-browse.plan.md']);
  assert.equal(planButton(tree, 'Browse plans').props.className, 'active');
  assert.equal(find(tree, byComponent('Markdown'))?.props.text, '# Plan: Browse plans');
  assert.equal(find(tree, byComponent('PlanTasks'))?.props.plan, plan);

  await planButton(tree, 'Cost reporting').props.onClick();
  tree = harness.render(PlansView, { connected: true, active: true });
  assert.deepEqual(harness.invocations.at(-1), ['GetPlan', 'GenericLibs.Net', '20261125-cost.plan.md']);
  assert.equal(find(tree, byComponent('Markdown'))?.props.text, '# Plan: Cost reporting');
  assert.equal(find(tree, byComponent('PlanTasks')), undefined);
  assert.ok(text(find(tree, (node) => node.props?.className === 'plans-detail')).includes('No task data (missing .plan.json).'));
  assert.equal(find(tree, (node) => node.type === 'button' && node.props.children === 'Implement').props.disabled, true);
});

test('plans view starts implementation and navigates to the run', async () => {
  const implementationPlan = {
    name: 'CodeAssistant',
    path: 'D:\\dev\\CodeAssistant',
    plans: [{ fileName: '20261130-implement.plan.md', title: 'Implement plan', date: '2026-11-30', taskCount: 1, doneCount: 0, hasTasks: true, inWorktree: false }],
  };
  const document = { repository: 'CodeAssistant', fileName: '20261130-implement.plan.md', markdown: '# Implement plan', plan, planError: null, worktreePath: null };
  const harness = createHarness({
    invoke: async (method) => {
      if (method === 'ListPlans') return [implementationPlan];
      if (method === 'GetPlan') return document;
      if (method === 'StartImplementation') return 'run-123';
    },
  });
  const { PlansView } = await loadComponent('src/views/PlansView.tsx', harness.requireModule);
  let tree = harness.render(PlansView, { connected: true, active: true });
  await flush();
  tree = harness.render(PlansView, { connected: true, active: true });
  await planButton(tree, 'Implement plan').props.onClick();
  tree = harness.render(PlansView, { connected: true, active: true });

  const implement = find(tree, (node) => node.type === 'button' && node.props.children === 'Implement');
  assert.ok(implement);
  assert.equal(implement.props.disabled, false);
  await implement.props.onClick();
  assert.deepEqual(harness.invocations.at(-1), ['StartImplementation', { repository: 'CodeAssistant', fileName: '20261130-implement.plan.md' }]);
  assert.deepEqual(harness.navigations, [['/runs', { state: { runId: 'run-123' } }]]);
  tree = harness.render(PlansView, { connected: false, active: true });
  assert.equal(find(tree, (node) => node.type === 'button' && node.props.children === 'Implement').props.disabled, true);
});

test('plans view shows worktree state and implementation hub errors inline', async () => {
  const worktreePlan = {
    name: 'CodeAssistant',
    path: 'D:\\dev\\CodeAssistant',
    plans: [{ fileName: '20261130-resume.plan.md', title: 'Resume plan', date: '2026-11-30', taskCount: 1, doneCount: 0, hasTasks: true, inWorktree: true }],
  };
  const document = { repository: 'CodeAssistant', fileName: '20261130-resume.plan.md', markdown: '# Resume plan', plan, planError: null, worktreePath: 'C:\\worktrees\\plan' };
  const harness = createHarness({
    invoke: async (method) => {
      if (method === 'ListPlans') return [worktreePlan];
      if (method === 'GetPlan') return document;
      if (method === 'StartImplementation') throw new Error('A run is already active.');
    },
  });
  const { PlansView } = await loadComponent('src/views/PlansView.tsx', harness.requireModule);
  let tree = harness.render(PlansView, { connected: true, active: true });
  await flush();
  tree = harness.render(PlansView, { connected: true, active: true });
  assert.ok(text(planButton(tree, 'Resume plan')).includes('in worktree'));
  await planButton(tree, 'Resume plan').props.onClick();
  tree = harness.render(PlansView, { connected: true, active: true });

  const resume = find(tree, (node) => node.type === 'button' && node.props.children === 'Resume implementation');
  assert.ok(resume);
  assert.equal(resume.props.disabled, false);
  await resume.props.onClick();
  tree = harness.render(PlansView, { connected: true, active: true });
  assert.ok(text(find(tree, (node) => node.props?.className === 'plans-detail')).includes('A run is already active.'));
  assert.deepEqual(harness.navigations, []);
});

test('plans view clears the selection when the plan disappears on refresh', async () => {
  let listed = repositories;
  const harness = createHarness({ invoke: async (method) => (method === 'ListPlans' ? listed : { repository: 'CodeAssistant', fileName: '20261130-browse.plan.md', markdown: 'md', plan, planError: null }) });
  const { PlansView } = await loadComponent('src/views/PlansView.tsx', harness.requireModule);
  let tree = harness.render(PlansView, { connected: true, active: true });
  await flush();
  tree = harness.render(PlansView, { connected: true, active: true });
  await planButton(tree, 'Browse plans').props.onClick();
  tree = harness.render(PlansView, { connected: true, active: true });
  assert.ok(find(tree, byComponent('PlanTasks')));

  listed = [];
  await find(tree, (node) => node.type === 'button' && node.props.children === 'Refresh').props.onClick();
  tree = harness.render(PlansView, { connected: true, active: true });
  assert.equal(find(tree, byComponent('PlanTasks')), undefined);
  assert.ok(text(find(tree, (node) => node.props?.className === 'plans-detail')).includes('Select a plan.'));
  assert.ok(text(find(tree, (node) => node.props?.className === 'plans-list')).includes('No plans found in DevFolder repositories.'));
});

test('a plan opened while the list refreshes stays selected', async () => {
  let releaseList;
  let deferList = false;
  const documents = {
    '20261130-browse.plan.md': { repository: 'CodeAssistant', fileName: '20261130-browse.plan.md', markdown: 'A', plan, planError: null },
    '20261125-cost.plan.md': { repository: 'GenericLibs.Net', fileName: '20261125-cost.plan.md', markdown: 'B', plan: null, planError: 'none' },
  };
  const harness = createHarness({
    invoke: async (method, _repository, fileName) => {
      if (method !== 'ListPlans') return documents[fileName];
      if (deferList) await new Promise((resolve) => { releaseList = resolve; });
      return repositories;
    },
  });
  const { PlansView } = await loadComponent('src/views/PlansView.tsx', harness.requireModule);
  let tree = harness.render(PlansView, { connected: true, active: true });
  await flush();
  tree = harness.render(PlansView, { connected: true, active: true });
  await planButton(tree, 'Browse plans').props.onClick();
  tree = harness.render(PlansView, { connected: true, active: true });

  deferList = true;
  const refreshing = find(tree, (node) => node.type === 'button' && node.props.children === 'Refresh').props.onClick();
  await flush();
  await planButton(tree, 'Cost reporting').props.onClick();
  releaseList();
  await refreshing;
  tree = harness.render(PlansView, { connected: true, active: true });
  assert.deepEqual(harness.invocations.filter(([method]) => method === 'GetPlan').map(([, , fileName]) => fileName), ['20261130-browse.plan.md', '20261125-cost.plan.md']);
  assert.equal(planButton(tree, 'Cost reporting').props.className, 'active');
  assert.equal(find(tree, byComponent('Markdown'))?.props.text, 'B');
});

test('plan question card invokes the answer callback and retains the answer', async () => {
  globalThis.localStorage = { getItem: () => '', setItem() {} };
  const harness = createHarness();
  const { PlanView } = await loadComponent('src/views/PlanView.tsx', harness.requireModule);
  harness.render(PlanView);
  const question = { id: 'QUESTION-001', question: 'Choose an option', choices: ['A', 'B'], allowFreeform: true };
  harness.handlers.get('PlanQuestion')(question);
  const tree = harness.render(PlanView);
  const card = find(tree, byComponent('QuestionCard'));
  assert.deepEqual(card.props.question, question);

  const cardTree = card.type({ ...card.props, active: true });
  await find(cardTree, (node) => node.type === 'button' && node.props.children === 'A').props.onClick();
  assert.deepEqual(harness.invocations.at(-1), ['AnswerQuestion', 'QUESTION-001', 'A']);
  assert.equal(find(harness.render(PlanView), byComponent('QuestionCard'))?.props.answer, 'A');
  delete globalThis.localStorage;
});

test('plan review card renders plan tasks and invokes the review callback', async () => {
  globalThis.localStorage = { getItem: () => '', setItem() {} };
  const harness = createHarness();
  const { PlanView } = await loadComponent('src/views/PlanView.tsx', harness.requireModule);
  harness.render(PlanView);
  const second = { ...plan, title: 'Second plan', repositoryRoot: 'D:\\dev\\Other' };
  harness.handlers.get('PlanReview')('# Plan', [plan, second]);
  const tree = harness.render(PlanView);
  const card = find(tree, byComponent('ReviewCard'));
  assert.equal(card.props.title, 'Plan for review');
  assert.equal(card.props.markdown, '# Plan');
  assert.equal(card.props.approveLabel, 'Approve and save');

  const cardTree = card.type({ ...card.props, active: true });
  assert.equal(find(cardTree, byComponent('Markdown'))?.props.text, '# Plan');
  assert.deepEqual(findAll(cardTree, byComponent('PlanTasks')).map((node) => node.props.plan), [plan, second]);
  assert.ok(text(cardTree).includes('Second plan'));
  await find(cardTree, (node) => node.type === 'button' && node.props.children === 'Approve and save').props.onClick();
  assert.deepEqual(harness.invocations.at(-1), ['ReviewPlan', true, null]);
  await card.props.onReview(false, 'Please clarify');
  assert.deepEqual(harness.invocations.at(-1), ['ReviewPlan', false, 'Please clarify']);
  delete globalThis.localStorage;
});
