# Plan: Enforce phase order when starting tasks

Repository: `D:\dev\CodeAssistant`

## TL;DR

Add a phase-order guard to the orchestrator's spawn_implementer tool. A task is refused while any task of an earlier phase is not Done or Skipped, including during feedback rounds and in mixed batches. The plan validator now rejects dependsOn links pointing to a later phase and parallelWith links across phases, so new plans can always finish. The orchestrator and planner prompts and the README describe the rule. Focused tests cover the guard and the validator.

## Findings

- Tasks are only started by the orchestrator through OrchestratorTools.SpawnImplementerAsync (spawn_implementer). The web UI only starts whole runs; users never start individual tasks.
- SpawnImplementerAsync already gathers rejection reasons (unknown or duplicate task, running, awaiting review, Done outside a feedback round, Skipped, unfinished dependsOn, missing parallelWith) under the _transition semaphore. It returns 'Rejected:\n- ...' without spawning anything. There is no phase check today.
- FeaturePlan.Phases is ordered; tasks have Status Todo/InProgress/Done/Failed/Skipped. A Done task reopened in a feedback round becomes InProgress when it is spawned.
- FeaturePlanValidator checks that dependsOn/parallelWith ids exist (OrdinalIgnoreCase) but not their phases. It runs only from PlannerInteractionTools.SubmitPlan, so it affects new plans and revisions only.
- ImplementationGitFixture builds single-phase plans only (a cached template keyed by the serialized plan). Many tests call new ImplementationGitFixture() with no arguments, so a second params constructor would be ambiguous; a static factory is needed.
- The orchestrator system prompt says 'Use spawn_implementer in dependency order'. README lines 50-56 describe the run rules. Planner.System.md lists the plan rules.

## Acceptance criteria

### AC-01

Given a plan where a task of an earlier phase is Todo, InProgress, Failed or awaiting review, when the orchestrator calls spawn_implementer for a task of a later phase, then the call returns 'Rejected:' naming the unfinished earlier task(s), no implementer starts, and no status changes.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Integration | Spawn_RejectsTaskWhileEarlierPhaseUnfinished: T2 (phase 2) is spawned while T1 (phase 1) is Todo, then Failed. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~OrchestratorToolsTests.Spawn_RejectsTaskWhileEarlierPhaseUnfinished" | Both calls return a result starting with 'Rejected:' and containing 'T1'; the fake runner records no implementer call; T2 stays Todo. |

### AC-02

Given every task of earlier phases is Done or Skipped, when the orchestrator spawns a task of a later phase, then it is accepted and the implementer runs.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Integration | Spawn_AllowsTaskOnceEarlierPhaseDoneOrSkipped theory with T1 Done, then Skipped. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~OrchestratorToolsTests.Spawn_AllowsTaskOnceEarlierPhaseDoneOrSkipped" | For both statuses the result contains 'T2: completed'. |

### AC-03

Given a feedback round where an earlier-phase task was reopened and not yet approved, when the orchestrator spawns a later-phase task, then it is rejected; once the reopened task is approved again, the later-phase task is accepted.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Integration | Spawn_FeedbackRoundReopenedEarlierTaskBlocksLaterPhase. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~OrchestratorToolsTests.Spawn_FeedbackRoundReopenedEarlierTaskBlocksLaterPhase" | T2 spawn is rejected naming T1 while T1 awaits review; after T1 is approved, T2 spawn returns 'T2: completed'. |

### AC-04

Given a single spawn_implementer call selecting an earlier-phase task and a later-phase task (for example an older plan with a cross-phase parallelWith link), when the call is made, then it is rejected because the earlier task is not finished, and no implementer starts.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-04.1 | Integration | Spawn_RejectsMixedPhaseBatchWithReopenedEarlierTask. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~OrchestratorToolsTests.Spawn_RejectsMixedPhaseBatchWithReopenedEarlierTask" | The result starts with 'Rejected:' and names T1; the fake runner records no implementer call. |

### AC-05

Given a plan submitted by the planner, when a task dependsOn a task of a later phase or is parallelWith a task of another phase, then validation returns an error naming both tasks; links to the same or earlier phases stay valid.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-05.1 | Unit | FeaturePlanValidatorTests covering the valid baseline, earlier-phase dependsOn, same-phase parallelWith, later-phase dependsOn and cross-phase parallelWith. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~FeaturePlanValidatorTests" | Valid cases return no errors; the two invalid cases each return an error mentioning both task ids. |

### AC-06

Given the orchestrator and planner prompts and the README, when they are read, then they describe that phases run in order (earlier tasks Done or Skipped first, also during feedback) and the cross-phase link restrictions, and all prompts still render without unresolved placeholders.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-06.1 | Unit | Prompt rendering tests still pass after the prompt edits. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~PromptLibraryTests\|FullyQualifiedName~PlannerPromptsTests" | All tests pass; no rendered prompt contains '{{'. |
| AT-06.2 | Manual | Read Implementation.Orchestrator.System.md, Planner.System.md and README.md. | Open the three files and look for the phase-order rule. | Each file states the phase-order rule; the planner prompt and README also state the dependsOn/parallelWith phase restrictions. |

## Relevant files

- `CodeAssistant.Lib/Tools/OrchestratorTools.cs` (modify) — spawn_implementer validation: add the phase-order guard.
- `CodeAssistant.Lib/Validation/FeaturePlanValidator.cs` (modify) — Reject later-phase dependsOn and cross-phase parallelWith.
- `CodeAssistant.Lib/Prompts/Implementation.Orchestrator.System.md` (modify) — Tell the orchestrator about the phase rule.
- `CodeAssistant.Lib/Prompts/Planner.System.md` (modify) — Tell the planner about phase ordering and link restrictions.
- `README.md` (modify) — Document the run and plan rules.
- `CodeAssistant.WebApp.Tests/ImplementationGitFixture.cs` (modify) — Add a WithPhases factory for multi-phase plans.
- `CodeAssistant.WebApp.Tests/OrchestratorToolsTests.cs` (modify) — Phase-order enforcement tests.
- `CodeAssistant.WebApp.Tests/FeaturePlanValidatorTests.cs` (create) — Validator tests for cross-phase links.
- `CodeAssistant.WebApp.Tests/OrchestratorToolsTestSupport.cs` (reference) — CreateAsync, FakeRunner and Task1/Task2 helpers used by the new tests.
- `CodeAssistant.Lib/Models/FeaturePlan.cs` (reference) — PlanPhase/PlanTask model.
- `CodeAssistant.Lib/Tools/PlannerInteractionTools.cs` (reference) — submit_plan calls FeaturePlanValidator.

## Decisions

- An earlier phase is finished once every one of its tasks is Done or Skipped (same rule as dependsOn).
- The rule also applies in feedback rounds: an earlier-phase task reopened (InProgress, Failed, or awaiting review) blocks spawning later-phase tasks until it is Done or Skipped again. Tasks that aren't reopened stay Done.
- Inside one spawn_implementer batch, an earlier-phase task that is also selected counts as unfinished. This stops a reopened Done task from being spawned together with a later-phase task.
- Enforcement is server-side in SpawnImplementerAsync, which returns a 'Rejected:' message naming the blocking tasks and their phase; no implementer starts.
- FeaturePlanValidator rejects dependsOn links pointing to a task in a later phase, and parallelWith links between tasks of different phases. Saved plans aren't re-validated when a run starts or resumes.
- No UI change: the web app doesn't let users start individual tasks.

## Out of scope

- UI changes: users don't start individual tasks, and phases aren't shown as gates in the web app.
- Re-validating already-saved plans when a run starts or resumes.
- Changing the dependsOn, parallelWith, retry or skip semantics beyond the phase rule.
- TUI changes.

## Further considerations

1. Older saved plans with a cross-phase parallelWith or a dependsOn pointing to a later phase can get stuck at run time. A later improvement could check plans when a run starts and warn the user.
2. The web app could show locked phases visually in the run's task list.
