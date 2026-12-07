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
  assert.equal(find(tree, (node) => node.type === 'button' && text(node) === 'Refresh'), undefined);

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

test('plans view clears the selection when the plan disappears after reopening the tab', async () => {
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
  harness.render(PlansView, { connected: true, active: false });
  harness.render(PlansView, { connected: true, active: true });
  await flush();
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
  tree = harness.render(PlansView, { connected: true, active: false });
  tree = harness.render(PlansView, { connected: true, active: true });
  await flush();
  await planButton(tree, 'Cost reporting').props.onClick();
  releaseList();
  await flush();
  await flush();
  tree = harness.render(PlansView, { connected: true, active: true });
  assert.deepEqual(harness.invocations.filter(([method]) => method === 'GetPlan').map(([, , fileName]) => fileName), ['20261130-browse.plan.md', '20261125-cost.plan.md']);
  assert.equal(planButton(tree, 'Cost reporting').props.className, 'active');
  assert.equal(find(tree, byComponent('Markdown'))?.props.text, 'B');
});

test('plan costs render planning phases, the shared note, runs, role subtotals and sessions with 4 decimals', async () => {
  const { PlanCosts } = await loadComponent('src/components/PlanCosts.tsx');
  const costs = {
    planning: {
      total: 1,
      phases: [{ phase: 'discovery', cost: 0.1 }, { phase: 'alignment', cost: 0.2 }, { phase: 'design', cost: 0.3 }, { phase: 'refinement', cost: 0.4 }],
      model: 'claude-opus-5.5',
      reasoningEffort: 'high',
      shared: true,
      sharedWith: ['D:\\dev\\Other', 'D:\\dev\\Third'],
      completedAt: '2026-11-30T10:00:00Z',
    },
    implementation: [
      {
        startedAt: '2026-11-30T11:00:00Z',
        outcome: 'completed',
        total: 1.23456,
        sessions: [
          { agentId: 'orchestrator', role: 'orchestrator', taskIds: [], model: 'claude-opus-5.5', reasoningEffort: 'high', cost: 0.5 },
          { agentId: 'impl-1', role: 'implementer', taskIds: ['T1.1', 'T1.2'], model: 'claude-sonnet-5.5', reasoningEffort: 'medium', cost: 0.25 },
          { agentId: 'impl-2', role: 'implementer', taskIds: ['T2.1'], model: 'claude-sonnet-5.5', reasoningEffort: 'medium', cost: 0.125 },
          { agentId: 'review-1', role: 'reviewer', taskIds: ['T1.1'], model: 'claude-opus-5.5', reasoningEffort: 'low', cost: 0.0625 },
        ],
      },
      {
        startedAt: '2026-11-30T12:00:00Z',
        outcome: 'stopped',
        total: 0.4,
        sessions: [
          { agentId: 'orchestrator', role: 'orchestrator', taskIds: [], model: 'claude-opus-5.5', reasoningEffort: 'high', cost: 0.2 },
          { agentId: 'impl-3', role: 'implementer', taskIds: ['T3.1'], model: 'claude-sonnet-5.5', reasoningEffort: 'medium', cost: 0.15 },
          { agentId: 'review-2', role: 'reviewer', taskIds: ['T3.1'], model: 'claude-opus-5.5', reasoningEffort: 'low', cost: 0.05 },
        ],
      },
    ],
  };
  const markup = renderToStaticMarkup(React.createElement(PlanCosts, { costs }));
  const plain = markup.replace(/<[^>]+>/g, '');

  for (const expected of [
    'Total cost: $2.6346',
    'Discovery$0.1000',
    'Design$0.3000', 'Alignment$0.2000', 'Refinement$0.4000',
    'Planning total: $1.0000',
    'claude-opus-5.5 / high',
    'Shared with 2 other plan(s) from the same planning session',
    'Completed · Total: $1.2346',
    'Stopped · Total: $0.4000',
    'Orchestrator: $0.5000 · Implementers: $0.3750 · Reviewers: $0.0625',
    'Orchestrator: $0.2000 · Implementers: $0.1500 · Reviewers: $0.0500',
    'orchestratororchestratorclaude-opus-5.5 / high$0.5000',
    'impl-2implementerT2.1claude-sonnet-5.5 / medium$0.1250',
    'impl-3implementerT3.1claude-sonnet-5.5 / medium$0.1500',
    'impl-1implementerT1.1, T1.2claude-sonnet-5.5 / medium$0.2500',
    'review-1reviewerT1.1claude-opus-5.5 / low$0.0625',
  ]) {
    assert.ok(plain.includes(expected), `missing ${expected}`);
  }
  assert.ok(markup.includes('title="D:\\dev\\Other\nD:\\dev\\Third"'));
  assert.ok(markup.includes('title="AI credits / 100"'));
  assert.ok(!markup.includes('<input') && !markup.includes('<button'));

  assert.equal(renderToStaticMarkup(React.createElement(PlanCosts, { costs: null })), '');
  assert.equal(renderToStaticMarkup(React.createElement(PlanCosts, { costs: { implementation: [] } })), '');
  const unshared = renderToStaticMarkup(React.createElement(PlanCosts, { costs: { planning: { total: 0.5, shared: false } } })).replace(/<[^>]+>/g, '');
  assert.ok(unshared.includes('Total cost: $0.5000') && !unshared.includes('Shared with') && !unshared.includes('Implementation'));
});

test('plans view shows the total cost in the list and the cost breakdown in a popup', async () => {
  const costs = { planning: { total: 0.5, phases: [], shared: false, sharedWith: [] }, implementation: [] };
  const costedPlan = { ...plan, costs };
  const listed = [
    {
      name: 'CodeAssistant',
      path: 'D:\\dev\\CodeAssistant',
      plans: [
        { fileName: '20261130-costed.plan.md', title: 'Costed plan', date: '2026-11-30', taskCount: 3, doneCount: 1, hasTasks: true, totalCost: 1.23456 },
        { fileName: '20261130-free.plan.md', title: 'Free plan', date: '2026-11-30', taskCount: 3, doneCount: 1, hasTasks: true, totalCost: null },
      ],
    },
  ];
  const documents = {
    '20261130-costed.plan.md': { repository: 'CodeAssistant', fileName: '20261130-costed.plan.md', markdown: 'A', plan: costedPlan, planError: null },
    '20261130-free.plan.md': { repository: 'CodeAssistant', fileName: '20261130-free.plan.md', markdown: 'B', plan, planError: null },
  };
  const harness = createHarness({ invoke: async (method, _repository, fileName) => (method === 'ListPlans' ? listed : documents[fileName]) });
  const { PlansView } = await loadComponent('src/views/PlansView.tsx', harness.requireModule);
  let tree = harness.render(PlansView, { connected: true, active: true });
  await flush();
  tree = harness.render(PlansView, { connected: true, active: true });
  assert.equal(text(planButton(tree, 'Costed plan')), 'Costed plan2026-11-30 · 1/3 · $1.2346');
  assert.equal(text(planButton(tree, 'Free plan')), 'Free plan2026-11-30 · 1/3');

  await planButton(tree, 'Costed plan').props.onClick();
  tree = harness.render(PlansView, { connected: true, active: true });
  const detail = find(tree, (node) => node.props?.className === 'plans-detail');
  const children = detail.props.children[1].props.children.filter((child) => child && typeof child === 'object');
  assert.deepEqual(children.map((child) => (typeof child.type === 'function' ? child.type.name : child.props.className)), ['plans-detail-toolbar', 'plan-document', 'PlanTasks']);
  assert.equal(find(tree, byComponent('PlanCosts')), undefined);
  assert.equal(find(tree, byComponent('Modal')), undefined);

  const costsButton = (root) => find(root, (node) => node.type === 'button' && text(node).startsWith('Costs'));
  assert.equal(text(costsButton(tree)), 'Costs ($0.5000)');
  costsButton(tree).props.onClick();
  tree = harness.render(PlansView, { connected: true, active: true });
  const modal = find(tree, byComponent('Modal'));
  assert.equal(modal.props.title, 'Plan costs');
  assert.equal(find(modal, byComponent('PlanCosts')).props.costs, costs);

  modal.props.onClose();
  tree = harness.render(PlansView, { connected: true, active: true });
  assert.equal(find(tree, byComponent('Modal')), undefined);

  costsButton(tree).props.onClick();
  tree = harness.render(PlansView, { connected: true, active: true });
  assert.ok(find(tree, byComponent('Modal')));

  await planButton(tree, 'Free plan').props.onClick();
  tree = harness.render(PlansView, { connected: true, active: true });
  assert.equal(find(tree, byComponent('Modal')), undefined);
  assert.equal(costsButton(tree), undefined);
  assert.ok(find(tree, byComponent('PlanTasks')));
});

test('modal has no backdrop click handler, closes on Escape and on the close button', async () => {
  const harness = createHarness();
  const { Modal } = await loadComponent('src/components/Modal.tsx', harness.requireModule);
  let closed = 0;
  const onClose = () => { closed++; };
  const tree = Modal({ title: 'T', onClose, children: 'X' });
  assert.equal(tree.props.className, 'modal-backdrop');
  assert.equal(tree.props.onClick, undefined);
  const dialog = find(tree, (node) => node.props?.role === 'dialog');
  assert.equal(dialog.props['aria-modal'], 'true');
  dialog.props.onKeyDown({ key: 'Enter', stopPropagation() {} });
  assert.equal(closed, 0);
  dialog.props.onKeyDown({ key: 'Escape', stopPropagation() {} });
  assert.equal(closed, 1);
  find(tree, (node) => node.props?.['aria-label'] === 'Close').props.onClick();
  assert.equal(closed, 2);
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
  assert.equal(card.props.approveLabel, 'Approve, save and commit');

  const cardTree = card.type({ ...card.props, active: true });
  assert.equal(find(cardTree, byComponent('Markdown'))?.props.text, '# Plan');
  assert.deepEqual(findAll(cardTree, byComponent('PlanTasks')).map((node) => node.props.plan), [plan, second]);
  assert.ok(text(cardTree).includes('Second plan'));
  await find(cardTree, (node) => node.type === 'button' && node.props.children === 'Approve, save and commit').props.onClick();
  assert.deepEqual(harness.invocations.at(-1), ['ReviewPlan', true, null]);
  await card.props.onReview(false, 'Please clarify');
  assert.deepEqual(harness.invocations.at(-1), ['ReviewPlan', false, 'Please clarify']);
  delete globalThis.localStorage;
});

const finishedRepositories = [
  { name: 'CodeAssistant', path: 'D:\\dev\\CodeAssistant', plans: [
    { fileName: 'open.plan.md', title: 'Open plan', date: '2026-11-30', taskCount: 2, doneCount: 1, hasTasks: true, finished: false },
    { fileName: 'done.plan.md', title: 'Done plan', date: '2026-11-29', taskCount: 2, doneCount: 2, hasTasks: true, finished: true },
  ] },
  { name: 'Done.Repo', path: 'D:\\dev\\Done.Repo', plans: [{ fileName: 'other.plan.md', title: 'Other done', date: '2026-11-28', taskCount: 1, doneCount: 1, hasTasks: true, finished: true }] },
];

const finishedSwitch = (tree) => {
  const label = find(tree, (node) => node.type === 'label' && text(node).includes('Show finished plans'));
  return label && { label, input: find(label, (node) => node.type === 'input' && node.props.type === 'checkbox') };
};

async function loadPlansView(listed) {
  const harness = createHarness({
    invoke: async (method, repository, fileName) => (method === 'ListPlans' ? listed : { repository, fileName, markdown: `# ${fileName}`, plan: null, planError: null }),
  });
  const { PlansView } = await loadComponent('src/views/PlansView.tsx', harness.requireModule);
  const render = () => harness.render(PlansView, { connected: true, active: true });
  render();
  await flush();
  return { render, tree: render() };
}

test('plans view hides finished plans until the switch is turned on', async () => {
  const { render, tree: initial } = await loadPlansView(finishedRepositories);
  assert.ok(planButton(initial, 'Open plan'));
  assert.equal(planButton(initial, 'Done plan'), undefined);
  assert.equal(planButton(initial, 'Other done'), undefined);
  assert.deepEqual(findAll(initial, (node) => node.type === 'h3').map(text), ['CodeAssistant']);
  const box = finishedSwitch(initial);
  assert.equal(box.input.props.role, 'switch');
  assert.ok(text(box.label).includes('Show finished plans (2)'));
  assert.ok(!box.input.props.checked);

  box.input.props.onChange({ target: { checked: true } });
  const shown = render();
  assert.ok(planButton(shown, 'Done plan'));
  assert.ok(planButton(shown, 'Other done'));
  assert.deepEqual(findAll(shown, (node) => node.type === 'h3').map(text), ['CodeAssistant', 'Done.Repo']);
  assert.equal(finishedSwitch(shown).input.props.checked, true);
});

test('plans view keeps the details of a selected finished plan when it gets hidden', async () => {
  const { render, tree: initial } = await loadPlansView(finishedRepositories);
  finishedSwitch(initial).input.props.onChange({ target: { checked: true } });
  await planButton(render(), 'Done plan').props.onClick();
  finishedSwitch(render()).input.props.onChange({ target: { checked: false } });
  const tree = render();
  assert.equal(planButton(tree, 'Done plan'), undefined);
  assert.equal(find(tree, byComponent('Markdown'))?.props.text, '# done.plan.md');
});

test('plans view shows a hint when all plans are finished and no switch without finished plans', async () => {
  const allFinished = await loadPlansView([finishedRepositories[1]]);
  const hint = text(find(allFinished.tree, (node) => node.props?.className === 'plans-list'));
  assert.ok(hint.includes('All plans are finished.'));
  assert.ok(!text(allFinished.tree).includes('No plans found'));

  const none = await loadPlansView(repositories);
  assert.equal(finishedSwitch(none.tree), undefined);
  assert.equal(findAll(none.tree, (node) => node.type === 'input').length, 0);
  assert.equal(find(none.tree, (node) => node.props?.className === 'plans-toolbar'), undefined);
});

test('plans view hides the Implement button and empty toolbar for finished plans', async () => {
  const { render, tree: initial } = await loadPlansView(finishedRepositories);
  finishedSwitch(initial).input.props.onChange({ target: { checked: true } });
  await planButton(render(), 'Done plan').props.onClick();
  const done = render();
  const implementButton = (tree) => find(tree, (node) => node.type === 'button' && (node.props.children === 'Implement' || node.props.children === 'Resume implementation'));
  assert.equal(implementButton(done), undefined);
  assert.equal(find(done, (node) => node.props?.className === 'plans-detail-toolbar'), undefined);

  await planButton(done, 'Open plan').props.onClick();
  assert.ok(implementButton(render()));
});
