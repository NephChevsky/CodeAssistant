import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createHarness, find, loadComponent, text } from './harness.mjs';

test('plan completed lists saved paths without commit information', async () => {
  globalThis.localStorage = { getItem: () => '', setItem() {} };
  try {
    const harness = createHarness();
    const { PlanView } = await loadComponent('src/views/PlanView.tsx', harness.requireModule);
    let tree = harness.render(PlanView);
    find(tree, (node) => node.type === 'input' && node.props.placeholder?.startsWith('Absolute path')).props.onChange({ target: { value: 'D:\\dev\\Example' } });
    find(tree, (node) => node.type === 'textarea' && node.props.placeholder === 'Describe the feature to plan').props.onChange({ target: { value: 'Example feature' } });
    tree = harness.render(PlanView);
    await find(tree, (node) => node.type === 'button' && node.props.children === 'Start planning').props.onClick();
    harness.handlers.get('PlanCompleted')([
      { markdownPath: 'a.plan.md', jsonPath: 'a.plan.json' },
      { markdownPath: 'b.plan.md', jsonPath: 'b.plan.json' },
    ]);
    tree = harness.render(PlanView);
    const status = find(tree, (node) => /message-status-/.test(node.props?.className ?? ''));
    assert.equal(status.props.className, 'message message-status-success');
    assert.equal(text(status), 'Saved 2 plans:\na.plan.md and a.plan.json\nb.plan.md and b.plan.json');
  } finally {
    delete globalThis.localStorage;
  }
});
