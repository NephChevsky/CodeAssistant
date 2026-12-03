import { test } from 'node:test';
import assert from 'node:assert/strict';
import { byComponent, createHarness, find, findAll, flush, loadComponent, require, text } from './harness.mjs';

const React = require('react');
const { renderToStaticMarkup } = require('react-dom/server');

const patch = [
  'diff --git a/src/alpha.txt b/src/alpha.txt',
  'index 1111111..2222222 100644',
  '--- a/src/alpha.txt',
  '+++ b/src/alpha.txt',
  '@@ -1,2 +1,3 @@',
  ' keep',
  '-old line',
  '+new line',
  '+<script>alert(1)</script>',
  'diff --git a/src/beta.txt b/src/beta.txt',
  'index 3333333..4444444 100644',
  '--- a/src/beta.txt',
  '+++ b/src/beta.txt',
  '@@ -1 +1 @@',
  '-before',
  '+after',
  '',
].join('\n');

const comparison = (extra = {}) => ({
  repository: 'Repo', baseBranch: 'main', headBranch: 'feature', mergeBase: 'abcdef1234567890',
  commits: 3, filesChanged: 2, insertions: 4, deletions: 5, patch, truncated: false, ...extra,
});

test('compareUrl encodes the selection', async () => {
  const { compareUrl } = await loadComponent('src/compare.ts');
  assert.equal(compareUrl('Repo', 'main', 'codeassistant/x'), '/compare?repo=Repo&base=main&head=codeassistant%2Fx');
});

test('DiffViewer renders unified and split markup with escaped content', async () => {
  const { DiffViewer } = await loadComponent('src/components/DiffViewer.tsx');
  const render = (mode) => renderToStaticMarkup(React.createElement(DiffViewer, { patch, mode }));

  const unified = render('unified');
  for (const expected of ['src/alpha.txt', 'src/beta.txt', 'd2h-file-list', '&lt;script&gt;']) assert.ok(unified.includes(expected), `missing ${expected}`);
  assert.ok(!unified.includes('d2h-file-side-diff'));
  assert.ok(!unified.includes('<script>'));

  const split = render('split');
  assert.ok(split.includes('d2h-file-side-diff'));
  assert.ok(split.includes('&lt;script&gt;'));
});

const tsPatch = patch + [
  'diff --git a/src/gamma.ts b/src/gamma.ts',
  'index 5555555..6666666 100644',
  '--- a/src/gamma.ts',
  '+++ b/src/gamma.ts',
  '@@ -1 +1 @@',
  '-let old = "x";',
  '+const value = 1;',
  '',
].join('\n');

async function inDom(patchText, mode, fn) {
  const { JSDOM } = await import('jsdom');
  const { DiffViewer, highlightDiff } = await loadComponent('src/components/DiffViewer.tsx');
  const markup = renderToStaticMarkup(React.createElement(DiffViewer, { patch: patchText, mode }));
  const dom = new JSDOM(`<!doctype html><body>${markup}</body>`);
  const names = ['window', 'document', 'Node', 'HTMLElement'];
  const saved = names.map((name) => Object.getOwnPropertyDescriptor(globalThis, name));
  names.forEach((name) => Object.defineProperty(globalThis, name, {
    value: name === 'window' ? dom.window : dom.window[name === 'document' ? 'document' : name], configurable: true, writable: true,
  }));
  try {
    return fn(dom.window.document, dom.window.document.querySelector('.diff-viewer'), highlightDiff, markup);
  } finally {
    names.forEach((name, i) => (saved[i] ? Object.defineProperty(globalThis, name, saved[i]) : delete globalThis[name]));
    dom.window.close();
  }
}

test('highlightDiff highlights .ts lines in unified mode', async () => {
  await inDom(tsPatch, 'unified', (doc, el, highlightDiff) => {
    highlightDiff(el);
    const keywords = [...el.querySelectorAll('.hljs-keyword')].map((n) => n.textContent);
    assert.ok(keywords.includes('const'), 'const highlighted');
    assert.ok(keywords.includes('let'), 'let highlighted');
  });
});

test('highlightDiff highlights split mode markup', async () => {
  await inDom(tsPatch, 'split', (doc, el, highlightDiff) => {
    highlightDiff(el);
    assert.ok(el.querySelector('.d2h-file-side-diff'), 'side-by-side markup');
    const keywords = [...el.querySelectorAll('.d2h-file-side-diff .hljs-keyword')].map((n) => n.textContent);
    assert.ok(keywords.includes('const'));
    assert.ok(keywords.includes('let'));
  });
});

test('highlightDiff keeps escaping and line markers', async () => {
  for (const mode of ['unified', 'split']) {
    await inDom(tsPatch, mode, (doc, el, highlightDiff) => {
      highlightDiff(el);
      assert.equal(el.querySelector('script'), null);
      assert.ok(el.innerHTML.includes('&lt;script&gt;'));
      assert.ok(el.querySelector('.d2h-ins'));
      assert.ok(el.querySelector('.d2h-del'));
    });
  }
});

test('highlightDiff is idempotent', async () => {
  await inDom(tsPatch, 'unified', (doc, el, highlightDiff) => {
    highlightDiff(el);
    const first = el.innerHTML;
    highlightDiff(el);
    assert.equal(el.innerHTML, first);
  });
});

test('DiffViewer shows the notice only above MAX_HIGHLIGHT_LINES', async () => {
  const { DiffViewer, MAX_HIGHLIGHT_LINES, countLines } = await loadComponent('src/components/DiffViewer.tsx');
  const render = (p) => renderToStaticMarkup(React.createElement(DiffViewer, { patch: p, mode: 'unified' }));
  const lines = (n) => Array.from({ length: n }, (_, i) => `line ${i}`).join('\n');

  assert.ok(render(lines(MAX_HIGHLIGHT_LINES + 1)).includes('Syntax highlighting is turned off'));
  assert.ok(!render(lines(MAX_HIGHLIGHT_LINES)).includes('Syntax highlighting is turned off'));
  assert.ok(!render(patch).includes('Syntax highlighting is turned off'));
  assert.equal(countLines(lines(MAX_HIGHLIGHT_LINES)), MAX_HIGHLIGHT_LINES);
  assert.equal(countLines(lines(MAX_HIGHLIGHT_LINES + 1)), MAX_HIGHLIGHT_LINES + 1);
});

async function settle(harness, component, props) {
  let tree;
  for (let i = 0; i < 5; i++) {
    tree = harness.render(component, props);
    await flush();
  }
  return harness.render(component, props);
}

const buttonByText = (tree, label) => find(tree, (node) => node.type === 'button' && text(node) === label);

async function compareHarness(compare) {
  const harness = createHarness({
    search: 'repo=Repo&base=main&head=feature',
    invoke: async (method) => {
      if (method === 'GetRepositories') return [{ name: 'Repo' }];
      if (method === 'ListBranches') return { branches: ['main', 'feature'], currentBranch: 'main' };
      if (method === 'CompareBranches') return compare();
      return undefined;
    },
  });
  const { CompareView } = await loadComponent('src/views/CompareView.tsx', harness.requireModule);
  return { harness, CompareView, props: { connected: true, active: true } };
}

test('CompareView loads the URL selection, shows summary and passes the patch on', async () => {
  const { harness, CompareView, props } = await compareHarness(() => comparison());
  const tree = await settle(harness, CompareView, props);

  assert.ok(harness.invocations.some((call) => call.join('|') === 'CompareBranches|Repo|main|feature'));
  assert.equal(find(tree, byComponent('DiffViewer')).props.patch, patch);
  const summary = text(find(tree, (node) => node.props?.className === 'compare-summary'));
  for (const expected of ['3 commits', '2 files changed', '+4', '−5']) assert.ok(summary.includes(expected), `missing ${expected}`);
  assert.equal(find(tree, (node) => node.props?.className === 'notice'), undefined);
});

test('CompareView refresh invokes CompareBranches again', async () => {
  const { harness, CompareView, props } = await compareHarness(() => comparison());
  let tree = await settle(harness, CompareView, props);
  const count = () => harness.invocations.filter(([method]) => method === 'CompareBranches').length;
  assert.equal(count(), 1);

  buttonByText(tree, 'Refresh').props.onClick();
  await flush();
  assert.equal(count(), 2);
});

test('CompareView shows the truncation notice', async () => {
  const { harness, CompareView, props } = await compareHarness(() => comparison({ truncated: true }));
  const tree = await settle(harness, CompareView, props);
  assert.ok(text(find(tree, (node) => node.props?.className === 'notice')).includes('truncated'));
});

test('CompareView shows the error of a failed comparison', async () => {
  const { harness, CompareView, props } = await compareHarness(() => { throw new Error('Unknown branch'); });
  const tree = await settle(harness, CompareView, props);
  assert.ok(text(find(tree, (node) => node.props?.className === 'error')).includes('Unknown branch'));
  assert.equal(find(tree, byComponent('DiffViewer')), undefined);
});

test('CompareView shows a hint for an empty patch', async () => {
  const { harness, CompareView, props } = await compareHarness(() => comparison({ patch: '', filesChanged: 0 }));
  const tree = await settle(harness, CompareView, props);
  assert.equal(text(find(tree, (node) => node.props?.className === 'hint')), "There isn't anything to compare.");
  assert.equal(find(tree, byComponent('DiffViewer')), undefined);
});

async function runsHarness(branches) {
  const summary = { runId: 'r1', repository: 'Repo', planFileName: 'p.plan.md', planId: 'feature', title: 'Run', state: 'running', active: true, cost: 0, doneCount: 0, taskCount: 0 };
  const harness = createHarness({
    state: { runId: 'r1' },
    invoke: async (method) => {
      if (method === 'ListRuns') return [summary];
      if (method === 'AttachRun') return { summary, events: [] };
      if (method === 'GetPlan') return { plan: null };
      if (method === 'GetRunBranches') return branches;
      return undefined;
    },
  });
  const { RunsView } = await loadComponent('src/views/RunsView.tsx', harness.requireModule);
  const tree = await settle(harness, RunsView, { connected: true, active: true, epoch: 0 });
  return { harness, tree };
}

const runBranches = (extra) => ({ repository: 'Repo', sourceBranch: 'main', branch: 'codeassistant/feature', branchExists: true, ...extra });

test('RunsView hides View diff without an existing branch or source branch', async () => {
  for (const extra of [{ branchExists: false }, { sourceBranch: null }]) {
    const { tree } = await runsHarness(runBranches(extra));
    assert.ok(findAll(tree, byComponent('SessionCost')).length === 1);
    assert.equal(buttonByText(tree, 'View diff'), undefined);
  }
});

test('RunsView opens the compare window for an existing run branch', async () => {
  const { harness, tree } = await runsHarness(runBranches({}));
  buttonByText(tree, 'View diff').props.onClick();
  assert.deepEqual(harness.opened, [['Repo', 'main', 'codeassistant/feature']]);
});
