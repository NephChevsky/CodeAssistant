# Plan: Agent-driven plan implementation runs

Repository: `D:\dev\CodeAssistant`

## TL;DR

Add an 'Implement' workflow to the web app, where the app is the harness that drives a team of agents. An orchestrator agent (claude-opus-5.5/high, read-only) calls spawn_implementer/spawn_reviewer tools that start sub-agent LLM sessions. Implementers get sandboxed write_file/edit_file/delete_file/run_command tools confined to a git worktree at <exe>/worktrees/{PlanId}/{Repository} on branch codeassistant/{PlanId}. A task finishes only when its implementer calls complete_task (reporting the commands it ran) and a reviewer agent approves it via submit_review. The app then commits only that task's files plus the updated .plan.json in the worktree. Rejected tasks are retried up to 3 times, then marked Failed so the orchestrator asks the user to skip, retry or stop. Tasks listed in each other's parallelWith may run concurrently, guarded by per-task file claims. Task complexity (new low/medium/high plan field) picks the sub-agent model, and the orchestrator can override it. Once all tasks are done or skipped, the orchestrator calls complete_run, the user reviews the summary and diff, and on approval the app merges the branch (--no-ff) into the repo's current branch and removes the worktree. Runs are server-owned: they survive disconnects, clients reattach and replay the timeline, and runs resume from an existing worktree. The planner and the existing agent loop are reused (extracted into a shared AgentConversation); GenericLibs.Net needs no change.

## Findings

- FeaturePlanner (CodeAssistant.Lib/Planning/FeaturePlanner.cs) already is a harness: the agent must call a completion tool, the app sends up to MaxCompletionReminders reminders, and the user reviews between phases. Its private AskAsync, AwaitCompletionAsync and MessageBuffer are the loop that every implementation agent needs.
- Tools are AIFunctionFactory.Create delegates. Read access goes through RepositorySandbox, which confines paths to a root, hides bin/obj/.git/.vs/node_modules and blocks escaping links. PlannerInteractionTools shows the convention: completion tools validate input and return agent-actionable 'Rejected. Fix these errors…' messages.
- GenericLibs CopilotLib excludes every Copilot built-in tool (builtin:*) and only approves custom tools. So all write/run capability must be custom AIFunctions, which also keeps every tool call visible to the app. ILLMService.CreateSessionAsync is enough to start sub-agent sessions with their own system prompt, model, reasoning effort and tools.
- PlanTask has Id/Title/Description/Status (Todo|Done only)/Files/DependsOn/ParallelWith/AcceptanceCriterionIds and no complexity. Plans are saved per repository as Plans/yyyyMMdd-slug.plan.md plus .plan.json, serialized with FeaturePlanJson.Options (camelCase, enums as camelCase strings).
- PlanningRun (WebApp) is tied to a SignalR connection through AssistantConnections and is disposed on disconnect. It pumps ordered events through a Channel and resolves questions and reviews with TaskCompletionSources. A long implementation run needs a server-owned lifetime instead.
- PlanLibrary lists and reads plans for the git repos directly under DevFolder and is read-only. PlansView/PlanTasks render tasks with ✓/○ by status, and PlanView contains the QuestionCard and ReviewCard components, which can be reused for runs.
- Prompts are embedded Prompts/*.md files listed in PromptNames and rendered by PromptLibrary, with tool-name placeholders hardcoded in PromptLibrary.Render. PromptLibraryTests asserts exactly 10 prompt names and that every embedded resource matches a PromptNames constant.
- Tests are xUnit in CodeAssistant.WebApp.Tests, which sees CodeAssistant.Lib internals via InternalsVisibleTo. Existing fakes: ILLMService/ILLMSession (ChatConversationTests), IFeaturePlanner plus a recording IClientProxy (PlanningRunTests), and a temp DevFolder (PlanLibraryTests). The client has no test runner; `npm run build` runs tsc type checking.

## Acceptance criteria

### AC-01

Given a plan task, when it is serialized or deserialized, then it carries a complexity (low/medium/high) and statuses todo/inProgress/done/failed/skipped. A legacy .plan.json without complexity loads as medium/todo. The planner prompt instructs the agent to set complexity, and the Plans tab shows complexity and status badges.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Unit | Load a legacy .plan.json without 'complexity' through PlanLibrary and FeaturePlanJson. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~PlanLibraryTests | Tasks deserialize with Complexity=Medium and Status=Todo, and a plan serialized with complexity high and status inProgress round-trips as camelCase strings. |
| AT-01.2 | Manual | Plan a small feature in the Plan tab, then open it in the Plans tab. | dotnet run --project CodeAssistant.WebApp, plan a feature, approve it, open the Plans tab. | Every task in the saved .plan.json has a complexity, and the Plans tab shows complexity chips and status badges. |

### AC-02

Given a saved plan Plans/{PlanId}.plan.md with a valid .plan.json in repository R, when the user clicks Implement, then a git worktree is created at <app dir>/worktrees/{PlanId}/{R} on branch codeassistant/{PlanId} from R's HEAD, containing a commit that adds the plan files, and a run starts. Starting the same plan while its run is active is refused.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Integration | ImplementationWorkspace.OpenAsync on a temp git repo with a saved plan. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationWorkspaceTests | The worktree exists at the expected path, `git -C worktree branch --show-current` is codeassistant/{PlanId}, and Plans/{PlanId}.plan.json is committed there. |
| AT-02.2 | Unit | ImplementationRegistry.Start twice for the same plan. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationRegistryTests | The second call throws 'A run is already active for this plan'. |

### AC-03

Given an implementer or reviewer agent, when it uses write_file/edit_file/delete_file/run_command, then it can only change files inside its worktree, outside excluded directories and protected plan files. edit_file requires a unique match. run_command runs with the worktree as working directory, is killed after its timeout, has its output capped, and is denied for git/gh commands that commit, switch branches, merge, rebase, reset, stash, tag or touch remotes.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Unit | Sandbox and edit rules of WritableRepositoryTools, and CommandPolicy allow/deny cases. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~WritableRepositoryToolsTests\|FullyQualifiedName~CommandPolicyTests" | Writes outside the root, into .git/bin or into the Plans files return 'Error: …'. Ambiguous edits fail. Denied commands return a reason and are not executed; allowed ones run in the root. |
| AT-03.2 | Unit | CommandRunner timeout and output cap. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~CommandRunnerTests | A long sleep returns TimedOut=true within the timeout plus a small margin, and long output is truncated with the omission marker. |

### AC-04

Given the orchestrator, when it calls spawn_implementer, then the app rejects tasks whose dependencies are not Done/Skipped, tasks already running or awaiting review, and multi-task calls whose tasks are not linked by parallelWith. Valid parallel tasks run concurrently, and a write to a file claimed by another in-flight task is rejected.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-04.1 | Unit | OrchestratorTools rule tests with a fake ISubAgentRunner, including a barrier proving concurrency. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~OrchestratorToolsTests | Invalid spawns return 'Rejected: …' naming the blocking dependency or the missing parallelWith link. Two parallelWith tasks both reach the barrier. A claim conflict is reported. |

### AC-05

Given a spawned implementer, when it ends its turn without calling complete_task, then it is reminded up to MaxCompletionReminders times and otherwise reported as not completed. A task becomes Done only after a reviewer approves it via submit_review. At that point the app commits exactly the files that task changed plus the updated .plan.json in the worktree, with message '{id}: {title}'.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-05.1 | Integration | End-to-end ImplementationRunner run with a scripted fake LLM. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationRunnerTests | Status events go Todo→InProgress→Done only after the approving review. The non-completing implementer gets reminders and the orchestrator receives a not-completed report. |
| AT-05.2 | Integration | CommitTaskAsync stages only the task's files. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationWorkspaceTests | The commit contains the task file and the plan JSON, and an unrelated modified file remains uncommitted. |

### AC-06

Given a reviewer rejects a task, when the orchestrator re-spawns the implementer, then the implementer receives the previous findings. After 3 rejected attempts the task is marked Failed and the orchestrator is told to ask the user whether to skip, retry or stop. skip_task (only on Failed) restores the task's files and marks it Skipped. Re-spawning a Failed task starts a new series of 3 attempts.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-06.1 | Unit | Three consecutive rejects, then skip_task and a retry, through OrchestratorTools with a fake runner. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~OrchestratorToolsTests | After the 3rd reject the status is Failed and the reply mentions ask_user. skip_task sets Skipped and restores files. A re-spawn after Failed is accepted, with previousReview passed to the fake runner. |

### AC-07

Given task complexities, when agents are spawned, then the orchestrator uses claude-opus-5.5/high. Implementers and reviewers of low/medium tasks use claude-sonnet-5.5/medium and high tasks use claude-opus-5.5/high (highest complexity for a parallel batch). Orchestrator overrides of complexity, model or effort apply, and unknown models are rejected.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-07.1 | Unit | ModelSelector mapping and override cases. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ModelSelectorTests | Each case returns the expected model/effort pair, and an unknown model returns an error. |
| AT-07.2 | Integration | Captured LLMSessionOptions in the end-to-end runner test. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationRunnerTests | The orchestrator session is opus/high, and the implementer and reviewer sessions match the task's complexity mapping. |

### AC-08

Given every task is Done or Skipped, when the orchestrator calls complete_run, then the user sees a final review with the summary and diff stat. On approval the branch is merged --no-ff into the original repo's current branch and the worktree and branch are removed. On a merge conflict or overlapping uncommitted changes the merge is aborted, the worktree is kept and the run ends MergeFailed with the git output. On feedback the orchestrator gets another round and may reopen done tasks. complete_run is refused while tasks are Todo, InProgress or Failed.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-08.1 | Integration | MergeAsync success and conflict cases on temp repos. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationWorkspaceTests | Success: the original HEAD is a merge commit and the worktree folder and branch are gone. Conflict: `git status` in the original shows no merge in progress, the worktree still exists, and the result is a failure with output. |
| AT-08.2 | Manual | Full run on a throwaway repo under DevFolder with a 2-task plan. | Create D:\dev\SandboxRepo (git init, one commit), plan a tiny 2-task feature, click Implement in the Plans tab, follow the Runs tab, and approve the final review. | The timeline shows the orchestrator, implementers and reviewers. The final card shows the diff stat. After approval the repo log shows one commit per task plus a merge commit, and worktrees/{PlanId} is removed. |

### AC-09

Given a run in progress, when the browser refreshes or the SignalR connection drops, then the run keeps going on the server. Re-attaching from the Runs tab replays all past events in order without duplicates and continues live, and pending questions or the final review can be answered from the re-attached client.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-09.1 | Unit | ImplementationRun event log, snapshot and answer/review tests, plus the registry surviving AssistantConnections.RemoveAsync. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ImplementationRunTests\|FullyQualifiedName~ImplementationRegistryTests" | Seq numbers are strictly increasing, the snapshot holds all events, the run stays active after the connection is removed, and Answer/Review resolve the pending waits. |
| AT-09.2 | Manual | Refresh the browser during a run. | Start a run, press F5 while an implementer is working, then open the Runs tab and select the run. | The timeline is fully restored with no duplicated entries, new events keep arriving, and a later question card can be answered. |

### AC-10

Given a worktree from an earlier run exists (stopped, merge failed, or app restarted), when the user resumes it from the Plans or Runs tab, then the existing worktree and branch are reused, InProgress tasks are reset to Todo, Done and Skipped tasks are kept, and the orchestrator is told which tasks remain.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-10.1 | Integration | Second OpenAsync on an existing worktree whose JSON has Done and InProgress tasks. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationWorkspaceTests | IsResumed=true, no new worktree or branch is created, Done stays Done and InProgress becomes Todo. |
| AT-10.2 | Unit | Registry lists resumable worktrees from disk. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationRegistryTests | List() contains an entry with Resumable=true and the task counts read from the worktree .plan.json. |

### AC-11

Given the web app, when the user opens the Plans tab, then a plan with a worktree shows progress read from the worktree's .plan.json and offers Implement or Resume implementation. The Runs tab lists active, finished and resumable runs, and shows for the selected run its state, live cost, live task statuses and a timeline of agent starts (role, tasks, model), messages, tool calls, questions and the final review.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-11.1 | Unit | PlanLibrary prefers the worktree .plan.json. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~PlanLibraryTests | ListPlans reports the worktree's done count with InWorktree=true, and GetPlan returns the worktree tasks and WorktreePath. |
| AT-11.2 | Manual | Type-check the client and exercise the Runs UI. | cd CodeAssistant.WebApp/ClientApp && npm run build; then run the app and follow AT-08.2. | The build succeeds with no TypeScript errors. The Runs tab shows the run list, live task badges, agent-labelled timeline entries and working question and final review cards. Planning still works with the extracted cards. |

### AC-12

Given the new implementation prompts, when the app starts, then they are extracted to Prompts/ like the planner prompts, can be overridden on disk, render all tool-name and runtime placeholders, and are documented in the README.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-12.1 | Unit | PromptLibraryTests with the updated prompt count and rendering of every Implementation.* template. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~PromptLibraryTests | 20 prompt names match the embedded resources, and each new template renders without unknown placeholders or leftover '{{'. |

## Relevant files

- `CodeAssistant.Lib/Models/FeaturePlan.cs` (modify) — Add TaskComplexity and PlanTask.Complexity; extend PlanTaskStatus.
- `CodeAssistant.Lib/Prompts/Planner.System.md` (modify) — Plan rule requiring task complexity.
- `CodeAssistant.Lib/Planning/FeaturePlanner.cs` (modify) — Use the extracted AgentConversation loop.
- `CodeAssistant.Lib/Agents/AgentConversation.cs` (create) — Shared ask/await-completion/reminder loop and message buffer.
- `CodeAssistant.Lib/Tools/CommandPolicy.cs` (create) — Denylist for git/gh commands owned by the app.
- `CodeAssistant.Lib/Tools/CommandRunner.cs` (create) — Shell execution with fixed cwd, timeout, tree kill and output cap.
- `CodeAssistant.Lib/Implementation/GitClient.cs` (create) — Worktree, commit, diff, restore and merge operations.
- `CodeAssistant.Lib/Implementation/FileClaims.cs` (create) — Per-task file ownership for parallel implementers and per-task commits.
- `CodeAssistant.Lib/Tools/WritableRepositoryTools.cs` (create) — write_file, edit_file, delete_file, run_command and git_diff tools.
- `CodeAssistant.Lib/Implementation/ImplementationOptions.cs` (create) — Worktrees root, models, limits.
- `CodeAssistant.Lib/Implementation/ModelSelector.cs` (create) — Complexity to model mapping with overrides.
- `CodeAssistant.Lib/Implementation/ImplementationModels.cs` (create) — Request, agent info, reports, run state and result types.
- `CodeAssistant.Lib/Implementation/IImplementationInteraction.cs` (create) — Host callbacks for runs.
- `CodeAssistant.Lib/Implementation/IImplementationRunner.cs` (create) — Runner contract.
- `CodeAssistant.Lib/Implementation/ImplementationWorkspace.cs` (create) — Create or resume the worktree, persist statuses, commit and merge.
- `CodeAssistant.Lib/Tools/ImplementerTools.cs` (create) — complete_task tool.
- `CodeAssistant.Lib/Tools/ReviewerTools.cs` (create) — submit_review tool.
- `CodeAssistant.Lib/Tools/OrchestratorTools.cs` (create) — spawn_implementer, spawn_reviewer, skip_task, ask_user, stop_run and complete_run with the harness rules.
- `CodeAssistant.Lib/Implementation/ISubAgentRunner.cs` (create) — Seam for running sub-agents (faked in tests).
- `CodeAssistant.Lib/Implementation/SubAgentRunner.cs` (create) — Creates implementer and reviewer LLM sessions and drives them to completion.
- `CodeAssistant.Lib/Implementation/RunCostTracker.cs` (create) — Sums the costs of all sessions in a run.
- `CodeAssistant.Lib/Implementation/ImplementationPrompts.cs` (create) — Renders implementation prompts.
- `CodeAssistant.Lib/Implementation/ImplementationRunner.cs` (create) — Top-level orchestrator loop, final review and merge.
- `CodeAssistant.Lib/Prompts/PromptNames.cs` (modify) — Register the 10 new prompt templates.
- `CodeAssistant.Lib/Prompts/PromptLibrary.cs` (modify) — New tool-name placeholders.
- `CodeAssistant.Lib/Prompts/Implementation.Orchestrator.System.md` (create) — Orchestrator role prompt.
- `CodeAssistant.Lib/Prompts/Implementation.Orchestrator.Start.md` (create) — Orchestrator kickoff with plan JSON and resume note.
- `CodeAssistant.Lib/Prompts/Implementation.Orchestrator.Reminder.md` (create) — Orchestrator completion reminder.
- `CodeAssistant.Lib/Prompts/Implementation.Orchestrator.FinalFeedback.md` (create) — User feedback round after the final review.
- `CodeAssistant.Lib/Prompts/Implementation.Implementer.System.md` (create) — Implementer role prompt.
- `CodeAssistant.Lib/Prompts/Implementation.Implementer.Task.md` (create) — Implementer task assignment.
- `CodeAssistant.Lib/Prompts/Implementation.Implementer.Reminder.md` (create) — Implementer completion reminder.
- `CodeAssistant.Lib/Prompts/Implementation.Reviewer.System.md` (create) — Reviewer role prompt.
- `CodeAssistant.Lib/Prompts/Implementation.Reviewer.Task.md` (create) — Reviewer assignment with report and diff.
- `CodeAssistant.Lib/Prompts/Implementation.Reviewer.Reminder.md` (create) — Reviewer completion reminder.
- `CodeAssistant.Lib/CodeAssistantServiceCollectionExtensions.cs` (modify) — Register ImplementationOptions and IImplementationRunner.
- `CodeAssistant.Lib/Tools/ReadOnlyRepositoryTools.cs` (reference) — Read tools reused by all agents; tool conventions.
- `CodeAssistant.Lib/Tools/RepositorySandbox.cs` (reference) — Path confinement reused for the worktree.
- `CodeAssistant.Lib/Tools/PlannerInteractionTools.cs` (reference) — Completion-tool conventions and the ask_user name.
- `CodeAssistant.Lib/Planning/GitRepository.cs` (reference) — Git root detection.
- `CodeAssistant.Lib/Models/FeaturePlanJson.cs` (reference) — Plan JSON serialization for worktree status updates.
- `CodeAssistant.WebApp/Services/ImplementationRun.cs` (create) — Server-owned run with replayable event log and pending interactions.
- `CodeAssistant.WebApp/Services/ImplementationRegistry.cs` (create) — Singleton registry of active, finished and resumable runs.
- `CodeAssistant.WebApp/Services/PlanningRun.cs` (reference) — Event pump and TaskCompletionSource pattern to mirror.
- `CodeAssistant.WebApp/Services/AssistantConnections.cs` (reference) — Connection-owned state, which runs must not depend on.
- `CodeAssistant.WebApp/Services/PlanLibrary.cs` (modify) — Read task progress from the worktree copy.
- `CodeAssistant.WebApp/Models/HubModels.cs` (modify) — Run DTOs; InWorktree/WorktreePath.
- `CodeAssistant.WebApp/Hubs/AssistantHub.cs` (modify) — StartImplementation, ListRuns, AttachRun, DetachRun, AnswerRunQuestion, ReviewRun, CancelRun.
- `CodeAssistant.WebApp/Program.cs` (modify) — Register the registry and implementation options.
- `CodeAssistant.WebApp/ClientApp/src/types.ts` (modify) — Complexity, statuses and run types.
- `CodeAssistant.WebApp/ClientApp/src/components/PlanTasks.tsx` (modify) — Status and complexity badges.
- `CodeAssistant.WebApp/ClientApp/src/components/QuestionCard.tsx` (create) — Reusable question card.
- `CodeAssistant.WebApp/ClientApp/src/components/ReviewCard.tsx` (create) — Reusable review card.
- `CodeAssistant.WebApp/ClientApp/src/views/PlanView.tsx` (modify) — Use the extracted cards.
- `CodeAssistant.WebApp/ClientApp/src/views/PlansView.tsx` (modify) — Implement/Resume button.
- `CodeAssistant.WebApp/ClientApp/src/views/RunsView.tsx` (create) — Runs list and live run timeline.
- `CodeAssistant.WebApp/ClientApp/src/App.tsx` (modify) — Runs tab and route.
- `CodeAssistant.WebApp/ClientApp/src/index.css` (modify) — Styles for badges, runs and agents.
- `CodeAssistant.WebApp.Tests/PlanLibraryTests.cs` (modify) — Legacy complexity and worktree progress tests.
- `CodeAssistant.WebApp.Tests/PromptLibraryTests.cs` (modify) — Prompt count 10→20 and rendering of the new templates.
- `CodeAssistant.WebApp.Tests/PlanningRunTests.cs` (reference) — Fakes and patterns for the run tests.
- `CodeAssistant.WebApp.Tests/ChatConversationTests.cs` (reference) — Fake ILLMService/ILLMSession pattern for the scripted LLM.
- `CodeAssistant.WebApp.Tests/WritableRepositoryToolsTests.cs` (create) — Sandbox, edit and claim tests.
- `CodeAssistant.WebApp.Tests/CommandPolicyTests.cs` (create) — Allow/deny cases.
- `CodeAssistant.WebApp.Tests/CommandRunnerTests.cs` (create) — Timeout and output cap.
- `CodeAssistant.WebApp.Tests/ModelSelectorTests.cs` (create) — Complexity mapping.
- `CodeAssistant.WebApp.Tests/ImplementationWorkspaceTests.cs` (create) — Worktree, commit, resume and merge with real git.
- `CodeAssistant.WebApp.Tests/OrchestratorToolsTests.cs` (create) — Harness rule tests.
- `CodeAssistant.WebApp.Tests/ImplementationRunnerTests.cs` (create) — End-to-end scripted run.
- `CodeAssistant.WebApp.Tests/ImplementationRunTests.cs` (create) — Event log and interaction tests.
- `CodeAssistant.WebApp.Tests/ImplementationRegistryTests.cs` (create) — Single active run, resumable listing, connection independence.
- `README.md` (modify) — Document the implementation feature, prompts and safety limits.

## Decisions

- Custom sandboxed write/edit/delete/run tools in CodeAssistant.Lib. Copilot built-in tools stay disabled, so GenitLibs.Net is not modified.
- One run implements one saved plan (one repository). PlanId is the plan file base name. The worktree is <app dir>/worktrees/{PlanId}/{Repository} on branch codeassistant/{PlanId}, created from the repo's current HEAD.
- An orchestrator agent (claude-opus-5.5/high, read-only) delegates through spawn_implementer and spawn_reviewer tools. The app enforces dependencies, parallelWith, completion, review, attempts and the commit rules. There is no nested spawning.
- Verification is agent-driven: implementers report the commands they ran in complete_task and reviewers verify, without app cross-checking.
- A reviewer agent must approve every task before it becomes Done. The user approves once, at the end.
- Up to 3 attempts per task. After that the task is marked Failed, and the orchestrator asks the user to skip, retry (a new series of 3) or stop.
- run_command accepts any command with cwd locked to the worktree, a timeout and an output cap. git/gh commands that commit, change branches, merge, rebase, reset, stash, tag or touch remotes are denied, because the app owns git.
- parallelWith tasks may run concurrently in the same worktree. Per-task file claims prevent overlapping edits and keep per-task commits separate.
- One commit per approved task, staging only that task's files plus the worktree .plan.json, which holds the task statuses.
- Runs are server-owned (singleton registry), survive disconnects, replay their timeline on attach, and allow one active run per plan. They resume from the existing worktree.
- On final approval the branch is merged --no-ff into the repo's current branch, and the worktree and branch are removed. A failed merge is aborted, and the worktree is kept.
- Task complexity is low/medium/high. low and medium map to claude-sonnet-5.5/medium and high maps to claude-opus-5.5/high. The reviewer uses its task's mapping, and the orchestrator can override.
- The agent loop is extracted from FeaturePlanner into a shared AgentConversation instead of being duplicated.

## Out of scope

- Changes to GenericLibs.Net (LLMLib/CopilotLib), including enabling Copilot built-in tools.
- OS-level sandboxing of run_command (containers, restricted users); commands are confined only by cwd and the git denylist.
- App-side cross-checking of the commands the implementer reports, and automatic build/test execution by the harness.
- Pushing branches, opening pull requests, or any remote git operation.
- Implementing several plans (e.g. all plans of a multi-repository planning session) in one run.
- Persisting run timelines across app restarts (only the worktree state is resumable).
- A cost budget or spending limit per run.
- Implementation support in the TUI.
- A front-end unit test framework (the client is validated with `npm run build` and manual tests).

## Further considerations

1. run_command can still change files outside the worktree or reach the network through arbitrary programs. Consider an optional 'confirm commands' mode or an allowlist later if this matters.
2. Worktrees duplicate the repo's working files, and each one needs its own dotnet restore or npm install, so disk use and the first build time grow with parallel runs. Consider a cleanup action for abandoned worktrees in the Runs tab.
3. Parallel implementers share one build output directory. Concurrent `dotnet build`/`npm` commands in the same worktree can collide, so the prompts could ask implementers to serialize builds, or the runner could hold a per-worktree build lock in run_command.
4. Since verification is agent-only, a future option could have the harness run each task's acceptance-test howToRun commands and attach the real output to the reviewer prompt.
5. Plans saved before this feature have no complexity and default to medium. A one-off 'estimate complexity' action could refine them.
6. The merge targets whatever branch is checked out in the original repo at approval time. Consider showing that branch name in the final review card so the user can confirm it.
