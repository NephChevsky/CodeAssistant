# Plan: Hide finished plans in the Plans tab

Repository: `D:\dev\CodeAssistant`

## TL;DR

Each plan summary gets a server-computed `finished` flag: the plan has at least one task, every task is Done or Skipped, and it has no implementation worktree. The Plans tab sidebar gets a 'Show finished plans (n)' checkbox next to Refresh. It is unchecked on every page load, and while it is unchecked finished plans are hidden from the list. Repositories left with no visible plans are hidden, and the selected plan's details stay open even if its entry is hidden.

## Findings

- The Plans tab sidebar is rendered by `ClientApp/src/views/PlansView.tsx` (`aside.plans-list`, with one `section.plans-group` per repository and a `.plans-toolbar` holding Refresh).
- `PlanSummary` (`Models/HubModels.cs`, mirrored in `src/types.ts`) has `TaskCount`, `DoneCount`, `HasTasks` and `InWorktree`, but no finished state. `DoneCount` counts only Done tasks, so Skipped tasks cannot be derived on the client.
- `PlanLibrary.Summarize` (`Services/PlanLibrary.cs`) builds every `PlanSummary` from the plan JSON, taking the worktree copy first; `InWorktree` is true when a valid worktree plan exists. `new PlanSummary(` is called only there.
- PlansView stays mounted across tabs (App.tsx), so React state keeps the checkbox while switching tabs but resets it on reload.
- Frontend tests run with `npm test` (`node --test tests/`) in `CodeAssistant.WebApp/ClientApp`, using `tests/harness.mjs`; PlansView is covered in `tests/plans.test.mjs`. Backend `PlanLibrary` tests are xUnit tests in `CodeAssistant.WebApp.Tests/PlanLibraryTests.cs`.

## Acceptance criteria

### AC-01

Given saved plans, when ListPlans runs, then a plan is reported finished only if it has at least one task, all of its tasks are Done or Skipped, and it has no implementation worktree. Plans with open tasks, no tasks or invalid JSON, or a worktree are not finished.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Unit | PlanLibraryTests cover an all-Done/Skipped plan (finished), a plan with an open task and a markdown-only plan (not finished), and a finished plan that has a valid worktree plan (not finished). | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~PlanLibraryTests" | All PlanLibraryTests pass, including the new Finished assertions. |

### AC-02

Given some finished plans, when the Plans tab loads, then finished plans are hidden, repositories with only finished plans are not shown, and an unchecked 'Show finished plans (n)' checkbox shows the finished count.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Unit | PlansView test with mixed finished/unfinished plans checks hidden buttons, hidden repository heading, and the unchecked checkbox label with its count. | cd CodeAssistant.WebApp/ClientApp; node --test tests/plans.test.mjs | Test passes. |

### AC-03

Given finished plans are hidden, when the user checks 'Show finished plans', then finished plans and their repositories appear in the list; unchecking hides them again. The state is kept across tab switches but starts unchecked after a page reload.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Unit | PlansView test toggles the checkbox via onChange and asserts that finished plans appear and disappear. | cd CodeAssistant.WebApp/ClientApp; node --test tests/plans.test.mjs | Test passes. |
| AT-03.2 | Manual | Run the WebApp, open Plans, check the box, switch to Runs and back, then reload the page. | dotnet run --project CodeAssistant.WebApp, then use the browser at http://localhost:5173/plans | The checkbox stays checked after switching tabs and is unchecked after the reload, with finished plans hidden. |

### AC-04

Given a finished plan is selected, when it gets hidden (unchecking the box or after Refresh), then its details remain displayed on the right while its list entry is hidden.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-04.1 | Unit | PlansView test selects a finished plan with the box checked, unchecks it, and asserts the button is gone while the Markdown detail still shows the document. | cd CodeAssistant.WebApp/ClientApp; node --test tests/plans.test.mjs | Test passes. |

### AC-05

Given every plan is finished, when the list is shown with the box unchecked, then it shows 'All plans are finished.'. Given no plan is finished, then no checkbox is shown.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-05.1 | Unit | PlansView tests for an all-finished list (hint shown, no 'No plans found') and a list with no finished plans (no checkbox). | cd CodeAssistant.WebApp/ClientApp; node --test tests/plans.test.mjs | Tests pass. |

### AC-06

Given the change, when all test suites and the frontend build run, then they pass and the README describes the finished-plans toggle.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-06.1 | Integration | Run the full backend and frontend suites and the frontend build. | dotnet test (repository root); cd CodeAssistant.WebApp/ClientApp; npm test; npm run build | All tests pass and the build succeeds; README Web app section mentions 'Show finished plans'. |

## Relevant files

- `CodeAssistant.WebApp/Models/HubModels.cs` (modify) — Add Finished to the PlanSummary record.
- `CodeAssistant.WebApp/Services/PlanLibrary.cs` (modify) — Compute Finished in Summarize.
- `CodeAssistant.WebApp.Tests/PlanLibraryTests.cs` (modify) — Unit tests for the Finished flag.
- `CodeAssistant.WebApp/ClientApp/src/types.ts` (modify) — Add finished to the client PlanSummary type.
- `CodeAssistant.WebApp/ClientApp/src/views/PlansView.tsx` (modify) — Show finished plans checkbox and list filtering.
- `CodeAssistant.WebApp/ClientApp/src/index.css` (modify) — Toolbar and checkbox styling.
- `CodeAssistant.WebApp/ClientApp/tests/plans.test.mjs` (modify) — Frontend tests for the toggle.
- `CodeAssistant.WebApp/ClientApp/tests/harness.mjs` (reference) — Test harness used by the PlansView tests.
- `README.md` (modify) — Document the Plans tab finished-plans toggle.

## Decisions

- A plan is finished when TaskCount > 0, every task's status is Done or Skipped, and InWorktree is false (user decision).
- Finished plans are hidden behind a 'Show finished plans' checkbox at the top of the list rather than collapsible sections (user decision).
- The checkbox state is plain React state: it starts unchecked on each page load, is not saved, and survives tab switches (user decision).
- `Finished` is computed on the server as a new optional record parameter `bool Finished = false`, so the existing `DoneCount` and the 'done/total' meta text stay unchanged.
- Plans without tasks or without a valid .plan.json are never finished, so they stay visible.
- While the checkbox is unchecked, a repository whose plans are all finished is not rendered.
- The checkbox label shows the number of finished plans; the checkbox is not rendered when no plan is finished.
- When plans exist but all are hidden, the list shows the hint 'All plans are finished.' instead of 'No plans found in DevFolder repositories.'.
- If the selected plan is hidden, the detail pane keeps showing it; only its list entry is hidden.

## Out of scope

- Remembering the checkbox state across page reloads.
- Changing the 'done/total' meta text or counting Skipped tasks in DoneCount.
- Hiding finished runs in the Runs tab or any TUI change.
- Archiving, moving or deleting finished plan files.

## Further considerations

1. A small 'finished' marker on finished plans shown while the checkbox is checked could make them easier to tell apart.
2. If saving the choice across reloads is wanted later, the checkbox state could be stored in the browser like the model settings.
