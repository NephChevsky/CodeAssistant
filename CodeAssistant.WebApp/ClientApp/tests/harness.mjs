import { createRequire } from 'node:module';
import { readFileSync } from 'node:fs';
import { readFile } from 'node:fs/promises';
import ts from 'typescript';

export const require = createRequire(import.meta.url);

export async function loadComponent(path, requireModule = require) {
  const source = await readFile(path, 'utf8');
  const { outputText } = ts.transpileModule(source, { compilerOptions: { module: ts.ModuleKind.CommonJS, jsx: ts.JsxEmit.ReactJSX, target: ts.ScriptTarget.ES2022 } });
  const module = { exports: {} };
  new Function('module', 'exports', 'require', outputText)(module, module.exports, requireModule);
  return module.exports;
}

function loadComponentSync(path, requireModule) {
  const source = readFileSync(new URL(path, import.meta.url), 'utf8');
  const { outputText } = ts.transpileModule(source, { compilerOptions: { module: ts.ModuleKind.CommonJS, jsx: ts.JsxEmit.ReactJSX, target: ts.ScriptTarget.ES2022 } });
  const module = { exports: {} };
  new Function('module', 'exports', 'require', outputText)(module, module.exports, requireModule);
  return module.exports;
}

/** Minimal hooks and a stubbed hub connection: render() returns the element tree of a component without rendering its children. */
export function createHarness({ invoke = async (method) => (method === 'GetRepositories' ? [] : undefined), search = '', state = null } = {}) {
  let searchParams = new URLSearchParams(search);
  const opened = [];
  const slots = [];
  let index = 0;
  const effects = new Map();
  const react = {
    useState(initial) {
      const slot = index++;
      if (!(slot in slots)) slots[slot] = typeof initial === 'function' ? initial() : initial;
      return [slots[slot], (value) => { slots[slot] = typeof value === 'function' ? value(slots[slot]) : value; }];
    },
    useRef(initial) {
      const slot = index++;
      if (!(slot in slots)) slots[slot] = { current: initial };
      return slots[slot];
    },
    useMemo: (factory) => factory(),
    useEffect(effect, deps) {
      const slot = index++;
      const old = effects.get(slot);
      if (!old || !deps || deps.some((value, i) => value !== old.deps[i])) {
        old?.cleanup?.();
        effects.set(slot, { deps, cleanup: effect() });
      }
    },
  };
  const handlers = new Map();
  const invocations = [];
  let stream;
  const connection = {
    invoke: async (method, ...args) => { invocations.push([method, ...args]); return invoke(method, ...args); },
    stream: () => ({ subscribe: (callbacks) => { stream = callbacks; return { dispose() {} }; } }),
    on: (name, handler) => handlers.set(name, handler),
    off: (name) => handlers.delete(name),
  };
  const jsx = (type, props) => ({ type, props });
  const markdownModule = { Markdown: function Markdown() {} };
  const navigations = [];
  const modules = {
    react,
    'react/jsx-runtime': { jsx, jsxs: jsx, Fragment: Symbol('Fragment') },
    'react-router-dom': {
      useNavigate: () => (path, options) => navigations.push([path, options]),
      useSearchParams: () => [searchParams, (next) => { searchParams = new URLSearchParams(next); }],
      useLocation: () => ({ state, key: 'k' }),
    },
    '../components/DiffViewer': { DiffViewer: function DiffViewer() {} },
    '../components/ThinkingBlock': { ThinkingBlock: function ThinkingBlock() {} },
    '../compare': { openCompareWindow: (...args) => opened.push(args) },
    '../hub': { connection, errorMessage: String },
    '../components/Markdown': markdownModule,
    './Markdown': markdownModule,
    '../components/ModelPicker': { ModelPicker: function ModelPicker() {}, defaultModelSettings: {}, defaultPlanModelSettings: {} },
    '../components/SessionCost': { SessionCost: function SessionCost() {} },
    '../components/PlanTasks': { PlanTasks: function PlanTasks() {} },
  };
  const componentPaths = {
    '../components/Modal': '../src/components/Modal.tsx',
    '../components/PlanCosts': '../src/components/PlanCosts.tsx',
    '../components/QuestionCard': '../src/components/QuestionCard.tsx',
    '../components/ReviewCard': '../src/components/ReviewCard.tsx',
    '../components/RunProgress': '../src/components/RunProgress.tsx',
  };
  const loadedComponents = new Map();
  const requireModule = (name) => {
    if (name in modules) return modules[name];
    const path = componentPaths[name];
    if (path) {
      if (!loadedComponents.has(name)) loadedComponents.set(name, loadComponentSync(path, requireModule));
      return loadedComponents.get(name);
    }
    return require(name);
  };
  return {
    render(component, props = { connected: true }) { index = 0; return component(props); },
    requireModule,
    getStream: () => stream,
    handlers,
    invocations,
    navigations,
    opened,
  };
}

export function find(node, predicate) {
  if (!node || typeof node !== 'object') return undefined;
  if (Array.isArray(node)) {
    for (const child of node) { const result = find(child, predicate); if (result) return result; }
    return undefined;
  }
  if (predicate(node)) return node;
  return find(node.props?.children, predicate);
}

export function findAll(node, predicate, found = []) {
  if (!node || typeof node !== 'object') return found;
  if (Array.isArray(node)) {
    node.forEach((child) => findAll(child, predicate, found));
    return found;
  }
  if (predicate(node)) found.push(node);
  findAll(node.props?.children, predicate, found);
  return found;
}

export const byComponent = (name) => (node) => typeof node.type === 'function' && node.type.name === name;

export function text(node) {
  if (node === null || node === undefined || typeof node === 'boolean') return '';
  if (typeof node === 'string' || typeof node === 'number') return String(node);
  if (Array.isArray(node)) return node.map(text).join('');
  return text(node.props?.children);
}

export const flush = () => new Promise((resolve) => setImmediate(resolve));
