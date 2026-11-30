# Plan: Persist planning and implementation costs

Repository: `D:\dev\CodeAssistant`

## TL;DR

Add an app-owned `costs` section to the `.plan.json`. For planning, it records the cost of each phase (Discovery, Alignment, Design, Refinement); a feedback or revision round is added to the cost of its phase. When one session plans several repositories, each plan gets the full cost, flagged as shared. For implementation, it records one entry per run, and each run lists every orchestrator, implementer and reviewer session (agent id, role, task ids, model, reasoning effort, cost). The planner and implementation runner already receive the cumulative cost of each session. A new `PlanningCostTracker` and an extended `RunCostTracker` record those values in the plan JSON. The cost section is hidden from the agents: it is removed from the submit_plan schema and from the orchestrator prompt. The merge check ignores it, and it is saved before the final commit so the worktree stays clean. The Plans tab shows each plan's total in the list and the full breakdown in the plan detail.

## Findings

- `FeaturePlan` (CodeAssistant.Lib/Models/FeaturePlan.cs) is both the persisted `.plan.json` model (serialized by `FeaturePlanJson`, camelCase, string enums) and the `submit_plan` tool parameter. Its JSON schema is built from `FeaturePlanJson.Options`, so a new property would be visible to the agent unless it is removed for the tools.
- `AgentConversation` forwards `LLMUsageUpdate(ResponseCost, SessionCost)`, where SessionCost is the cumulative cost of the session. `FeaturePlanner` uses one session for all phases and announces each phase through `interaction.OnPhaseChanged` (in `RunPhaseAsync` and before Design and Refinement). It writes one `.plan.json` per plan after approval.
- `RunCostTracker` already keeps the latest cumulative cost for each session key ('orchestrator', 'impl-N', 'review-N') and sends the run total to `IImplementationInteraction.OnUsage`. `SubAgentRunner` and `ImplementationRunner` create the sessions and call `OnAgentStarted(AgentInfo)` with the role, task ids, model and reasoning effort.
- `ImplementationWorkspace.WritePlanAsync` rewrites the worktree plan JSON atomically under `_gate`, from `SetStatusAsync`. The JSON is committed with approved, failed and skipped tasks and by 'Finalize plan statuses' just before the merge. After the merge, the worktree is removed only when it has no uncommitted changes, so costs must be written before the final commit.
- `ImplementationWorkspace.NormalizePlan` makes the merge check ignore task-status differences only, so cost differences would currently block a merge. The orchestrator start prompt embeds `FeaturePlanJson.Serialize(workspace.Plan)`.
- A resumed run reads the worktree plan JSON (`OpenAsync`), so cost entries saved there survive a stopped run or an app restart.
- `PlanLibrary` loads the worktree JSON first, then the original, and returns `PlanSummary` (list) and `PlanDocument` (detail) to `PlansView.tsx`, which renders `Markdown` and `PlanTasks`. Client tests run with `node --test` and a harness (`tests/harness.mjs`) that stubs the components each view imports.

## Acceptance criteria

### AC-01

Given a planning session with usage updates, when the plan is approved and saved, then its .plan.json contains costs.planning with one entry per phase (Discovery, Alignment, Design, Refinement), the cost of each feedback or revision round added to its phase, and a Total equal to the sum. The .plan.md is unchanged.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Unit | Scripted planner session emitting cumulative usage, with one Discovery feedback round. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~FeaturePlannerTests | The saved JSON phase costs match the deltas reported in each phase, Total equals their sum, and the markdown contains no cost. |

### AC-02

Given multi-repository planning that produces two plans, when they are saved, then each .plan.json contains the full planning cost with Shared = true and SharedWith listing the other repository root.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Unit | Scripted multi-repository planning across two temporary git repositories. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~FeaturePlannerTests | Both files have the same planning Total, Shared is true, and SharedWith contains the other repository's root. |

### AC-03

Given the planner and orchestrator agents, then the submit_plan schema has no costs property, costs submitted by an agent are discarded, and the orchestrator start prompt contains no cost data.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Unit | Inspect the submit_plan JsonSchema and submit a plan that includes costs. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~FeaturePlannerTests | The schema has no 'costs' property, and the saved costs come only from the tracker. |
| AT-03.2 | Unit | Check the orchestrator start prompt in the scripted implementation run. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationRunnerTests | The prompt does not contain 'costs'. |

### AC-04

Given an implementation run that completes and merges, then the merged .plan.json contains a costs.implementation run entry with Outcome completed, FinishedAt, a Total, and one session per orchestrator, implementer and reviewer (agent id, role, task ids, model, reasoning effort, cost). The worktree is still removed because it is clean.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-04.1 | Unit | Scripted run with usage updates per role, then a merge. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationRunnerTests | HEAD:Plans/feature.plan.json has 1 run with 5 sessions and the expected costs and metadata, Total is their sum, the worktree directory is gone, and git status is clean. |

### AC-05

Given a run that stops (or fails or is cancelled), then its costs and outcome are saved in the worktree plan JSON. When the plan is later resumed, a new run entry is appended and the earlier ones are kept.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-05.1 | Unit | Non-completing scripted run that ends with stop_run. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationRunnerTests | The worktree plan JSON has one run with Outcome 'stopped' and the session costs. |
| AT-05.2 | Unit | Open the workspace, attach and save costs, then reopen it as a resume and attach again. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationWorkspaceTests | The plan has 2 implementation runs, and the first one is unchanged. |

### AC-06

Given an original plan JSON that differs from the captured plan only in costs, when the run merges, then the merge is not blocked.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-06.1 | Unit | Workspace merge with a cost-only edit to the original plan JSON. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~ImplementationWorkspaceTests | MergeAsync succeeds. |

### AC-07

Given plans with and without cost data, when the Plans tab lists them, then plans with costs show their total in US dollars and plans without costs load normally without a cost.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-07.1 | Unit | PlanLibrary summaries for plans with costs, without costs, and with a worktree copy. | dotnet test CodeAssistant.WebApp.Tests --filter FullyQualifiedName~PlanLibraryTests | TotalCost equals planning plus run totals (from the worktree copy when present), and is null when there are no costs; tasks still load. |
| AT-07.2 | Unit | PlansView list item rendering. | cd CodeAssistant.WebApp/ClientApp && node --test tests/ | The list item meta includes '$x.xxxx' only when totalCost is set. |

### AC-08

Given a plan with cost data, when it is opened in the Plans tab, then the detail shows the planning phase costs (with the shared note when applicable) and each implementation run with its outcome, total, per-role subtotals and per-session rows.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-08.1 | Unit | Render the PlanCosts component and the PlansView detail. | cd CodeAssistant.WebApp/ClientApp && node --test tests/ | The markup contains the phases, shared note, run outcomes, role subtotals, session rows and total with 4 decimals, and nothing renders for null costs. |
| AT-08.2 | Manual | Plan a feature in the web app, implement it, then open the plan in the Plans tab. | dotnet run --project CodeAssistant.WebApp; plan a feature, approve it, implement it, then open Plans > the plan. | The list shows the total cost; the detail shows the planning phase costs and the run with its orchestrator, implementer and reviewer sessions. |

## Relevant files

- `CodeAssistant.Lib/Models/PlanCosts.cs` (create) — Persisted cost model and total helper.
- `CodeAssistant.Lib/Models/FeaturePlan.cs` (modify) — Add the Costs property.
- `CodeAssistant.Lib/Models/FeaturePlanJson.cs` (modify) — AgentOptions and SerializeForAgent that remove costs for agents.
- `CodeAssistant.Lib/Planning/PlanningCostTracker.cs` (create) — Per-phase planning cost accumulation.
- `CodeAssistant.Lib/Planning/FeaturePlanner.cs` (modify) — Track phase costs and save them with each plan.
- `CodeAssistant.Lib/Tools/PlannerInteractionTools.cs` (modify) — Use agent options for the tool schemas and discard submitted costs.
- `CodeAssistant.Lib/Agents/AgentConversation.cs` (reference) — Source of the cumulative session cost updates.
- `CodeAssistant.Lib/Implementation/RunCostTracker.cs` (modify) — Per-session entries, outcome and snapshot.
- `CodeAssistant.Lib/Implementation/SubAgentRunner.cs` (modify) — Register implementer and reviewer sessions.
- `CodeAssistant.Lib/Implementation/ImplementationRunner.cs` (modify) — Attach run costs, set the outcome, and save costs before the final commit and on other exits.
- `CodeAssistant.Lib/Implementation/ImplementationWorkspace.cs` (modify) — Write run costs into the plan JSON; the merge normalization ignores costs.
- `CodeAssistant.Lib/Implementation/ImplementationModels.cs` (reference) — AgentRole, AgentInfo and RunState.
- `CodeAssistant.WebApp/Models/HubModels.cs` (modify) — PlanSummary.TotalCost.
- `CodeAssistant.WebApp/Services/PlanLibrary.cs` (modify) — Compute the total cost for plan summaries.
- `CodeAssistant.WebApp/ClientApp/src/types.ts` (modify) — Cost types on FeaturePlan and PlanSummary.
- `CodeAssistant.WebApp/ClientApp/src/components/PlanCosts.tsx` (create) — Cost breakdown display.
- `CodeAssistant.WebApp/ClientApp/src/views/PlansView.tsx` (modify) — Show the total in the list and the breakdown in the detail.
- `CodeAssistant.WebApp/ClientApp/src/index.css` (modify) — Breakdown styles.
- `CodeAssistant.WebApp/ClientApp/src/components/SessionCost.tsx` (reference) — Existing cost formatting convention.
- `CodeAssistant.WebApp/ClientApp/tests/harness.mjs` (modify) — Stub PlanCosts in view tests.
- `CodeAssistant.WebApp/ClientApp/tests/plans.test.mjs` (modify) — PlanCosts and PlansView cost tests.
- `CodeAssistant.WebApp.Tests/FeaturePlannerTests.cs` (create) — Planning cost persistence tests.
- `CodeAssistant.WebApp.Tests/ImplementationRunnerTests.cs` (modify) — Run cost persistence tests.
- `CodeAssistant.WebApp.Tests/ImplementationWorkspaceTests.cs` (modify) — Merge normalization and resume tests.
- `CodeAssistant.WebApp.Tests/PlanLibraryTests.cs` (modify) — TotalCost tests.
- `README.md` (modify) — Document persisted costs.

## Decisions

- Costs are stored in an app-owned `costs` section of the .plan.json: per-phase planning costs, and implementation runs with one entry per agent session (id, role, task ids, model, effort, cost).
- Feedback and revision rounds are added to the cost of their planning phase.
- Multi-repository planning saves the full session cost in each plan, flagged with Shared and SharedWith.
- Resumed runs append a new run entry; earlier entries are never overwritten.
- Everything is shown in the Plans tab: the total in the list and the breakdown in the detail. The Runs tab is unchanged.
- Costs are removed from the agent-facing JSON (tool schemas and orchestrator prompt) through FeaturePlanJson.AgentOptions, and are not written to the .plan.md, which must stay identical for the merge check.
- Implementation costs are written with each plan JSON write and before the final commit; non-merge exits (stopped, merge failed, failed, cancelled) best-effort save them uncommitted in the worktree JSON.
- Amounts are US dollars (AI credits / 100), shown with 4 decimals.

## Out of scope

- Changes to the Runs tab, including showing the saved cost for runs found only on disk (still $0).
- Displaying saved costs in the TUI (TUI planning will still write them to the JSON).
- Cost budgets, limits or alerts.
- Splitting multi-repository planning costs between plans.
- Recovering the cost of sessions interrupted by an app crash beyond the last plan JSON write.

## Further considerations

1. The Runs tab could show saved costs for resumable runs found on disk, using the same PlanCosts.Total helper.
2. Implementation costs are saved at each status change and at the end of the run. If the app crashes in the middle of a long session, the cost since the last write is lost; the cost could be saved periodically instead.
3. After the 'Finalize plan statuses' commit, the run's FinishedAt is the approval time, not the end of the merge.
