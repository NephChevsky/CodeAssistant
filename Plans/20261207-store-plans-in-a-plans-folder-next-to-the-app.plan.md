# Plan: Store plans in a Plans folder next to the app

Repository: `D:\dev\CodeAssistant`

## TL;DR

Approved plans are saved to `{AppContext.BaseDirectory}/Plans/{RepoName}/` instead of the target repository, and are never committed. The Plans tab and the run registry read plans from that folder. Implementation runs read and write task statuses and costs directly in the central `.plan.json`. As a result, plan files are no longer copied into worktrees, committed on run branches, protected, or checked and backed up during the merge. Old plans in repositories are ignored. `Plans/` is added to .gitignore, and the existing tracked plans stay in git.

## Findings

- FeaturePlanner writes plans to `PlannerOptions.GetPlansOutputDirectory` (`{gitRoot}/Plans`) and commits them through `CommitPlanAsync`. `PlanFile.CommitHash`/`CommitError` reach PlanView.tsx through PlanningRun/SavedPlan.
- PlannerOptions is already a DI singleton. `WorktreesRoot` and `ReportsDirectory` already default to `AppContext.BaseDirectory`.
- PlanLibrary and ImplementationRegistry read `{repo}/Plans` and the worktree copy `worktrees/{PlanId}/{Repo}/Plans/{PlanId}.plan.json`.
- ImplementationWorkspace copies the plan into the worktree, commits it (`Add plan`, an empty commit is allowed) and uses `PlanJsonRelativePath`/`ProtectedPaths` in task commits, integration, change filters and agent tool protection. `MergeAsync` holds extensive plan-file guards and backup/restore logic.
- `CommitPlanAsync` is called from OrchestratorTools (failed/skipped) and from ImplementationRunner (`Finalize plan statuses`). `SetStatusAsync`/`SaveCostsAsync` already persist the plan atomically.
- Without the `Add plan` empty commit, a run with no code changes leaves its branch at the base. MergeAsync currently reports 'did not create a merge commit' as a failure in that case.
- Many backend tests and the client tests `plan-completed.test.mjs`/`plans.test.mjs` assume plans in the repo or plan commits.

## Acceptance criteria

### AC-01

Given a plan approved for repository R, when planning completes, then the files are written to `{app folder}/Plans/R/yyyyMMdd-slug.*`, no commit is created in R, and no Plans folder is created in R.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Integration | FeaturePlannerTests against a temp git repo with a temp PlansRoot. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~FeaturePlannerTests" | The files are under `{PlansRoot}/{RepoName}/`, HEAD is unchanged, and `{repo}/Plans` is absent. |

### AC-02

Given a multi-repository session, when plans are approved, then each plan is saved in the subfolder named after its repository's git root.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Integration | FeaturePlannerTests: a multi-repo session, one repository planned from a subfolder. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~FeaturePlannerTests" | Each plan is under its git root's folder name. |

### AC-03

Given planning completes, when the Plan view shows the result, then it lists the saved paths without commit info, and the approve button reads 'Approve and save'.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Unit | PlanningRunTests: the PlanCompleted payload. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~PlanningRunTests" | SavedPlan contains only the paths. |
| AT-03.2 | Unit | Client tests plan-completed and plans. | cd CodeAssistant.WebApp/ClientApp && npm test | The paths are listed without commit text, and the label is 'Approve and save'. |

### AC-04

Given central plans and old plans inside a repository's Plans folder, when the Plans tab is opened, then only the central plans are listed, grouped by repository.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-04.1 | Unit | PlanLibraryTests with a temp DevFolder and plansRoot. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~PlanLibraryTests" | Only the central plans are returned. |

### AC-05

Given an implementation run, when the worktree is created and tasks are integrated, then no plan files are in the worktree, no plan commits exist, and task commits contain only code.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-05.1 | Integration | ImplementationWorkspace tests: open, then integrate. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ImplementationWorkspace" | There is no Plans folder in the worktree, no commit after opening, and the task commit lists only the task files. |

### AC-06

Given a running or resumed run, when statuses or costs change, then they are written to the central `.plan.json` and shown in the Plans tab, and on resume InProgress tasks become Todo.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-06.1 | Integration | Workspace, orchestrator and runner tests against the central plan. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ImplementationWorkspace\|FullyQualifiedName~OrchestratorTools\|FullyQualifiedName~ImplementationRunner" | The central JSON reflects the statuses and costs, and resume resets InProgress. |
| AT-06.2 | Unit | PlanLibraryTests: a plan with a worktree directory. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~PlanLibraryTests" | InWorktree is true and the counts come from the central JSON. |

### AC-07

Given an approved run, when it merges, then only code is merged, the original repo's Plans folder is untouched, and a run with no code commits succeeds and cleans up.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-07.1 | Integration | ImplementationWorkspaceMerge tests: a normal merge and a no-change merge. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ImplementationWorkspaceMerge" | Both succeed, the repo Plans folder is unchanged, and the worktree and branch are removed. |

### AC-08

Given a worktree on disk without an active run, when runs are listed, then it appears as stopped with the title and progress from the central plan.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-08.1 | Unit | ImplementationRegistryTests: a disk-only worktree. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ImplementationRegistryTests" | The summary uses the central plan, and a missing plan skips the entry. |

### AC-09

Given this repository, when new files appear in `Plans/`, then git ignores them, and the README describes the central Plans folder without plan commits.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-09.1 | Manual | Inspect .gitignore and README. | Run `git check-ignore Plans/new.plan.md` at the repo root and read the README. | The path is ignored, and the README describes `Plans/{Repository}` beside the executable. |

### AC-10

Given all changes, when the full suites and the client build run, then they pass.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-10.1 | Integration | Full backend and client verification. | dotnet test CodeAssistant.slnx; cd CodeAssistant.WebApp/ClientApp && npm test && npm run build | Everything passes. |

## Relevant files

- `CodeAssistant.Lib/Planning/PlannerOptions.cs` (modify) — Add PlansRoot and the per-repo directory.
- `CodeAssistant.Lib/Planning/FeaturePlanner.cs` (modify) — Save centrally without a commit.
- `CodeAssistant.Lib/Models/PlanningModels.cs` (modify) — Remove the PlanFile commit fields.
- `CodeAssistant.Lib/Implementation/ImplementationWorkspace.cs` (modify) — Use the central plan JSON and remove the plan git handling.
- `CodeAssistant.Lib/Implementation/ImplementationModels.cs` (modify) — Update the PlanMarkdownPath doc.
- `CodeAssistant.Lib/Implementation/ImplementationRunner.cs` (modify) — Remove the final plan commit.
- `CodeAssistant.Lib/Implementation/SubAgentRunner.cs` (modify) — Pass no protected paths and use PlanId.
- `CodeAssistant.Lib/Tools/OrchestratorTools.cs` (modify) — Remove the plan commits.
- `CodeAssistant.Lib/Tools/WritableRepositoryTools.cs` (reference) — Generic protection, unchanged.
- `CodeAssistant.Lib/Implementation/GitClient.cs` (reference) — Git helpers.
- `CodeAssistant.Lib/CodeAssistantServiceCollectionExtensions.cs` (reference) — PlannerOptions DI.
- `CodeAssistant.WebApp/Services/PlanLibrary.cs` (modify) — Read the central plans.
- `CodeAssistant.WebApp/Services/ImplementationRegistry.cs` (modify) — Start and list runs from the central plans.
- `CodeAssistant.WebApp/Services/PlanningRun.cs` (modify) — Remove the commit fields.
- `CodeAssistant.WebApp/Models/HubModels.cs` (modify) — SavedPlan.
- `CodeAssistant.WebApp/Hubs/AssistantHub.cs` (modify) — Doc comments.
- `CodeAssistant.WebApp/ClientApp/src/types.ts` (modify) — SavedPlan type.
- `CodeAssistant.WebApp/ClientApp/src/views/PlanView.tsx` (modify) — Label and completion message.
- `CodeAssistant.WebApp/ClientApp/src/views/PlansView.tsx` (modify) — Doc comment.
- `CodeAssistant.WebApp/Program.cs` (reference) — Configuration pattern.
- `README.md` (modify) — Docs.
- `.gitignore` (modify) — Ignore Plans/.
- `CodeAssistant.WebApp.Tests/FeaturePlannerTests.cs` (modify) — Tests.
- `CodeAssistant.WebApp.Tests/PlanningRunTests.cs` (modify) — Tests.
- `CodeAssistant.WebApp.Tests/PlanLibraryTests.cs` (modify) — Tests.
- `CodeAssistant.WebApp.Tests/ImplementationRegistryTests.cs` (modify) — Tests.
- `CodeAssistant.WebApp.Tests/AssistantHubRunTests.cs` (modify) — Tests.
- `CodeAssistant.WebApp.Tests/ImplementationGitFixture.cs` (modify) — Fixture.
- `CodeAssistant.WebApp.Tests/ImplementationWorkspaceTests.cs` (modify) — Tests.
- `CodeAssistant.WebApp.Tests/ImplementationWorkspaceTaskWorktreeTests.cs` (modify) — Tests.
- `CodeAssistant.WebApp.Tests/ImplementationWorkspaceMergeGuardTests.cs` (modify) — Tests.
- `CodeAssistant.WebApp.Tests/ImplementationWorkspaceMergeConflictTests.cs` (modify) — Tests.
- `CodeAssistant.WebApp.Tests/ImplementationWorkspaceMergeSuccessTests.cs` (modify) — Tests.
- `CodeAssistant.WebApp.Tests/OrchestratorToolsTests.cs` (modify) — Tests.
- `CodeAssistant.WebApp.Tests/OrchestratorToolsCompletionTests.cs` (modify) — Tests.
- `CodeAssistant.WebApp.Tests/ImplementationRunnerTests.cs` (modify) — Tests.
- `CodeAssistant.WebApp.Tests/ImplementationRunnerAgentTests.cs` (modify) — Tests.
- `CodeAssistant.WebApp/ClientApp/tests/plan-completed.test.mjs` (modify) — Client test.
- `CodeAssistant.WebApp/ClientApp/tests/plans.test.mjs` (modify) — Client test.

## Decisions

- Plans are stored in `{AppContext.BaseDirectory}/Plans/{RepoName}/`. RepoName is the folder name of the plan repository's git root.
- The location is not configurable from settings. `PlannerOptions.PlansRoot` is a code-level property that only tests override.
- Approved plans are never committed. The commit fields are removed and the approve button reads 'Approve and save'.
- Plans stored inside repositories are ignored, with no migration.
- Implementation reads and writes statuses and costs in the central `.plan.json`. Nothing about the plan goes into git.
- The plan protection and the merge plan guards and backup are removed.
- A merge whose run branch has no new commits is a successful no-op and still cleans up.
- Costs are always saved to the central plan at the end of a run.
- WritableRepositoryTools keeps its generic protected-paths parameter. SubAgentRunner passes an empty list.
- `Plans/` is added to .gitignore, and the tracked plans stay in git.
- Pre-existing worktrees get no special handling.

## Out of scope

- Migrating or listing plans stored inside repositories.
- Removing this repository's tracked Plans files from git.
- A configuration setting for the Plans folder.
- Special handling for worktrees created before this change.
- TUI changes.

## Further considerations

1. In development, plans live under bin/Debug/net10.0/Plans. A full clean or a move of the install folder loses them, so consider backing up that folder.
2. Repositories planned from outside DevFolder are saved but not shown in the Plans tab.
3. Removing the now-unused protected-paths parameter from WritableRepositoryTools could be a follow-up.
