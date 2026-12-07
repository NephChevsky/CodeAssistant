# Plan: Hide Implement button on finished plans

Repository: `D:\dev\CodeAssistant`

## TL;DR

Finished plans (all tasks Done or Skipped, no worktree) no longer show the Implement / Resume implementation button in the Plans tab, and the hub's StartImplementation rejects them with a clear error. The existing finished rule moves into one shared helper in PlanLibrary, so the list flag and the server check stay identical.

## Findings

- PlansView.tsx renders the Implement / Resume implementation button in `plans-detail-toolbar` when `selectedPlan` exists, disabled when `!connected || !selectedPlan.hasTasks`. The toolbar renders when `selectedPlan || hasCosts`.
- PlanSummary.finished is computed in PlanLibrary.Summarize (line 123): `worktreePath is null && tasks.Count > 0 && tasks.All(Done or Skipped)`. The 'Show finished plans' switch already uses it.
- AssistantHub.StartImplementation (line 97) only rejects invalid file names, unknown repositories and plans without tasks. PlanDocument already exposes Plan and WorktreePath, so the hub can apply the same rule.
- RunsView.resume also calls StartImplementation, but only for runs with worktrees, which are never finished.
- Frontend tests: ClientApp/tests/plans.test.mjs (node:test, `npm test`) has `finishedRepositories`, `loadPlansView`, `planButton`, `find` helpers. Backend: AssistantHubRunTests.Start_ValidatesRepositoryPlanAndDuplicate builds plans in a temp repo; PlanLibraryTests covers Finished.

## Acceptance criteria

### AC-01

Given a finished plan is selected in the Plans tab (with 'Show finished plans' on), when its details render, then no Implement or Resume implementation button is shown; the Costs button remains if the plan has costs, and an empty toolbar is not rendered.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Unit | plans.test.mjs: open 'Done plan' from finishedRepositories and look for the Implement / Resume implementation buttons and the detail toolbar. | cd CodeAssistant.WebApp/ClientApp && node --test tests/plans.test.mjs | Neither button is found and no plans-detail-toolbar is rendered; the test passes. |
| AT-01.2 | Manual | Run the web app, open the Plans tab, turn on 'Show finished plans', select a finished plan. | dotnet run --project CodeAssistant.WebApp, open http://localhost:5080, Plans tab. | No Implement button is visible for the finished plan; it is visible for unfinished plans. |

### AC-02

Given a finished plan, when StartImplementation is invoked for it, then the hub throws HubException 'Plan is already finished.' and no run is started.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Unit | AssistantHubRunTests: invoke StartImplementation on a plan whose tasks are Done and Skipped. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~AssistantHubRunTests" | HubException with message 'Plan is already finished.' and the registry has no runs. |

### AC-03

Given an unfinished plan (tasks remaining, or a worktree exists), when it is selected, then the Implement / Resume implementation button is still shown and starting it still works; the finished flag in the plan list is unchanged.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Unit | Existing plans.test.mjs tests ('starts implementation and navigates', 'shows worktree state') plus the new test asserting 'Open plan' shows Implement. | cd CodeAssistant.WebApp/ClientApp && npm test | All plans view tests pass. |
| AT-03.2 | Unit | Existing AssistantHubRunTests start tests and PlanLibraryTests finished tests keep passing with the shared helper. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~AssistantHubRunTests\|FullyQualifiedName~PlanLibraryTests" | All tests pass. |

## Relevant files

- `CodeAssistant.WebApp/ClientApp/src/views/PlansView.tsx` (modify) — Hide the Implement button for finished plans.
- `CodeAssistant.WebApp/ClientApp/tests/plans.test.mjs` (modify) — Frontend test for the hidden button.
- `CodeAssistant.WebApp/Services/PlanLibrary.cs` (modify) — Extract shared IsFinished rule.
- `CodeAssistant.WebApp/Hubs/AssistantHub.cs` (modify) — Reject StartImplementation for finished plans.
- `CodeAssistant.WebApp.Tests/AssistantHubRunTests.cs` (modify) — Hub rejection test.
- `README.md` (modify) — Document the behaviour.
- `CodeAssistant.WebApp/ClientApp/src/types.ts` (reference) — PlanSummary.finished type.
- `CodeAssistant.WebApp.Tests/PlanLibraryTests.cs` (reference) — Existing finished-flag tests guarding the refactor.

## Decisions

- Hide the button (not disable it) when the selected plan is finished; no replacement note.
- The server also rejects StartImplementation for finished plans with HubException 'Plan is already finished.'.
- The finished rule is extracted into a public static helper `PlanLibrary.IsFinished(FeaturePlan? plan, string? worktreePath)` reused by Summarize and the hub.
- The Costs button stays visible for finished plans with costs, and the details toolbar is not rendered when it would be empty.
- The client uses `selectedPlan.finished` from ListPlans, matching the existing switch.

## Out of scope

- Changing the definition of a finished plan.
- Showing a replacement note or badge in place of the button.
- Changes to the Runs tab resume flow.

## Further considerations

1. A plan could become finished while it is selected, without a list refresh. The button then shows until the next refresh, and the server check covers that window.
