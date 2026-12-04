# Plan: Automatically start the run report at final review

Repository: `D:\dev\CodeAssistant`

## TL;DR

Change the run report from on demand to automatic. When an implementation run reaches its first final review, the web app's run service starts the Reporter in the background right after the `finalReview` event: `reportStarted` comes first, then `report` or `reportFailed`. Approve and Request changes stay blocked until the report finishes, as they do today. Final reviews that come back after a change request do not start a new report. The manual Generate/Regenerate report button, the `GenerateRunReport` hub method and the public `ImplementationRun.GenerateReport` are removed. The library's report callback (`RunReview.GenerateReportAsync`) and the reporter itself do not change. Tests and the README are updated.

## Findings

- `ImplementationRunner.OrchestrateAsync` (Lib) passes a `GenerateReportAsync` callback in `RunReview` for every final-review round. Nothing calls it automatically; the web app starts it only through `ImplementationRun.GenerateReport()`, called by `AssistantHub.GenerateRunReport` from the UI button.
- `ImplementationRun.GenerateReport()` adds `reportStarted`, sets `_reportGenerating`, and runs `GenerateReportAsync(generator, _cancellation.Token)` in `_report`. That background method adds `report` (shortened Markdown) or `reportFailed`, then clears `_reportGenerating`. `Review()` is refused while a report is running. `DisposeCoreAsync` waits for `_report`.
- `ImplementationRun.ReviewRunAsync` adds the `finalReview` event under `_gate`, using `AppendLocked`. That call returns false when the event budget stops the run.
- The reporter needs the run worktree and must run before the merge. Its costs are saved with the run before the final commit.
- `RunsView.tsx` builds the button (`generateButton`) and passes it to `ReviewCard` as `extraActions`, with `disabled={generating}`. `generating` comes from the last report-related event, or from `summary.reportGenerating` when the run is replayed. `extraActions` is used only there.
- Tests for the manual flow: `ImplementationRunTests` (GenerateReport_* and Dispose_CancelsTheReportWithoutAppendingEvents) and `AssistantHubRunTests` (GenerateRunReport_RoutesToTheRun, UnknownRunsAreRejected). The Lib reporter tests in `ImplementationRunnerAgentTests` call the callback directly and are not affected.
- The TUI does not run implementations.
- The README "Run report" section describes the Generate report button and regeneration.

## Acceptance criteria

### AC-01

Given a run with a report generator, when its first final review appears, then a `reportStarted` event follows `finalReview` without any user action, the generator runs, and a `report` event (or `reportFailed`) follows.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Unit | ImplementationRunTests.FirstFinalReview_StartsReportAutomatically_AndBlocksReviewUntilDone | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ImplementationRunTests.FirstFinalReview_StartsReportAutomatically" | Passes; the events are finalReview, reportStarted, report, reviewed, and the report payload holds the verdict, the truncated Markdown and the file path. |
| AT-01.2 | Integration | AssistantHubRunTests.FinalReview_StartsReportAutomatically drives a run through the hub to final review without calling any report method. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~AssistantHubRunTests.FinalReview_StartsReportAutomatically" | Passes; reportStarted and report reach the client, and approving finishes the run. |

### AC-02

Given the automatic report is running, when the user approves or requests changes, then the server refuses with "A report is being generated."; given the report fails, then a `reportFailed` event appears and review is accepted again.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Unit | The blocking assertions in FirstFinalReview_StartsReportAutomatically_AndBlocksReviewUntilDone, plus AutomaticReportFailure_EmitsReportFailed_AndUnblocksReview. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ImplementationRunTests.FirstFinalReview_StartsReportAutomatically\|FullyQualifiedName~ImplementationRunTests.AutomaticReportFailure" | Both pass; Review throws while the report runs, and after a failure Review(false, ...) completes the pending review. |

### AC-03

Given a run whose first final review already started a report, when changes are requested and a later final review appears, then no new report starts and the generator is not called again.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Unit | ImplementationRunTests.LaterFinalReview_DoesNotStartAnotherReport | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ImplementationRunTests.LaterFinalReview_DoesNotStartAnotherReport" | Passes; the generator is called once and the events are finalReview, reportStarted, report, reviewed, finalReview. |

### AC-04

Given the web app, when a client looks for a way to start a report by hand, then no such hub method or UI button exists, and a final review without a generator shows no report events and raises no error.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-04.1 | Unit | ImplementationRunTests.FinalReviewWithoutGenerator_StartsNoReport, plus UnknownRunsAreRejected without GenerateRunReport. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ImplementationRunTests.FinalReviewWithoutGenerator\|FullyQualifiedName~AssistantHubRunTests.UnknownRunsAreRejected" | Both pass; the only event is finalReview and ReportGenerating is false. |
| AT-04.2 | Manual | Search the sources for the removed entry points. | Search for 'GenerateRunReport\|GenerateReport\(' in **/*.{cs,ts,tsx}, excluding ClientApp/dist. | No matches. |

### AC-05

Given an automatic report is running, when the run is disposed or cancelled, then the report's token is cancelled, no `report` or `reportFailed` event is added, and ReportGenerating ends false.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-05.1 | Unit | ImplementationRunTests.Dispose_CancelsTheReportWithoutAppendingEvents (now without a manual start) | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ImplementationRunTests.Dispose_CancelsTheReport" | Passes; the events are finalReview, reportStarted and the report token is cancelled. |

### AC-06

Given the Runs view shows a final review whose report is generating, then the card has no Generate or Regenerate report button, the timeline shows "Generating report…", and approval stays disabled until the report finishes.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-06.1 | Unit | New runs.test.mjs test that renders a finalReview followed by reportStarted. | cd CodeAssistant.WebApp/ClientApp && npm test | Passes; no button text contains 'Generate report' or 'Regenerate report', and 'Generating report…' is shown. |
| AT-06.2 | Manual | Run a small plan to final review in the web app. | dotnet run --project CodeAssistant.WebApp; start a run in Runs and wait for the final review card. | The report starts by itself. Approve and merge and Request changes are disabled until the report card appears (or the report fails). There is no report button. After Request changes, the next final review starts no report. |

### AC-07

Given the README, when a reader opens the Run report section, then it describes the automatic report at the first final review, with no manual button and no regeneration.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-07.1 | Manual | Read README.md, section 'Run report'. | Open README.md and read the '### Run report' section. | It says the report starts automatically at the first final review, blocks approval while running, is not regenerated on later reviews and is not produced for stopped, failed or cancelled runs; it no longer mentions a Generate report button. |

## Relevant files

- `CodeAssistant.WebApp/Services/ImplementationRun.cs` (modify) — Starts the report automatically at the first final review; the public GenerateReport is removed.
- `CodeAssistant.WebApp/Hubs/AssistantHub.cs` (modify) — Removes the GenerateRunReport hub method and updates the doc comment.
- `CodeAssistant.WebApp/ClientApp/src/views/RunsView.tsx` (modify) — Removes the report button and keeps approval disabled while the report runs.
- `CodeAssistant.WebApp/ClientApp/src/components/ReviewCard.tsx` (modify) — Removes the now unused extraActions prop.
- `CodeAssistant.WebApp.Tests/ImplementationRunTests.cs` (modify) — Tests the automatic start, the single report per run, the failure case, the missing-generator case and dispose.
- `CodeAssistant.WebApp.Tests/AssistantHubRunTests.cs` (modify) — Hub-level test of the automatic report; drops GenerateRunReport.
- `CodeAssistant.WebApp/ClientApp/tests/runs.test.mjs` (modify) — Front-end test that the final-review card has no report button.
- `README.md` (modify) — Documents the automatic report.
- `CodeAssistant.Lib/Implementation/ImplementationRunner.cs` (reference) — Passes the report callback with each final review; unchanged.
- `CodeAssistant.Lib/Implementation/ImplementationModels.cs` (reference) — RunReview.GenerateReportAsync and RunReport; unchanged.
- `CodeAssistant.Lib/Implementation/SubAgentRunner.cs` (reference) — The reporter implementation; unchanged.

## Decisions

- The report starts automatically at the run's first final review, before approval, so its verdict can inform the merge decision and it still has the worktree.
- Final reviews after a change request do not start a new report.
- The manual Generate/Regenerate report button, the `GenerateRunReport` hub method and the public `ImplementationRun.GenerateReport()` are removed.
- Stopped, failed and cancelled runs get no report.
- Always on, with no setting to turn it off.
- The automatic start lives in `ImplementationRun.ReviewRunAsync` (web app), tracked by a per-run flag `_reportStarted`. The library delegate stays as it is, so the Lib runner and the reporter do not change.
- A resumed run is a new `ImplementationRun`, so its first final review gets a report again.
- Approve and Request changes stay disabled while the report is running; a failed report unblocks them and there is no retry.
- A final review without a generator shows no report and raises no error.
- The unused `extraActions` prop of `ReviewCard` is removed together with the button.

## Out of scope

- Reports for stopped, failed or cancelled runs.
- A setting to turn automatic reports off.
- Automatic reports at final reviews after a change request, and any manual regeneration.
- Sending the report to the orchestrator or acting on its verdict automatically.
- Changes to the Reporter agent, its prompts, tools or report file format.
- The TUI, which does not run implementations.

## Further considerations

1. Each run that reaches final review now always pays for one Reporter session (claude-opus-5.5, high effort), and approval waits several minutes for it. A setting to turn it off could be added later if this becomes costly.
2. If the automatic report fails, it cannot be retried in the UI because the button is removed. The user can still approve or request changes.
