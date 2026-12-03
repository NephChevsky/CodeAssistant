# Plan: Faster parallel CodeAssistant test suite

Repository: `D:\dev\CodeAssistant`

## TL;DR

Make CodeAssistant.WebApp.Tests at least 50% faster without losing coverage. GitClient gets an optional per-process environment, set through an internal ImplementationOptions.GitEnvironment property, and ImplementationWorkspace's own git runner goes through it. ImplementationGitFixture then passes the GIT_* variables and LC_ALL=C to each git process instead of mutating process-wide environment variables, so the DisableParallelization collection can be removed. The fixture copies cached, prebuilt template repositories, so it starts no git process per test. The big git test classes are split so xUnit v2, which parallelizes per class, can run them in parallel. Two theories lose redundant cases and two identical runner scenarios become one. The CommandRunner timeout test stops waiting a fixed 6 s. xunit.runner.json, a README Testing section and a planner rule for targeted test runs complete the work. Production behaviour does not change when no git environment is injected.

## Findings

- ImplementationGitFixture (ImplementationWorkspaceTests.cs:725-812) mutates process-wide GIT_CONFIG_NOSYSTEM, GIT_CONFIG_GLOBAL, GIT_TERMINAL_PROMPT and LC_ALL. Per test it runs about 13-15 git processes: init, 8 config, add, commit, and add + commit for the plan. Its Git() helper passes the 3 GIT_* variables per process but not LC_ALL.
- The [CollectionDefinition("Isolated git environment", DisableParallelization = true)] collection (ImplementationWorkspaceTests.cs:722) holds ImplementationWorkspaceTests (~45 cases), ImplementationRunnerTests (8), OrchestratorToolsTests (12), BranchComparerTests (9) and AssistantHubCompareTests (4).
- xUnit 2.9.3 runs collections (by default, one per class) in parallel but the tests inside a class one after another. Without splitting, ImplementationWorkspaceTests would stay a long serial lane.
- GitClient sends every call through a private static RunAsync with no environment hook. GetIdentityOptionsAsync and ConflictedFilesAsync are static too.
- ImplementationWorkspace has a second git runner, static GitOutputAsync (line 753). It is used by ListWorktreePathsAsync, ValidateExistingWorktreeAsync, HasMergeHeadAsync, MergeAsync, IntegrateTaskAsync and ResetProtectedPathsAsync. Its semantics (--literal-pathspecs; GitException('Git exited with code N.', stdout+stderr); returns stdout) match GitClient.RunAsync + EnsureSuccess.
- ImplementationRunner.RunAsync and BranchComparer create `new GitClient()` themselves. Both are DI singletons with public constructors that take ImplementationOptions. Lib grants InternalsVisibleTo to CodeAssistant.WebApp.Tests.
- Tests assert English git output (e.g. 'CONFLICT'), so LC_ALL=C must be passed to every git process the tests trigger.
- No implementation code reads FeaturePlan.RepositoryRoot; ImplementationWorkspace uses ImplementationRequest.RepositoryRoot.
- CommandRunnerTests.Timeout_KillsTheChildTreeWithinBoundedTime takes ~9 s: a 1 s control child, a 1 s timeout on a 5 s child, then a fixed Task.Delay(6 s). The child PID is already captured from the output.
- Run_RejectsThenApprovesAndMergesOnlyReviewedTask and Run_EmitsExactlyOneEventPerStatusTransition run the same ~5 s scenario. The exact-events assertion is strictly stronger than the deduplicated one.
- Merge_SubstantiveJsonEdit: when staged, the working file carries the same substantive edit, so all 4 cases are caught by the working-tree NormalizePlan check (ImplementationWorkspace.cs:505). The staged-only path is covered by Merge_IndexOnlySubstantiveEditIsNotOverwritten. Merge_EditedOriginalMarkdown takes the same hash-object path whatever commitPlan is.
- Merge_UncommittedPlanVersionsAreReplacedOnSuccess and Merge_ConflictRestoresPlanFilesAndIndex (commitPlan x stagePlan) cover 4 distinct backup/restore states each: untracked, staged-new, tracked-unstaged and tracked-staged, restored via update-index --force-remove or --cacheinfo. Merge_StatusOnlyOriginalJsonEditIsAllowed(staged) and Merge_DeletedTrackedJson(conflict) also hit distinct paths.
- There is no xunit.runner.json, no README Testing section, and no planner guidance on targeted test runs (CodeAssistant.Lib/Prompts/Planner.System.md).

## Acceptance criteria

### AC-01

Given the changed test project, when the full suite runs, then it reports 197 passed / 3 skipped and 0 failed: the 199 previously passing tests minus the 4 documented removed cases plus 2 new GitClient tests.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Integration | Run the full test suite. | dotnet build CodeAssistant.WebApp.Tests && dotnet test CodeAssistant.WebApp.Tests --no-build | Passed: 197, Skipped: 3, Failed: 0. |

### AC-02

Given ImplementationGitFixture and GitClient, when tests run git, then the GIT_CONFIG_NOSYSTEM/GIT_CONFIG_GLOBAL/GIT_TERMINAL_PROMPT/LC_ALL values reach each git process per process (fixture helper, GitClient, ImplementationWorkspace, ImplementationRunner, BranchComparer), the process-wide environment is never modified for git, and the DisableParallelization collection no longer exists.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Unit | GitClientTests: an injected GIT_AUTHOR_NAME sets the commit author and the `git var GIT_AUTHOR_IDENT` output, and the process environment variable is unchanged. | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~GitClientTests" | Both tests pass. |
| AT-02.2 | Manual | Search the test project and Lib for process-wide git environment mutation and the serial collection. | grep for `SetEnvironmentVariable`, `DisableParallelization`, `Isolated git environment` and `ProcessStartInfo("git")` in CodeAssistant.WebApp.Tests and CodeAssistant.Lib. | SetEnvironmentVariable appears only in CommandRunnerTests/WritableRepositoryToolsTests (ConnectionStrings secrets); no DisableParallelization or collection name remains; the only git ProcessStartInfo in Lib is in GitClient.RunAsync. |

### AC-03

Given production code with no injected environment (DI registrations unchanged, GitEnvironment null), when git operations run, then commands, arguments, error messages and outcomes are identical to before.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Manual | Review the Lib diff. | git diff main -- CodeAssistant.Lib/Implementation CodeAssistant.Lib/CodeAssistantServiceCollectionExtensions.cs | The only changes are the optional GitClient constructor parameter and environment loop, static-to-instance conversions, OutputAsync replacing GitOutputAsync with identical args and exceptions, the internal GitEnvironment property, and `new GitClient(options.GitEnvironment)` at 2 sites. Public constructors and DI are unchanged. |
| AT-03.2 | Integration | Tests that use `new GitClient()` without an environment still pass. | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~WritableRepositoryToolsTests" | All pass. |

### AC-04

Given cached templates, when a git fixture is created after its template exists, then no git process runs during fixture setup and each test still gets its own temp directory, repo and worktrees root.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-04.1 | Integration | Compare per-test durations of light git tests (e.g. BranchComparerTests.Compare_SameBranch_IsEmpty, OrchestratorToolsTests.ReviewerWithoutPendingReportIsRejected) in the trx against baseline. | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~BranchComparerTests\|FullyQualifiedName~OrchestratorToolsTests" --logger "trx;LogFileName=fixture.trx" | Apart from the first test per template key, light tests no longer carry the ~1-1.5 s fixture setup seen at baseline; all pass. |
| AT-04.2 | Manual | Review ImplementationGitFixture. | Read CodeAssistant.WebApp.Tests/ImplementationGitFixture.cs | The constructor only copies a cached template (Lazy per key) into a per-test Guid directory and runs no git command. |

### AC-05

Given the T1.1 baseline, when the full suite runs after the changes, then the total duration is at most 50% of the baseline.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-05.1 | Integration | Compare the total trx durations of baseline and after runs. | dotnet test CodeAssistant.WebApp.Tests --no-build --logger "trx;LogFileName=after.trx" and compare its Times start/finish with baseline.trx | After duration <= 0.5 x baseline duration (baseline ~2m47s). |

### AC-06

Given parallel execution (xunit.runner.json, no serial collection), when the full suite runs 3 times in a row, then every run passes with the same counts and no temp directories leak.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-06.1 | Integration | Three consecutive full runs. | for 1..3: dotnet test CodeAssistant.WebApp.Tests --no-build --logger "trx;LogFileName=after-N.trx" | 3/3 runs: 197 passed, 3 skipped, 0 failed; no ImplementationTests-* or ImplementationTemplates-* folders left in %TEMP%. |

### AC-07

Given the removed and merged test cases, when reviewing the diff, then each removal is justified in code or the plan and the remaining tests still assert every distinct behaviour: exact status events, both substantive edit kinds, staged index preservation, and edited-markdown blocking.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-07.1 | Manual | Review the theory/fact diff of the workspace and runner tests. | git diff main -- CodeAssistant.WebApp.Tests | Only Run_EmitsExactlyOneEventPerStatusTransition (merged, exact-events assertion kept), Merge_SubstantiveJsonEdit cases (false,true) and (true,false), and Merge_EditedOriginalMarkdown(false) were removed, each with a justification comment. All other assertions are unchanged. |
| AT-07.2 | Integration | Run the affected classes. | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~ImplementationWorkspace\|FullyQualifiedName~ImplementationRunner" | All pass. |

### AC-08

Given CommandRunnerTests.Timeout_KillsTheChildTreeWithinBoundedTime, when it runs, then it completes in well under the previous ~9 s (target <= 4 s) and still fails if the child process tree is not killed.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-08.1 | Integration | Run the test and read its duration. | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~CommandRunnerTests.Timeout_KillsTheChildTreeWithinBoundedTime" --logger "trx;LogFileName=timeout.trx" | Passes in <= 4 s. |
| AT-08.2 | Manual | Mutation check: temporarily change CommandRunner to `process.Kill(entireProcessTree: false)` and rerun the test, then revert. | Edit CodeAssistant.Lib/Tools/CommandRunner.cs locally, run the filter from AT-08.1, then revert the edit. | The test fails (the child PID stays alive past the bounded wait, or the marker appears); after reverting it passes. |

### AC-09

Given the repository, when a developer or agent reads README.md and the test project, then a Testing section explains --no-build after one build, --filter subsets, trx durations and stopping the WebApp/VS to avoid MSB3026 lock retries, and xunit.runner.json enables collection parallelism and is copied to the output.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-09.1 | Manual | Check the README section and the runner config in the build output. | Read README.md '## Testing'; after a build, check that CodeAssistant.WebApp.Tests/bin/Debug/net10.0/xunit.runner.json exists. | The section has all listed items; the file exists with parallelizeTestCollections=true. |

### AC-10

Given the planner system prompt, when the planner writes a plan, then its rules tell it to use targeted test filters for intermediate tasks and to require the full suite only in the final verification task.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-10.1 | Manual | Read the updated prompt. | Read CodeAssistant.Lib/Prompts/Planner.System.md | A Plan rules bullet states the targeted-filter / single final full-suite rule. |
| AT-10.2 | Integration | Prompt library tests still validate the embedded prompts (no unknown placeholders). | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~PromptLibraryTests\|FullyQualifiedName~PlannerPromptsTests" | All pass. |

## Relevant files

- `CodeAssistant.Lib/Implementation/GitClient.cs` (modify) — Optional per-process environment, instance RunAsync, internal OutputAsync.
- `CodeAssistant.Lib/Implementation/ImplementationWorkspace.cs` (modify) — Replace the static GitOutputAsync runner with GitClient.OutputAsync.
- `CodeAssistant.Lib/Implementation/ImplementationOptions.cs` (modify) — Internal GitEnvironment property.
- `CodeAssistant.Lib/Implementation/ImplementationRunner.cs` (modify) — Create GitClient with options.GitEnvironment.
- `CodeAssistant.Lib/Implementation/BranchComparer.cs` (modify) — Create GitClient with options.GitEnvironment.
- `CodeAssistant.Lib/CodeAssistantServiceCollectionExtensions.cs` (reference) — DI registrations that must stay unchanged.
- `CodeAssistant.Lib/Tools/CommandRunner.cs` (reference) — Timeout/kill-tree behaviour exercised by the shortened test (not modified).
- `CodeAssistant.Lib/Prompts/Planner.System.md` (modify) — Targeted test-run planning rule.
- `CodeAssistant.WebApp.Tests/ImplementationGitFixture.cs` (create) — Fixture with per-process env and cached template repositories.
- `CodeAssistant.WebApp.Tests/ImplementationWorkspaceTests.cs` (modify) — Remove fixture/collection; keep Open/BranchDiff tests and link helpers.
- `CodeAssistant.WebApp.Tests/ImplementationWorkspaceMergeGuardTests.cs` (create) — Plan-file guard merge tests (reduced theories).
- `CodeAssistant.WebApp.Tests/ImplementationWorkspaceMergeSuccessTests.cs` (create) — Successful merge tests.
- `CodeAssistant.WebApp.Tests/ImplementationWorkspaceMergeConflictTests.cs` (create) — Merge conflict/restore tests.
- `CodeAssistant.WebApp.Tests/ImplementationWorkspaceTaskWorktreeTests.cs` (create) — Task worktree tests.
- `CodeAssistant.WebApp.Tests/ImplementationRunnerTests.cs` (modify) — Run-flow tests; merged duplicate scenario.
- `CodeAssistant.WebApp.Tests/ImplementationRunnerAgentTests.cs` (create) — Reminder/reasoning/report runner tests.
- `CodeAssistant.WebApp.Tests/ImplementationRunnerTestSupport.cs` (create) — Shared scripted LLM and interaction helpers.
- `CodeAssistant.WebApp.Tests/OrchestratorToolsTests.cs` (modify) — Spawn/review tests; uses fixture GitClient.
- `CodeAssistant.WebApp.Tests/OrchestratorToolsCompletionTests.cs` (create) — Skip/complete-run tests.
- `CodeAssistant.WebApp.Tests/OrchestratorToolsTestSupport.cs` (create) — Shared FakeRunner/interaction helpers.
- `CodeAssistant.WebApp.Tests/BranchComparerTests.cs` (modify) — Remove serial collection attribute.
- `CodeAssistant.WebApp.Tests/AssistantHubCompareTests.cs` (modify) — Remove serial collection attribute.
- `CodeAssistant.WebApp.Tests/GitClientTests.cs` (create) — Environment injection tests.
- `CodeAssistant.WebApp.Tests/CommandRunnerTests.cs` (modify) — Shorter timeout test with PID polling.
- `CodeAssistant.WebApp.Tests/xunit.runner.json` (create) — Parallel runner configuration.
- `CodeAssistant.WebApp.Tests/CodeAssistant.WebApp.Tests.csproj` (modify) — Copy xunit.runner.json to output.
- `CodeAssistant.WebApp.Tests/WritableRepositoryToolsTests.cs` (reference) — Uses new GitClient() without env; regression check for default behaviour.
- `CodeAssistant.WebApp.Tests/FeaturePlannerTests.cs` (reference) — Existing per-process git env pattern.
- `README.md` (modify) — New Testing section.

## Decisions

- Injection: `GitClient(IReadOnlyDictionary<string,string>? environment = null)` applies the entries to every ProcessStartInfo.Environment. ImplementationOptions gets an `internal IReadOnlyDictionary<string,string>? GitEnvironment`, which is invisible to configuration binding and DI. ImplementationRunner and BranchComparer use `new GitClient(options.GitEnvironment)`. A null value keeps today's behaviour.
- ImplementationWorkspace.GitOutputAsync is removed. Its callers use a new `GitClient.OutputAsync` with identical semantics, so the injected environment reaches every production git call.
- The fixture no longer touches the process environment. A per-run dictionary {GIT_CONFIG_NOSYSTEM=1, GIT_CONFIG_GLOBAL=<missing file>, GIT_TERMINAL_PROMPT=0, LC_ALL=C} is passed to the fixture's Git helper and, via Options.GitEnvironment and the fixture's GitClient, to all production git calls. The DisableParallelization collection and every [Collection("Isolated git environment")] attribute are removed.
- Template repositories are cached per (serialized plan tasks, commitPlan) key and built once per test run, with config, initial commit and optional plan commit done. Each fixture recursively copies its template into its own temp directory, so no git process runs during fixture setup. The plan JSON keeps the template's RepositoryRoot, which nothing reads.
- Classes are split, with tests moved unchanged. ImplementationWorkspaceTests becomes 5 classes: Open, MergeGuard, MergeSuccess, MergeConflict and TaskWorktree. ImplementationRunnerTests becomes 2 classes and OrchestratorToolsTests becomes 2. Shared private helpers move to internal *TestSupport files.
- Removed cases: (1) Run_EmitsExactlyOneEventPerStatusTransition is merged into Run_RejectsThenApprovesAndMergesOnlyReviewedTask, which now always asserts the exact event sequence (the stronger check). (2) Merge_SubstantiveJsonEditBlocksAndPreservesWorkingTreeAndIndex keeps the pairwise cases (staged:false, criterion:false) and (staged:true, criterion:true), so each edit kind and the staged index-preservation assertion stay covered. (3) Merge_EditedOriginalMarkdownBlocksAndIsPreserved keeps commitPlan:true only, because both values take the same hash-object path. All other theory cases are kept.
- Item 5 (fewer git processes in production) is skipped. Rejected candidates: merging GetIdentityOptionsAsync's 2 `config --get` calls (multi-valued keys and exit-code handling differ), batching CommitAsync's per-path ls-files/ls-tree (pathspec and directory semantics differ), and combining status/diff calls in MergeAsync (separate exit-code and ordering semantics).
- xunit.runner.json sets parallelizeTestCollections=true and maxParallelThreads=0 (processor count) and is copied to the output directory.
- The CommandRunner timeout test shortens the child sleeps and replaces the fixed 6 s delay with bounded polling until the captured child PID has exited (guarding against PID reuse via StartTime). It then asserts the marker is absent.
- Expected totals after the change: 197 passed / 3 skipped on the baseline host, i.e. the 199 previously passing tests minus 4 removed cases plus 2 new GitClient tests.

## Out of scope

- Reducing git process counts in production paths (item 5): GetIdentityOptionsAsync double config lookup, CommitAsync per-path ls-files/ls-tree, combining status/diff in MergeAsync. Rejected for behaviour risk.
- Migrating to xUnit v3 or changing test frameworks.
- Isolating WritableRepositoryToolsTests.RunGit from the user's global git config (pre-existing, outside the former collection).
- Changing CommandRunner production timeout/kill logic.
- CI workflow changes (publish.yml does not run tests).
- Orchestrator/implementer/reviewer prompt changes beyond the planner rule.

## Further considerations

1. If parallel runs show flakiness under CPU load (OrchestratorToolsTests use 10-20 s WaitAsync, runner tests 60 s), first try maxParallelThreads=4 in xunit.runner.json rather than raising in-test timeouts.
2. The implementer/reviewer prompts could get the same targeted-filter guidance as the planner, since agents also run tests repeatedly.
3. A static, per-run cleanup via ProcessExit is best effort; a crashed test host can leave ImplementationTemplates-* folders in %TEMP%.
4. If even more speed is needed later, ImplementationRunner end-to-end tests could share one template with a precreated run worktree, but that would reduce coverage of OpenAsync and was not done.
