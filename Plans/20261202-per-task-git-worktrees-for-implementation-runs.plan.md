# Plan: Per-task git worktrees for implementation runs

Repository: `D:\dev\CodeAssistant`

## TL;DR

Today every implementation run uses one shared worktree (`WorktreesRoot/{PlanId}/{Repo}`, branch `codeassistant/{PlanId}`), and parallel tasks are kept apart by FileClaims. After this change, each task gets its own worktree at `WorktreesRoot/{PlanId}/.tasks/{Repo}/{TaskId}`, on branch `{BranchPrefix}{PlanId}--{TaskId}`, created from the run branch HEAD. Implementers and reviewers work only in it. On approval the app commits the task worktree, squash-merges it into the run worktree as a single `<task-id>: <title>` commit together with the plan JSON, and removes the task worktree and branch. If integration conflicts, the run branch is merged into the task worktree, leaving conflict markers. This counts as a rejected attempt, and the implementer is re-spawned with the conflict details. Skip discards the task worktree. Resume reuses the worktrees of unfinished tasks. FileClaims is removed, and each task's changed files now come from git. The Runs tab shows each agent's worktree path. The orchestrator, reporter, final review, View diff and final merge still use the run worktree.

## Findings

- ImplementationWorkspace.OpenAsync creates or resumes a single worktree at `WorktreesRoot/{PlanId}/{Repo}` on branch `BranchPrefix + PlanId`. It commits the plan files (`Add plan {id}`) and resets InProgress tasks to Todo on resume.
- SubAgentRunner builds every implementer and reviewer sandbox from `_workspace.WorktreePath`. The reviewer's diff is `GitClient.DiffAsync` (`git diff HEAD`) over the claimed files.
- FileClaims serves two purposes. It rejects cross-task writes (WritableRepositoryTools.PrepareWrite), and it is the source of each task's file list (ImplementerTools.CompleteTask, OrchestratorTools commit/restore, reminder-exhaustion reports).
- OrchestratorTools.SpawnReviewerAsync commits on approval with `CommitTaskAsync(task, claims)`, which commits `<task-id>: <title>` together with the plan JSON. SkipTaskAsync restores the claimed files with `RestoreAsync`.
- GitClient always passes `--literal-pathspecs`, so `:(exclude)` pathspec magic is unavailable. Protected Plans/ paths must be filtered from `git status -z` output instead.
- GitClient.CommitAsync commits with an explicit pathspec (`commit -- paths`). Git rejects that during an in-progress merge, so finishing a conflict-resolution merge needs a commit without pathspec.
- Git refuses a branch `codeassistant/{PlanId}/{TaskId}` while `codeassistant/{PlanId}` exists (ref directory/file conflict). Task branches therefore need a sibling name such as `codeassistant/{PlanId}--{TaskId}`.
- ImplementationRegistry.List enumerates `WorktreesRoot/*/*` as plan/repository worktrees. PlanLibrary looks up the exact path `WorktreesRoot/{planId}/{repo}`. MergeAsync deletes the plan directory only when it is empty.
- During a run, the plan JSON is modified and left uncommitted in the run worktree (SetStatusAsync/WritePlanAsync). Squash merges must not touch Plans/, which stays protected in task worktrees.
- CommandPolicy blocks agents from running git worktree, commit, merge and similar commands. All git operations stay app-side in GitClient and ImplementationWorkspace.
- AgentInfo is sent as the `agentStarted` event and rendered by RunsView.tsx line 283. types.ts defines the event payload.
- Test infrastructure: ImplementationGitFixture (isolated git environment collection) in ImplementationWorkspaceTests.cs, the FakeRunner in OrchestratorToolsTests.cs, ScriptedLLMService in ImplementationRunnerTests.cs, and node-based ClientApp tests in ClientApp/tests (harness.mjs).

## Acceptance criteria

### AC-01

Given a run of plan `feature` in repository `Repo`, when the orchestrator spawns the implementer for T1, then a worktree exists at `WorktreesRoot/feature/.tasks/Repo/T1` on branch `codeassistant/feature--T1`, created from the run branch HEAD. The implementer's and reviewer's file tools and run_command operate there, and the run worktree is not modified until approval. A re-spawn after a rejection reuses the same worktree and its changes.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Unit | Workspace test: GetOrCreateTaskWorktreeAsync creates the path and branch from run HEAD, and a second call returns the same worktree. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationWorkspaceTests | Path and branch match, the base equals run HEAD, and the second call does not recreate the worktree. |
| AT-01.2 | Integration | Runner test with ScriptedLLMService: the implementer's write_file lands in the task worktree, not the run worktree. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationRunnerTests | Before approval the file exists only in `.tasks/Repo/T1`; the run worktree status is clean except for the plan JSON. |

### AC-02

Given an implemented task whose review is approved, when the approval is processed, then the run branch gets exactly one new commit `<task-id>: <title>` containing the task's changes and the plan JSON with status Done, and the task worktree and branch are removed.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Unit | Workspace test for IntegrateTaskAsync. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationWorkspaceTests | `git log -1` on the run branch shows `T1: One` with the file and Plans/feature.plan.json; the task worktree directory and branch no longer exist. |
| AT-02.2 | Unit | OrchestratorTools approve test. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~OrchestratorToolsTests | The result contains 'approved, committed', the plan JSON at HEAD shows done, and the task worktree is gone. |

### AC-03

Given tasks T1 and T2 linked by parallelWith, when both are spawned and edit the same file, then neither write is rejected, and each worktree holds only its own task's changes.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Unit | Parallel spawn test with both fake implementers writing task.txt in their own worktrees. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~OrchestratorToolsTests | Both reports are completed with FilesChanged containing task.txt; each worktree's task.txt has its own content; no 'being changed by task' error. |

### AC-04

Given T1 already integrated and T2 approved with an overlapping edit, when T2 is integrated, then the run branch is unchanged and the squash is aborted. The run branch is merged into T2's worktree, leaving conflict markers, and the attempt count increases. The orchestrator is told to re-spawn with conflict findings that are passed as previousReview. After MaxAttemptsPerTask the task becomes Failed. Once resolved and approved, T2 integrates normally.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-04.1 | Unit | Workspace conflict test: integrate T1, then T2 with the same line changed; resolve the markers, then integrate again. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationWorkspaceTests | The first T2 integration returns a failure listing task.txt; the T2 worktree contains '<<<<<<<'; the run HEAD is unchanged and clean except the plan JSON; after resolution the integration succeeds with one `T2: Two` commit. |
| AT-04.2 | Unit | Orchestrator conflict test. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~OrchestratorToolsTests | The reviewer result mentions an integration conflict and 'attempt 1/3'; the task status is InProgress; the next spawn receives the conflict text as previousReview. |

### AC-05

Given a Failed task, when the orchestrator skips it, then its task worktree and branch are removed, the Skipped status is committed on the run branch, and the run worktree files are unchanged.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-05.1 | Unit | Skip test in OrchestratorToolsTests. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~OrchestratorToolsTests | The result starts with 'Skipped'; the task worktree directory and branch do not exist; HEAD plan JSON contains skipped; run worktree status is clean. |

### AC-06

Given a stopped run where T1 (Todo/InProgress) has a task worktree with uncommitted changes and T2 is Done with a leftover worktree, when the run is resumed, then T1's worktree is reused with its changes intact and mentioned in the resume note, and T2's worktree and branch are removed.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-06.1 | Unit | Workspace resume test. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationWorkspaceTests | After OpenAsync, T1's worktree still has the uncommitted file and is returned by GetOrCreateTaskWorktreeAsync; T2's worktree and branch are gone. |

### AC-07

Given a completed run, when the final merge succeeds with clean worktrees, then the run worktree, every task worktree and branch, the `.tasks` folder and the plan directory are removed. While a run exists, the Runs tab never lists `.tasks` as a run, and the Plans tab still detects the run worktree.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-07.1 | Unit | Workspace merge cleanup test with a leftover clean task worktree. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationWorkspaceTests | After MergeAsync, `WorktreesRoot/feature` does not exist and `git branch --list 'codeassistant/*'` is empty. |
| AT-07.2 | Unit | Registry test with a `.tasks` directory under a plan directory. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationRegistryTests | List() returns only the run-worktree entry, with no entry for `.tasks`. |

### AC-08

Given a running implementation, when an implementer or reviewer starts, then its agentStarted event carries its task worktree path and the Runs tab shows that path on the agent line. The orchestrator line is unchanged.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-08.1 | Integration | Runner test records AgentInfo from OnAgentStarted. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationRunnerTests | The implementer and reviewer AgentInfo.WorktreePath equals the T1 task worktree path; the orchestrator's is null. |
| AT-08.2 | Unit | ClientApp test rendering RunsView with an agentStarted event containing a worktreePath. | cd CodeAssistant.WebApp/ClientApp && node --test tests/runs.test.mjs | The rendered agent line contains the worktree path text. |

### AC-09

Given the updated repository, the README and the implementer, reviewer and orchestrator prompts describe per-task worktrees, the branch naming, the integration conflict handling, skip and resume behaviour, and the per-worktree build cost. The prompts still load without falling back.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-09.1 | Unit | Existing prompt library tests validate placeholders of the edited prompts. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~PromptLibraryTests | All tests pass. |
| AT-09.2 | Manual | Read the README Implementation runs section and the edited prompts. | Open README.md and CodeAssistant.Lib/Prompts/Implementation.*.System.md | The per-task worktree layout and behaviours are described, with no remaining statement that tasks share one worktree or that parallel tasks cannot edit the same file. |

## Relevant files

- `CodeAssistant.Lib/Implementation/GitClient.cs` (modify) — New git helpers: changed files, diff from base, commit-all, squash merge, no-commit merge, ref-name check.
- `CodeAssistant.Lib/Implementation/ImplementationWorkspace.cs` (modify) — Task worktree create/reuse/diff/integrate/discard, resume cleanup and final merge cleanup.
- `CodeAssistant.Lib/Implementation/ImplementationModels.cs` (modify) — AgentInfo.WorktreePath, TaskWorktree and TaskIntegrationResult records.
- `CodeAssistant.Lib/Implementation/ISubAgentRunner.cs` (modify) — Pass the task worktree to implementer and reviewer.
- `CodeAssistant.Lib/Implementation/SubAgentRunner.cs` (modify) — Sandbox agents in the task worktree; files changed from git.
- `CodeAssistant.Lib/Implementation/ImplementationRunner.cs` (modify) — Drop FileClaims; resume note mentions kept task worktrees.
- `CodeAssistant.Lib/Implementation/FileClaims.cs` (modify) — Deleted (no longer needed).
- `CodeAssistant.Lib/Tools/OrchestratorTools.cs` (modify) — Create worktrees on spawn, integrate on approval, conflict attempts, discard on skip.
- `CodeAssistant.Lib/Tools/ImplementerTools.cs` (modify) — Remove claims dependency.
- `CodeAssistant.Lib/Tools/WritableRepositoryTools.cs` (modify) — Remove cross-task claim rejection.
- `CodeAssistant.Lib/Prompts/Implementation.Implementer.System.md` (modify) — Describe the isolated task worktree and conflict resolution.
- `CodeAssistant.Lib/Prompts/Implementation.Reviewer.System.md` (modify) — Review the task worktree against its base.
- `CodeAssistant.Lib/Prompts/Implementation.Orchestrator.System.md` (modify) — Explain per-task worktrees and conflict re-spawn.
- `CodeAssistant.Lib/Prompts/Implementation.Orchestrator.Start.md` (modify) — Label the run worktree.
- `CodeAssistant.WebApp/Services/ImplementationRegistry.cs` (modify) — Ignore the `.tasks` folder when listing disk worktrees.
- `CodeAssistant.WebApp/Services/PlanLibrary.cs` (reference) — Confirms that only `{planId}/{repo}` is used for 'in worktree' detection.
- `CodeAssistant.WebApp/Services/ImplementationRun.cs` (reference) — Forwards AgentInfo as the agentStarted event (no change expected).
- `CodeAssistant.WebApp/ClientApp/src/types.ts` (modify) — AgentInfo.worktreePath.
- `CodeAssistant.WebApp/ClientApp/src/views/RunsView.tsx` (modify) — Show the worktree path on agent lines.
- `CodeAssistant.WebApp/ClientApp/tests/harness.mjs` (reference) — Rendering harness for the new ClientApp test.
- `CodeAssistant.WebApp/ClientApp/tests/runs.test.mjs` (create) — Test for the worktree path in the Runs tab.
- `CodeAssistant.WebApp.Tests/ImplementationWorkspaceTests.cs` (modify) — Task worktree lifecycle tests; fixture reuse.
- `CodeAssistant.WebApp.Tests/OrchestratorToolsTests.cs` (modify) — Parallel, approve, conflict and skip tests on task worktrees.
- `CodeAssistant.WebApp.Tests/WritableRepositoryToolsTests.cs` (modify) — Remove claims tests and usage.
- `CodeAssistant.WebApp.Tests/ImplementationRunnerTests.cs` (modify) — End-to-end check that writes land in the task worktree and AgentInfo carries the path.
- `CodeAssistant.WebApp.Tests/ImplementationRegistryTests.cs` (modify) — `.tasks` is not listed as a run.
- `README.md` (modify) — Document per-task worktrees.

## Decisions

- Every task, sequential or parallel, gets its own git worktree and branch.
- Task worktree path is `WorktreesRoot/{PlanId}/.tasks/{Repo}/{TaskId}` and task branch is `{BranchPrefix}{PlanId}--{TaskId}`. The TaskId is validated as a safe path component and with `git check-ref-format --branch`.
- A task worktree is created from the run branch HEAD at the first spawn of its implementer. It is reused across rejected attempts. A Done task reopened in a feedback round gets a fresh worktree from the current run HEAD.
- On approval, the app commits all non-ignored, non-protected changes in the task worktree. It then runs `git merge --squash` of the task branch in the run worktree and commits `<task-id>: <title>` with the plan JSON. Finally it removes the task worktree and branch.
- An integration conflict counts as a rejected attempt. The app aborts the squash in the run worktree, then merges the run branch into the task worktree with `--no-commit`, leaving conflict markers. The implementer is re-spawned with the conflict details and file list. Reaching MaxAttemptsPerTask marks the task Failed, as for review rejections.
- FileClaims is removed. Parallel tasks may edit the same files. The changed files of a task are computed from git: the diff against the task's base commit plus untracked non-ignored files, excluding protected plan paths.
- Skip force-removes the task worktree and branch and commits the Skipped status. It no longer restores files.
- On resume, task worktrees of unfinished tasks are validated and reused. Leftovers and branches of Done or Skipped tasks are removed.
- After a successful final merge, the cleanup also removes any remaining task worktrees and branches and the `.tasks` folder.
- AgentInfo gets an optional WorktreePath, set for implementers and reviewers and shown in the Runs tab.
- The orchestrator, reporter, final review diff stat, View diff and final merge continue to use the run worktree and run branch.

## Out of scope

- Sharing or caching build output or dependencies (bin/obj, node_modules) between worktrees.
- Changing the run branch naming, the final merge into the original repository, or its plan-file safety checks.
- Running the orchestrator or reporter in task worktrees.
- Automatic semantic conflict resolution by the app; conflicts are resolved by the implementer.
- A UI to browse or open task worktrees beyond showing their path.
- Migrating in-flight runs created by the previous shared-worktree version beyond the normal resume behaviour.

## Further considerations

1. Windows path length: `.tasks/{Repo}/{TaskId}` adds depth. Consider enabling `core.longpaths` or a shorter WorktreesRoot for deep repositories.
2. Build cost: each task worktree starts without build output or dependencies. A later option could pre-warm worktrees or share package caches.
3. A conflict-resolution merge in the task worktree produces a merge commit on the task branch, which is squashed away on integration. If the user prefers a linear task history, a rebase could replace it.
4. The diff stat of the final review only covers integrated work. Uncommitted changes in leftover task worktrees, if any, could be listed there too.
5. There is still no OS sandbox: agents in a task worktree can reach other worktrees through run_command, as before.
