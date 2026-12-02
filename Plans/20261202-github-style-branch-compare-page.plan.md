# Plan: GitHub-style branch compare page

Repository: `D:\dev\CodeAssistant`

## TL;DR

Add a general Compare page at /compare, reachable from a new Compare tab in the header. The user picks a DevFolder repository and two local branches, and the page shows a GitHub-style three-dot diff (merge-base(base, head)..head, committed changes only). The diff is rendered with diff2html, with a unified / side-by-side toggle, a summary (commits, files, +/-), and a Refresh button. Server side, a new public Lib service `BranchComparer` builds on `GitClient`: it lists local branches, validates branch names against refs/heads, and computes the diff with a size cap that truncates at a file boundary. It is exposed through the AssistantHub methods `ListBranches` and `CompareBranches`. When an implementation run starts, the hub records the original repository's checked-out branch as the run's source branch. A new `GetRunBranches` hub method returns the repository, source branch, run branch (`codeassistant/{PlanId}`) and whether that branch still exists. The Runs view shows a "View diff" button while the run branch exists. The button opens /compare?repo=&base=&head= in a new window, prefilled and loaded automatically.

## Findings

- The WebApp talks to the client only through SignalR (`AssistantHub`, `/hubs/assistant`). There are no REST endpoints, and the Vite dev server proxies only `/hubs`.
- `App.tsx` keeps every view mounted and hides them by pathname. Routes are `/chat`, `/plan`, `/plans` and `/runs`; anything else redirects to `/chat`. Header tabs are `NavLink`s.
- `GitClient` (CodeAssistant.Lib/Implementation) is internal and already has `MergeBaseAsync`, `GetCurrentBranchAsync`, `BranchExistsAsync` and `BranchDiffAsync`. It runs `git --literal-pathspecs` and uses `--end-of-options`. Lib grants InternalsVisibleTo only to the test projects, not to WebApp, so WebApp needs a public Lib API.
- The run branch is `ImplementationOptions.BranchPrefix` (`codeassistant/`) + PlanId. The source branch is not recorded: `ImplementationWorkspace.OpenAsync` branches from the original repo's HEAD. After a successful merge, the worktree and branch are deleted when the worktree is clean.
- Task work is committed only when a task is approved, so a committed-only diff grows task by task.
- `ImplementationRegistry.Start(repo, planFileName)` is synchronous and holds a lock. `AssistantHub.StartImplementation` is async and resolves the `RepositoryInfo` (name + path) from `PlanLibrary.GetRepositories()` (git repos directly under DevFolder).
- The `RunSummary` / `RunSnapshot` records are built in `ImplementationRun.SummaryLocked` and `ImplementationRegistry.List`. `AssistantHubRunTests` constructs `AssistantHub` positionally, so a new constructor parameter requires updating it.
- Server tests use xUnit in CodeAssistant.WebApp.Tests. `ImplementationGitFixture` (internal, in ImplementationWorkspaceTests.cs) creates isolated real git repos at `<parent>/Repo` on branch `main`, in the non-parallel collection "Isolated git environment".
- Client tests run with `cd CodeAssistant.WebApp/ClientApp && node --test tests/`. `tests/harness.mjs` stubs React hooks (useState/useRef/useEffect only), `react-router-dom` (useNavigate only), the hub connection and some components. Pure components are rendered with the real React `renderToStaticMarkup`. There are no RunsView tests yet.
- The client has few dependencies (signalr, react, react-dom, react-markdown, react-router-dom, remark-gfm). Styles use CSS variables in `src/index.css` (dark theme).

## Acceptance criteria

### AC-01

Given a DevFolder repository with branches main and feature, where feature has commits and main has later unrelated commits, when the user opens the Compare tab, selects the repository, base main and compare feature, and clicks Compare, then the page shows a GitHub-style diff of only feature's changes since the merge base, rendered by diff2html with a file list, plus a summary with the commit count, files changed, insertions and deletions.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Unit | BranchComparerTests three-dot test: the patch includes feature's changes and excludes main-only changes, with correct stats and merge base. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~BranchComparerTests | All BranchComparerTests pass; other.txt is absent from the patch and Commits == 1, FilesChanged == 2. |
| AT-01.2 | Unit | compare.test.mjs: CompareView invokes CompareBranches with the selection and passes the patch to DiffViewer with the summary; DiffViewer renders file names and the file list. | cd CodeAssistant.WebApp/ClientApp && node --test tests/ | All client tests pass. |
| AT-01.3 | Manual | Run `dotnet run --project CodeAssistant.WebApp`, open the Compare tab, pick a repository and two branches, and click Compare. | Manual in the browser at http://localhost:5173/compare | A dark-themed, GitHub-like diff with a file list and a summary line is shown. |

### AC-02

Given a displayed comparison, when the user switches between Unified and Split, then the diff renders line-by-line or side-by-side, and the choice is remembered on the next visit.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Unit | compare.test.mjs: DiffViewer renders line-by-line markup in unified mode and side-by-side markup (d2h-file-side-diff) in split mode; diff content is HTML-escaped. | cd CodeAssistant.WebApp/ClientApp && node --test tests/ | Assertions on the d2h classes and the escaped content pass. |
| AT-02.2 | Manual | Toggle Split, reload the page, and check that the mode persists. | Manual in the browser on /compare | Side-by-side view is shown after the reload. |

### AC-03

Given the URL /compare?repo=R&base=B&head=H, when the page opens (including in a new window), then the selectors are prefilled and the comparison loads automatically. When the user clicks Refresh, the comparison is fetched again.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Unit | compare.test.mjs: CompareView with search params auto-invokes CompareBranches('Repo','main','feature'), and Refresh invokes it again. | cd CodeAssistant.WebApp/ClientApp && node --test tests/ | The invocations contain CompareBranches twice after Refresh. |

### AC-04

Given an unknown repository, an unknown or option-like branch name (e.g. `--output=x`), or branches without common history, when a comparison or branch listing is requested, then the hub returns a clear error (Unknown repository / Unknown branch / Invalid branch name / no common history), no git side effects occur, and the page shows the error.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-04.1 | Unit | BranchComparerTests: invalid/unknown/option-like names throw ArgumentException and create no files; an orphan branch throws InvalidOperationException. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~BranchComparerTests | Tests pass. |
| AT-04.2 | Unit | AssistantHubCompareTests: ListBranches('unknown') and CompareBranches with an unknown branch throw HubException with the expected messages. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~AssistantHubCompareTests | Tests pass. |
| AT-04.3 | Unit | compare.test.mjs: a rejected CompareBranches shows the error text in CompareView. | cd CodeAssistant.WebApp/ClientApp && node --test tests/ | The error paragraph contains 'Unknown branch'. |

### AC-05

Given a diff larger than MaxComparePatchChars, when it is compared, then the returned patch is truncated at a file boundary, the stats still reflect the full diff, and the page shows a truncation notice. Given identical branches, the page says there is nothing to compare.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-05.1 | Unit | BranchComparerTests truncation and identical-branch tests. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~BranchComparerTests | Truncated == true, exactly one file header in the patch, FilesChanged == 2; identical branches give an empty patch. |
| AT-05.2 | Unit | compare.test.mjs: CompareView renders the truncation notice when truncated is true and the empty-state hint for an empty patch. | cd CodeAssistant.WebApp/ClientApp && node --test tests/ | Tests pass. |

### AC-06

Given the original repository is on branch main, when an implementation run is started or resumed, then the run records main as its source branch and GetRunBranches returns the repository, source branch main, branch codeassistant/{PlanId}, and whether that branch exists. Given a detached HEAD at start, the source branch is null.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-06.1 | Unit | AssistantHubCompareTests: StartImplementation records SourceBranch 'main'; GetRunBranches reflects the branch existence before creation, after creation and after deletion; detached HEAD yields null. ImplementationRegistryTests asserts that Start passes sourceBranch and computes Branch. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~AssistantHubCompareTests\|FullyQualifiedName~ImplementationRegistryTests\|FullyQualifiedName~AssistantHubRunTests" | All tests pass, including the existing AssistantHubRunTests with the fake .git repository (source capture is best effort). |

### AC-07

Given an attached run whose branch exists and whose source branch is known, when the user views it in the Runs tab, then a "View diff" button is shown in the run header. Clicking it opens /compare?repo=<repo>&base=<source>&head=codeassistant/<PlanId> in a new window. Given the branch does not exist (not yet created or deleted after the merge) or no source branch, the button is hidden.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-07.1 | Unit | compare.test.mjs: compareUrl encodes the run branch; the RunsView harness test shows/hides View diff based on GetRunBranches and records the openCompareWindow arguments on click. | cd CodeAssistant.WebApp/ClientApp && node --test tests/ | Tests pass. |
| AT-07.2 | Manual | Start an implementation from the Plans tab, wait until a task is approved, and click View diff in the Runs header. After an approved merge with cleanup, check the button again. | Manual in the browser with dotnet run --project CodeAssistant.WebApp | A new window shows the run's committed changes versus the source branch. After the merge cleanup, the button disappears. |

### AC-08

Given the README, when a user reads the Web app and Implementation runs sections, then the Compare tab, three-dot semantics, truncation limit, View diff button, source-branch rule and committed-only limitation are documented.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-08.1 | Manual | Review README.md. | Open README.md and read the Web app and Implementation runs sections. | All listed points are described. |

## Relevant files

- `CodeAssistant.Lib/Implementation/GitClient.cs` (modify) — New read-only git helpers (list branches, three-dot diff, shortstat, commit count).
- `CodeAssistant.Lib/Implementation/BranchComparer.cs` (create) — Public service that validates branches and computes the capped three-dot comparison.
- `CodeAssistant.Lib/Implementation/ImplementationOptions.cs` (modify) — MaxComparePatchChars option.
- `CodeAssistant.Lib/CodeAssistantServiceCollectionExtensions.cs` (modify) — Register BranchComparer.
- `CodeAssistant.WebApp/Models/HubModels.cs` (modify) — BranchListResult and RunBranches records.
- `CodeAssistant.WebApp/Services/ImplementationRun.cs` (modify) — SourceBranch and Branch properties.
- `CodeAssistant.WebApp/Services/ImplementationRegistry.cs` (modify) — Pass the source branch and computed branch to runs.
- `CodeAssistant.WebApp/Hubs/AssistantHub.cs` (modify) — Capture the source branch at start; ListBranches, CompareBranches and GetRunBranches.
- `CodeAssistant.WebApp.Tests/AssistantHubRunTests.cs` (modify) — Update the AssistantHub constructor call.
- `CodeAssistant.WebApp.Tests/ImplementationRegistryTests.cs` (modify) — Assert the source branch and branch on runs.
- `CodeAssistant.WebApp.Tests/BranchComparerTests.cs` (create) — Real-git tests of the comparison service.
- `CodeAssistant.WebApp.Tests/AssistantHubCompareTests.cs` (create) — Hub tests for compare and run branches.
- `CodeAssistant.WebApp.Tests/ImplementationWorkspaceTests.cs` (reference) — ImplementationGitFixture and the isolated git collection used by the new tests.
- `CodeAssistant.Lib/Implementation/ImplementationWorkspace.cs` (reference) — How branches, base commit and worktree are created.
- `CodeAssistant.WebApp/Services/PlanLibrary.cs` (reference) — GetRepositories limits the repositories that can be compared.
- `CodeAssistant.WebApp/ClientApp/package.json` (modify) — Add the diff2html dependency.
- `CodeAssistant.WebApp/ClientApp/package-lock.json` (modify) — Lockfile update from npm install.
- `CodeAssistant.WebApp/ClientApp/src/types.ts` (modify) — BranchList, BranchComparison, RunBranches and DiffViewMode types.
- `CodeAssistant.WebApp/ClientApp/src/compare.ts` (create) — compareUrl and openCompareWindow helpers.
- `CodeAssistant.WebApp/ClientApp/src/components/DiffViewer.tsx` (create) — diff2html rendering component.
- `CodeAssistant.WebApp/ClientApp/src/main.tsx` (modify) — Import the diff2html CSS.
- `CodeAssistant.WebApp/ClientApp/src/views/CompareView.tsx` (create) — Compare page.
- `CodeAssistant.WebApp/ClientApp/src/App.tsx` (modify) — Compare tab, route and mounted view.
- `CodeAssistant.WebApp/ClientApp/src/index.css` (modify) — Compare layout and diff2html dark-theme overrides.
- `CodeAssistant.WebApp/ClientApp/src/views/RunsView.tsx` (modify) — View diff button driven by GetRunBranches.
- `CodeAssistant.WebApp/ClientApp/tests/harness.mjs` (modify) — useMemo, useSearchParams, useLocation and new module stubs.
- `CodeAssistant.WebApp/ClientApp/tests/compare.test.mjs` (create) — Client tests for the compare features.
- `README.md` (modify) — Document the Compare page and the View diff button.

## Decisions

- General compare page at /compare with a Compare header tab. The run button opens the same page in a new window, prefilled through the query string `?repo=&base=&head=` (alignment decision).
- The run's source branch is the original repository's checked-out branch, captured by AssistantHub.StartImplementation just before the run starts (including resumes). It is kept on the in-memory ImplementationRun, not persisted (alignment decision + assumption).
- GitHub-style three-dot comparison: diff from merge-base(refs/heads/base, refs/heads/head) to refs/heads/head. The summary also counts commits ahead with `rev-list --count` (alignment decision).
- Only committed branch changes are compared; uncommitted worktree changes are never shown (alignment decision).
- Rendering uses diff2html (`html()` with drawFileList, matching 'lines', and ColorSchemeType.DARK), with a unified (line-by-line) / split (side-by-side) toggle. The HTML is injected with dangerouslySetInnerHTML, which is acceptable because diff2html escapes diff content (alignment decision).
- The Compare page has a Refresh button and no auto-refresh. The run's "View diff" button shows only while the run branch exists and a source branch was captured. RunsView re-queries `GetRunBranches` on attach and whenever the run state changes (alignment decision).
- Data flows through new hub methods `ListBranches`, `CompareBranches` and `GetRunBranches`, following the hub-only convention. No REST endpoint and no Vite proxy change (assumption).
- Only local branches (refs/heads) of repositories returned by PlanLibrary.GetRepositories() can be compared. Branch names are checked to be existing refs/heads entries and are always passed as `refs/heads/<name>` after `--end-of-options` (assumption).
- The patch is capped by a new `ImplementationOptions.MaxComparePatchChars` (default 5,000,000). It is truncated at the last `diff --git` file boundary under the cap, or at the last newline if none, and flagged `Truncated`. Stats come from the full diff (`--shortstat`) (assumption).
- Detached HEAD at run start means there is no source branch, so the View diff button is hidden. The run's base commit is not available in the WebApp, so there is no fallback (assumption, refines the alignment fallback).
- The base branch defaults to the repository's current branch, and the head branch to the first other branch. The chosen view mode (unified/split) is remembered in localStorage (assumption).

## Out of scope

- Uncommitted worktree changes in the diff.
- Remote branches, tags or arbitrary commit comparisons.
- Auto-refresh or live diff streaming.
- Persisting the run source branch in the plan JSON or across app restarts.
- View diff for disk-only resumable runs without a runId (they cannot be selected in the Runs view today).
- Inline comments, review threads or any GitHub PR features beyond diff display.
- Syntax highlighting beyond what diff2html provides by default.

## Further considerations

1. Persisting the source branch in the plan JSON (costs.implementation entry) would let the button survive app restarts and work for disk-only runs.
2. For very large diffs, lazy per-file loading (name list first, file patches on demand) would be better than the global truncation cap.
3. A 'View diff' link could also be added to the final-review card and to the Plans tab for plans with a worktree.
4. diff2html can add syntax highlighting through highlight.js (diff2html-ui), at the cost of a heavier bundle.
