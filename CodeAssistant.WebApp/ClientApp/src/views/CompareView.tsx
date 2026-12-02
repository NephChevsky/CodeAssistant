import { useEffect, useRef, useState } from 'react';
import { useSearchParams } from 'react-router-dom';
import { connection, errorMessage } from '../hub';
import type { BranchComparison, BranchList, DiffViewMode, RepositoryInfo } from '../types';
import { DiffViewer } from '../components/DiffViewer';

const modeKey = 'compareViewMode';

function loadMode(): DiffViewMode {
  try {
    return localStorage.getItem(modeKey) === 'split' ? 'split' : 'unified';
  } catch {
    return 'unified';
  }
}

export function CompareView({ connected, active }: { connected: boolean; active: boolean }) {
  const [params, setParams] = useSearchParams();
  const [repositories, setRepositories] = useState<RepositoryInfo[]>([]);
  const [branches, setBranches] = useState<string[]>([]);
  const [repo, setRepo] = useState(() => params.get('repo') ?? '');
  const [base, setBase] = useState(() => params.get('base') ?? '');
  const [head, setHead] = useState(() => params.get('head') ?? '');
  const [comparison, setComparison] = useState<BranchComparison | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [mode, setMode] = useState<DiffViewMode>(loadMode);
  const compareRequest = useRef(0);
  const branchRequest = useRef(0);
  const repositoriesLoaded = useRef(false);
  // Set while the URL selection still has to be compared automatically.
  const autoCompare = useRef(!!(params.get('repo') && params.get('base') && params.get('head')));
  const lastRun = useRef<{ repo: string; base: string; head: string } | null>(null);

  useEffect(() => {
    if (!connected || !active || repositoriesLoaded.current) return;
    repositoriesLoaded.current = true;
    connection.invoke<RepositoryInfo[]>('GetRepositories').then(setRepositories, (err) => {
      repositoriesLoaded.current = false;
      setError(errorMessage(err));
    });
  }, [connected, active]);

  useEffect(() => {
    if (!connected || !active || !repo) return;
    void loadBranches(repo);
  }, [connected, active, repo]);

  async function loadBranches(repository: string) {
    const request = ++branchRequest.current;
    try {
      const list = await connection.invoke<BranchList>('ListBranches', repository);
      if (request !== branchRequest.current) return;
      setBranches(list.branches);
      const keep = (name: string) => (list.branches.includes(name) ? name : '');
      const nextBase = keep(base) || (list.currentBranch && keep(list.currentBranch)) || list.branches[0] || '';
      const nextHead = keep(head) || list.branches.find((b) => b !== nextBase) || '';
      setBase(nextBase);
      setHead(nextHead);
      if (autoCompare.current) {
        autoCompare.current = false;
        if (nextBase && nextHead && nextBase !== nextHead) void runCompare(repository, nextBase, nextHead, false);
      }
    } catch (err) {
      if (request === branchRequest.current) {
        setBranches([]);
        setError(errorMessage(err));
      }
    }
  }

  async function runCompare(repository: string, baseName: string, headName: string, updateUrl = true) {
    const request = ++compareRequest.current;
    lastRun.current = { repo: repository, base: baseName, head: headName };
    if (updateUrl) setParams({ repo: repository, base: baseName, head: headName }, { replace: true });
    setLoading(true);
    setError(null);
    try {
      const result = await connection.invoke<BranchComparison>('CompareBranches', repository, baseName, headName);
      if (request !== compareRequest.current) return;
      setComparison(result);
    } catch (err) {
      if (request !== compareRequest.current) return;
      setComparison(null);
      setError(errorMessage(err));
    } finally {
      if (request === compareRequest.current) setLoading(false);
    }
  }

  function refresh() {
    const last = lastRun.current;
    if (last) void runCompare(last.repo, last.base, last.head, false);
    if (repo) void loadBranches(repo);
  }

  function changeRepo(value: string) {
    setRepo(value);
    setBase('');
    setHead('');
    setBranches([]);
    setComparison(null);
    setError(null);
  }

  function changeMode(value: DiffViewMode) {
    setMode(value);
    try {
      localStorage.setItem(modeKey, value);
    } catch {
      // The choice just isn't remembered.
    }
  }

  const blocked = loading || !connected;
  const canCompare = !blocked && !!repo && !!base && !!head && base !== head;
  const canRefresh = !blocked && !!lastRun.current;

  return (
    <div className="compare">
      <div className="compare-toolbar">
        <select aria-label="Repository" value={repo} onChange={(e) => changeRepo(e.target.value)}>
          <option value="">Select repository…</option>
          {repositories.map((r) => (
            <option key={r.name} value={r.name}>
              {r.name}
            </option>
          ))}
        </select>
        <select aria-label="Base branch" value={base} onChange={(e) => setBase(e.target.value)}>
          {branches.map((b) => (
            <option key={b} value={b}>
              {b}
            </option>
          ))}
        </select>
        <span>←</span>
        <select aria-label="Compare branch" value={head} onChange={(e) => setHead(e.target.value)}>
          {branches.map((b) => (
            <option key={b} value={b}>
              {b}
            </option>
          ))}
        </select>
        <button disabled={!canCompare} onClick={() => void runCompare(repo, base, head)}>
          Compare
        </button>
        <button disabled={!canRefresh} onClick={refresh}>
          Refresh
        </button>
        <button disabled={mode === 'unified'} onClick={() => changeMode('unified')}>
          Unified
        </button>
        <button disabled={mode === 'split'} onClick={() => changeMode('split')}>
          Split
        </button>
      </div>
      {comparison && (
        <p className="compare-summary">
          {comparison.commits} commits · {comparison.filesChanged} files changed · +{comparison.insertions} −
          {comparison.deletions} — {comparison.baseBranch} ← {comparison.headBranch} (merge base{' '}
          {comparison.mergeBase.slice(0, 7)})
        </p>
      )}
      {comparison?.truncated && (
        <div className="notice">The diff is too large and was truncated; only the first files are shown.</div>
      )}
      {error ? (
        <p className="error">{error}</p>
      ) : comparison ? (
        comparison.patch.trim() === '' ? (
          <p className="hint">There isn't anything to compare.</p>
        ) : (
          <DiffViewer patch={comparison.patch} mode={mode} />
        )
      ) : null}
    </div>
  );
}
