# Plan: Block complete_run on dirty run worktree

Repository: `D:\dev\CodeAssistant`

## TL;DR

Make OrchestratorTools.CompleteRunAsync refuse to complete while the run worktree has uncommitted, non-ignored changes. Plan files are excluded because the app rewrites them without committing. A new helper runs `git status --porcelain=v1 -z --untracked-files=all` and excludes the plan paths reliably, even when names contain spaces or accents. The workspace exposes it with ProtectedPaths excluded. CompleteRunAsync calls it inside the existing _transition lock, after the existing task-state check and before setting _completion. On dirty changes it returns `Rejected: the run worktree has uncommitted changes: <list>. Resolve, commit or discard them before completing.` with the list truncated. If git fails, it returns a Rejected message containing the git error. The existing ImplementationRunner diff-stat note and the orchestrator prompts are unchanged.

## Findings

- OrchestratorTools.CompleteRunAsync (CodeAssistant.Lib/Tools/OrchestratorTools.cs:282-299) only checks task statuses and Running/PendingReport under _lock inside _transition, then sets _completion; it never inspects the run worktree.
- OrchestratorTools already has a private static Truncate(text, limit) helper and uses _options.MaxCommandOutputChars for integration-conflict output.
- GitClient.OutstandingChangesAsync runs `git status --porcelain=v1 --untracked-files=all` without -z. It excludes ignored files, but it quotes paths that contain spaces or non-ASCII characters. PlanId comes from the plan file name, so plan paths can contain spaces.
- GitClient.CommitAllAsync already parses `status --porcelain=v1 -z` with an exclusion set: it normalises '\\' to '/', compares case-insensitively on Windows, and for R/C entries skips the original-path entry that follows. This pattern can be mirrored.
- ImplementationWorkspace.ProtectedPaths = [Plans/{id}.plan.md, PlanJsonRelativePath]; workspace git calls are serialized by _gate, and calling them while holding OrchestratorTools._transition is an existing pattern (SetStatusAsync, IntegrateTaskAsync).
- The plan JSON is routinely left dirty in the run worktree. SetStatusAsync, SaveCostsAsync and WritePlanAsync (which also refreshes costs) write it without committing, and so does OpenAsync on resume (InProgress→Todo reset). Only IntegrateTaskAsync, CommitPlanAsync and the runner's 'Finalize plan statuses' commit it. Filtering is therefore required, and is preferable to committing on every complete_run attempt.
- The orchestrator only has ReadOnlyRepositoryTools plus its own tools (no run_command or write tools), so it cannot dirty the run worktree. The reporter's run_command, the user during final review, and a resume can dirty it before a feedback-round complete_run.
- ImplementationRunner.cs:105-108 appends OutstandingChangesAsync output to the diff stat after completion; ImplementationRunnerTests.Run_ReviewsAndKeepsUncommittedWorkAfterMerge dirties the worktree only on AwaitingFinalReview (after complete_run), so it remains valid.
- OrchestratorToolsTests uses ImplementationGitFixture (temp repo with task.txt/other.txt, plan 'feature', core.excludesFile pointing to a missing file). Ignored-file tests must commit a .gitignore in repo.Root before opening the workspace, as Merge_RemovesCleanWorktreeContainingOnlyIgnoredBuildOutput does.

## Acceptance criteria

### AC-01

Given all tasks are Done or Skipped and no agent is running, when the run worktree has an untracked or modified non-ignored file outside the plan files, then complete_run returns `Rejected: the run worktree has uncommitted changes: <list>. Resolve, commit or discard them before completing.`, listing the file unquoted, and the run is not completed.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Unit | CompleteRunRejectsUntrackedNonIgnoredFileInRunWorktree: an untracked `notes for review.txt` in the run worktree after approval. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~OrchestratorToolsTests.CompleteRunRejectsUntrackedNonIgnoredFileInRunWorktree" | The result starts with the required Rejected prefix, contains `notes for review.txt` and the resolve sentence, and TakeCompletion() is null. |

### AC-02

Given a completable run, when the only dirty paths in the run worktree are git-ignored files and/or the protected plan files (plan JSON and .plan.md), then complete_run returns `Run completed.`

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Unit | CompleteRunIgnoresIgnoredFilesAndPlanFiles: committed .gitignore `bin/`, a bin/output.txt file, and modified plan JSON and .plan.md. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~OrchestratorToolsTests.CompleteRunIgnoresIgnoredFilesAndPlanFiles" | `Run completed.` is returned and TakeCompletion().Outcome is Completed. |

### AC-03

Given complete_run was rejected for uncommitted changes, when the offending changes are removed, then a subsequent complete_run succeeds.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Unit | Second part of CompleteRunRejectsUntrackedNonIgnoredFileInRunWorktree: delete the file and call complete_run again. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~OrchestratorToolsTests.CompleteRunRejectsUntrackedNonIgnoredFileInRunWorktree" | The second call returns `Run completed.` |

### AC-04

Given the run worktree cannot be inspected by git, when complete_run is called, then it returns a message starting with `Rejected: could not inspect the run worktree:` and the run is not completed.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-04.1 | Unit | CompleteRunRejectsWhenRunWorktreeCannotBeInspected: the run worktree's .git file is temporarily renamed. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~OrchestratorToolsTests.CompleteRunRejectsWhenRunWorktreeCannotBeInspected" | The result starts with `Rejected: could not inspect the run worktree:` and TakeCompletion() is null. |

### AC-05

Given existing behaviour, when the OrchestratorTools and ImplementationRunner suites run, then unfinished-task rejections keep their existing message. The final-review diff stat still includes the 'Uncommitted changes in the worktree (not included in the merge):' note, and all existing tests pass.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-05.1 | Integration | Run the existing OrchestratorTools, ImplementationRunner and ImplementationWorkspace tests, including Run_ReviewsAndKeepsUncommittedWorkAfterMerge and CompleteRunRejectsTodoAndDoneCanReopenOnlyInFeedbackRound. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~OrchestratorToolsTests\|FullyQualifiedName~ImplementationRunnerTests\|FullyQualifiedName~ImplementationWorkspaceTests" | All tests pass. |

## Relevant files

- `CodeAssistant.Lib/Implementation/GitClient.cs` (modify) — Add the -z, exclusion-aware OutstandingChangesAsync(dir, excluded) helper.
- `CodeAssistant.Lib/Implementation/ImplementationWorkspace.cs` (modify) — Add UnprotectedOutstandingChangesAsync that excludes ProtectedPaths under _gate.
- `CodeAssistant.Lib/Tools/OrchestratorTools.cs` (modify) — Enforce the worktree check in CompleteRunAsync with the Truncate helper and MaxCommandOutputChars.
- `CodeAssistant.WebApp.Tests/OrchestratorToolsTests.cs` (modify) — New focused complete_run tests.
- `README.md` (modify) — Document that complete_run is refused while the run worktree is dirty.
- `CodeAssistant.Lib/Implementation/ImplementationRunner.cs` (reference) — The existing diff-stat note for outstanding changes stays unchanged.
- `CodeAssistant.WebApp.Tests/ImplementationWorkspaceTests.cs` (reference) — ImplementationGitFixture and the .gitignore commit pattern used by the tests.
- `CodeAssistant.WebApp.Tests/ImplementationRunnerTests.cs` (reference) — Regression coverage for the final-review uncommitted-changes note.
- `CodeAssistant.Lib/Prompts/Implementation.Orchestrator.System.md` (reference) — Confirmed no prompt change is needed; the orchestrator has only read-only tools.

## Decisions

- Filter plan files rather than commit them first: the app rewrites the plan JSON (statuses, costs, resume reset) without committing, and committing on each complete_run attempt would add noise commits.
- Use a new -z based, exclusion-aware status helper (robust for quoted names and renames) instead of parsing the existing non -z text output.
- No orchestrator prompt change: the rejection reason is returned directly to the orchestrator as the complete_run tool result.
- Rejection text: `Rejected: the run worktree has uncommitted changes: <list>. Resolve, commit or discard them before completing.`, where <list> joins the readable `XY path` entries with ", " and is truncated with Truncate(list, _options.MaxCommandOutputChars).
- On GitException (or IOException/InvalidOperationException) during the check, return `Rejected: could not inspect the run worktree: <git output or message>` and do not set _completion.
- Check order: existing task/agent state check first (so unfinished runs keep the existing message), then the awaited worktree check, then set _completion under _lock, all inside _transition.
- The existing GitClient.OutstandingChangesAsync, ImplementationWorkspace.OutstandingChangesAsync and the ImplementationRunner diff-stat note stay unchanged.

## Out of scope

- RunCommandAsync claim snapshotting and FileClaims (obsolete with per-task worktrees).
- Any change to the task approval flow (SpawnReviewerAsync/IntegrateTaskAsync), including an approval-time 'unclaimed changes' check.
- Changes to the ImplementationRunner diff-stat note or the final merge cleanup logic.
- Orchestrator prompt changes or new orchestrator tools to commit or discard changes.
- Refactoring CommitAllAsync to share the new status parser.

## Further considerations

1. The orchestrator cannot commit or discard by itself. If the user or the reporter dirties the run worktree before a feedback-round complete_run, the orchestrator only sees the rejection and may need ask_user or stop_run. A prompt hint could be added later if this happens in practice.
2. AT-04.1 relies on git failing once the worktree's .git file is renamed. If the temp directory is inside another git repository, git could resolve that repository instead. Setting GIT_CEILING_DIRECTORIES in the fixture would harden the test if needed.
3. Committed but unmerged state (e.g. a leftover MERGE_HEAD in the run worktree) is not detected by status-based checks; it is not expected because the squash merge resets on failure.
