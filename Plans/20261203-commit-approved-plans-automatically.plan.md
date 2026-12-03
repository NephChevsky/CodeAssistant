# Plan: Commit approved plans automatically

Repository: `D:\dev\CodeAssistant`

## TL;DR

When the user approves a plan, FeaturePlanner writes the .plan.md/.plan.json as today and then commits exactly those two files, with the message `Add plan: <title>`, on the branch checked out in the git repository that contains the plans folder. The commit is skipped with a warning when HEAD is detached or the folder is not in a git repository. A failed commit never fails planning: the files stay on disk and the git error is reported. PlanFile gets CommitHash/CommitError, which flow through PlanningRun's PlanCompleted event to the Plan view. It reuses the internal GitClient (with an internal PlannerOptions.GitEnvironment for test isolation). README is updated.

## Findings

- FeaturePlanner.PlanAsync (CodeAssistant.Lib/Planning/FeaturePlanner.cs, lines 103-113) writes each approved plan with File.WriteAllTextAsync after the Refinement loop breaks on review.Approved, then returns FeaturePlanResult(files, sessionId). Nothing is committed.
- PlannerOptions.GetPlansOutputDirectory returns <GitRepository.FindRoot(plan.RepositoryRoot)>/Plans unless PlansOutputDirectory is set; that folder may be outside any git repository.
- GitClient (internal, CodeAssistant.Lib/Implementation/GitClient.cs) already provides GetCurrentBranchAsync (null on detached HEAD; works on an unborn branch) and CommitAsync(dir, paths, message), which commits only the given paths with `git commit -- paths`, supplies a fallback identity, returns the short hash or null when nothing is staged, and throws GitException(Message, Output) on failure. It accepts an optional environment dictionary used by tests.
- ImplementationOptions has `internal IReadOnlyDictionary<string,string>? GitEnvironment` for tests; PlannerOptions has none. Tests already access Lib internals.
- Implementation runs already support plans committed in the original repository: ImplementationGitFixture commits the plan by default, and MergeAsync looks for its own `Add plan {planId}` marker only in BaseCommit..Branch. The message `Add plan: <title>` avoids any clash.
- Only the WebApp uses the planner (the TUI has no planner). PlanningRun sends PlanCompleted with SavedPlan(MarkdownPath, JsonPath); PlanView.tsx renders 'Saved N plans: <md> and <json>'.
- FeaturePlannerTests.TempDirectory.CreateGitRepository runs `git init -b main` (unborn HEAD, untracked readme.txt) with GIT_CONFIG_NOSYSTEM/GIT_CONFIG_GLOBAL isolation; CreatePlanner uses `new PlannerOptions()`.
- Client tests use node:test with tests/harness.mjs (loadComponent/createHarness); session-cost.test.mjs calls the PlanCompleted handler with [].

## Acceptance criteria

### AC-01

Given a target repository with a branch checked out (including an unborn branch), when the user approves the plan, then the .plan.md and .plan.json are committed on that branch as `Add plan: <title>` and the PlanFile carries the short commit hash.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Unit | FeaturePlannerTests.Plan_CommitsOnlyPlanFilesOnCurrentBranch | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~FeaturePlannerTests.Plan_CommitsOnlyPlanFilesOnCurrentBranch" | HEAD on main has subject 'Add plan: Widget feature', CommitHash equals the HEAD short hash, and CommitError is null. |

### AC-02

Given other staged and untracked changes in the repository, when the plan is committed, then only the two plan files are in the commit and the other changes keep their status.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Unit | Same test asserts the commit file list and the remaining git status. | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~FeaturePlannerTests.Plan_CommitsOnlyPlanFilesOnCurrentBranch" | `git show --name-only HEAD` lists only the two plan files; staged.txt is still staged and readme.txt still untracked. |

### AC-03

Given a repository on a detached HEAD, when the plan is approved, then the files are saved, no commit is made, planning completes, and CommitError explains the detached HEAD.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Unit | FeaturePlannerTests.Plan_DetachedHead_SavesWithoutCommitting | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~FeaturePlannerTests.Plan_DetachedHead" | Plan files exist, HEAD is unchanged, CommitHash is null, and CommitError contains 'detached'. |

### AC-04

Given that git cannot commit (index.lock present) or the plans folder is not in a git repository, when the plan is approved, then PlanAsync still succeeds, the files are saved, and CommitError carries the reason.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-04.1 | Unit | FeaturePlannerTests.Plan_CommitFailure_SavesAndReportsError | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~FeaturePlannerTests.Plan_CommitFailure" | No exception, files exist, and CommitError contains 'index.lock'. |
| AT-04.2 | Unit | FeaturePlannerTests.Plan_OutsideGitRepository_SavesAndReportsError | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~FeaturePlannerTests.Plan_OutsideGitRepository" | Files are written to the configured folder and CommitError contains 'not inside a git repository'. |

### AC-05

Given a multi-repository planning session, when the plans are approved, then each repository gets its own plan commit.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-05.1 | Unit | Extended Plan_MultiRepository_SavesSharedFullCostInEachPlan checks each plan's CommitHash against its repository's HEAD. | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~FeaturePlannerTests.Plan_MultiRepository" | Both PlanFiles have a CommitHash equal to `git rev-parse --short HEAD` in their own repository. |

### AC-06

Given planning completes in the WebApp, when PlanCompleted is received, then the Plan view lists each plan with 'committed <hash>' or the commit warning.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-06.1 | Unit | PlanningRunTests: PlanCompleted forwards CommitHash and CommitError in SavedPlan. | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~PlanningRunTests" | The PlanCompleted args contain SavedPlan('abc1234', null) and SavedPlan(null, 'Not committed: x'). |
| AT-06.2 | Unit | plan-completed.test.mjs renders PlanView after PlanCompleted. | cd CodeAssistant.WebApp/ClientApp; node --test tests/plan-completed.test.mjs | The status text contains 'committed abc1234' and the error text of the uncommitted plan. |
| AT-06.3 | Manual | Run the WebApp, plan a small feature in a repository on a branch, and click 'Approve, save and commit'. | dotnet run --project CodeAssistant.WebApp; then in the repository run `git log -1 --stat` | The view shows 'committed <hash>'; the last commit is 'Add plan: <title>' and contains only the two plan files. |

### AC-07

Given the README, when a user reads the Web app section, then it explains the automatic plan commit, its scope, and the skip/failure behaviour.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-07.1 | Manual | Review the README Web app section. | Open README.md, section 'Web app'. | It describes the commit message, that only the plan files are committed, no push, the detached-HEAD/non-git skip and the failure warning. |

## Relevant files

- `CodeAssistant.Lib/Planning/FeaturePlanner.cs` (modify) — Commit plan files after saving them on approval.
- `CodeAssistant.Lib/Planning/PlannerOptions.cs` (modify) — Internal GitEnvironment for tests; doc update.
- `CodeAssistant.Lib/Models/PlanningModels.cs` (modify) — PlanFile CommitHash/CommitError.
- `CodeAssistant.Lib/Implementation/GitClient.cs` (reference) — GetCurrentBranchAsync / CommitAsync reused.
- `CodeAssistant.Lib/Planning/GitRepository.cs` (reference) — FindRoot locates the repository of the plans folder.
- `CodeAssistant.Lib/Implementation/ImplementationOptions.cs` (reference) — Pattern for the internal GitEnvironment property.
- `CodeAssistant.Lib/Implementation/ImplementationWorkspace.cs` (reference) — Confirms implementation runs and merges support committed plans.
- `CodeAssistant.WebApp/Models/HubModels.cs` (modify) — SavedPlan commit fields.
- `CodeAssistant.WebApp/Services/PlanningRun.cs` (modify) — Forward commit outcome in PlanCompleted; log warnings.
- `CodeAssistant.WebApp/ClientApp/src/types.ts` (modify) — SavedPlan type.
- `CodeAssistant.WebApp/ClientApp/src/views/PlanView.tsx` (modify) — Show the commit hash or warning; approve label.
- `CodeAssistant.WebApp/ClientApp/tests/plan-completed.test.mjs` (create) — Client test for the completion message.
- `CodeAssistant.WebApp/ClientApp/tests/session-cost.test.mjs` (reference) — Pattern for PlanView harness tests.
- `CodeAssistant.WebApp.Tests/FeaturePlannerTests.cs` (modify) — Commit behaviour tests.
- `CodeAssistant.WebApp.Tests/PlanningRunTests.cs` (modify) — PlanCompleted payload test.
- `README.md` (modify) — Document the automatic commit.

## Decisions

- If the commit fails, planning still succeeds: the plan files stay on disk and the git error is reported as a warning (PlanFile.CommitError).
- Commit only when a branch is checked out (an unborn branch counts). On detached HEAD, skip the commit with a warning.
- Committing is always on, with no setting.
- Only the two plan files are committed; other staged, modified or untracked changes are left untouched (GitClient.CommitAsync path-limited commit).
- Commit message: `Add plan: <plan title>`.
- The commit goes into the repository returned by GitRepository.FindRoot(<directory of the .plan.md>). When there is none, the commit is skipped with a warning.
- Multi-repository sessions make one commit per repository/plan.
- Handled failures are GitException, IOException, UnauthorizedAccessException, Win32Exception (git missing) and InvalidOperationException; OperationCanceledException propagates.
- PlannerOptions gets `internal IReadOnlyDictionary<string,string>? GitEnvironment` (null in production, not bound from configuration) so tests isolate git config.

## Out of scope

- Pushing the commit to a remote.
- A setting to disable committing.
- Committing on a dedicated branch or creating branches.
- TUI changes (the TUI does not use the planner).
- Changing implementation-run commit/merge behaviour.

## Further considerations

1. A user's global git config (commit.gpgsign, hooks) applies to plan commits in production; a signing prompt or rejecting hook shows up as a commit warning.
2. If an implementation run merges into the same repository at the same moment, git's index.lock may make the plan commit fail; it is reported as a warning and the user can commit manually.
3. Could later add a 'Commit' retry button in the Plans tab for plans left uncommitted.
