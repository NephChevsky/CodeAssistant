# Plan: Run report agent before merge approval

Repository: `D:\dev\CodeAssistant`

## TL;DR

Add a 'Generate report' button to the final-review card of an implementation run. It starts a Reporter agent (claude-opus-5.5, reasoning effort high) that:
- does a full code review of the branch (BaseCommit..HEAD) against the plan and gives a verdict (acceptable / needs changes);
- reads the Copilot session logs of the run's agents and of the planning session to find where agents struggled (missing tools, missing plan information, bad planning);
- reads the CodeAssistant repository (always `<DevFolder>/CodeAssistant`) to suggest concrete improvements for later runs.

The agent has read-only multi-root tools (worktree, codeassistant, session:<id>), run_command (to parse JSONL logs), a branch-wide git_diff, and a submit_report completion tool. The report is shown in the Runs timeline and saved to `<app>/Reports/*.report.md`. Approve and Request changes are disabled while the report generates, and the report is never sent to the orchestrator automatically. To find logs, agent and planning session ids are persisted in the plan costs. Paths are resolved through the new `ILLMService.GetSessionLogDirectory` (LLMLib 0.4.1 / CopilotLib 0.7.1, from the GenericLibs.Net plan).

## Findings

- ImplementationRunner.OrchestrateAsync sets AwaitingFinalReview, computes diffStat, and calls `interaction.ReviewRunAsync(new RunReview(summary, diffStat, workspace.Plan, Branch, WorktreePath))`. Approve saves costs, commits the plan and merges. Reject loops through the orchestrator FinalFeedback prompt.
- WebApp ImplementationRun implements IImplementationInteraction. ReviewRunAsync stores a `_review` TaskCompletionSource and appends a `finalReview` event; `Review(approved, feedback)` resolves it. Events go through AppendLocked and are truncated to MaxEventTextChars (16,000).
- SubAgentRunner (behind the internal ISubAgentRunner seam, faked in OrchestratorToolsTests) shows the agent pattern:
- AgentInfo with an id like `review-N`, `_costs.Register`, and `OnAgentStarted`;
- ReadOnlyRepositoryTools plus WritableRepositoryTools.CreateReviewerTools (run_command, git_diff) plus a completion tool;
- `_llm.CreateSessionAsync(LLMSessionOptions{SystemMessage, Model, ReasoningEffort, Tools})`;
- AgentConversation.AwaitCompletionAsync with reminders.
- RepositorySandbox is single-root and excludes bin/obj/.git/.vs/node_modules by default. The Copilot session logs live under `AppContext.BaseDirectory/Copilot/session-state/<sessionId>/` (events.jsonl), which is inside bin. So session roots need sandboxes without exclusions and a larger MaxFileBytes.
- AgentSessionCost (AgentId, Role, TaskIds, Model, ReasoningEffort, Cost) and PlanningCost store no session id. FeaturePlanner has `session.SessionId` at creation. Costs are hidden from agents and ignored by merge checks.
- GitClient has DiffStatAsync(from, to) and DiffAsync (working tree vs HEAD) but no full from..to patch.
- Prompts:
- Embedded `Prompts/*.md` files (LogicalName `CodeAssistant.Lib.Prompts.*`), extracted with a `.prompts-manifest.json`.
- PromptNames constants, wrappers in Implementation/ImplementationPrompts.cs.
- PromptLibrary.Render substitutes tool-name placeholders; unknown placeholders throw.
- PromptLibraryTests asserts exactly 20 PromptNames constants that match the resources, and renders every implementation prompt.
- ScriptedLLMService is a private class in ImplementationRunnerTests.cs that identifies agent roles by system-prompt substrings, so the reporter system prompt needs a distinctive phrase.
- Frontend: RunsView renders `finalReview` as a ReviewCard with approveLabel 'Approve and merge'. types.ts has the AgentRole union and the RunEvent union. PlanCosts.tsx lists role groups. index.css has `.agent-<role>` colors. `npm run build` runs `tsc && vite build`.
- Package refs: Lib uses LLMLib 0.4.0; WebApp and TUI use CopilotLib 0.7.0. nuget.config maps Neph.GenericLibs.Net.* to D:\dev\GenericLibs.Net\local-nuget-feed.

## Acceptance criteria

### AC-01

Given an implementation run, when agents start, then each AgentSessionCost records its Copilot SessionId. Given planning, when the plan is saved, then Costs.Planning.SessionId is recorded. Older plans without session ids still load.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Unit | The ImplementationRunnerTests and FeaturePlannerTests session-id assertions, and an old-plan JSON round-trip. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ImplementationRunnerTests\|FullyQualifiedName~FeaturePlannerTests" | All tests pass; session ids match the scripted sessions, and the old JSON deserializes with null SessionId. |

### AC-02

Given a run awaiting final review, when the user clicks 'Generate report', then a reportStarted event appears and Approve and Request changes are disabled (UI) and rejected (server) until a report or reportFailed event arrives.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Unit | ImplementationRunTests for GenerateReport: event order, Review blocked while generating, failure unblocks, concurrent and no-review guards. AssistantHubRunTests for GenerateRunReport routing. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ImplementationRunTests\|FullyQualifiedName~AssistantHubRunTests" | All tests pass. |
| AT-02.2 | Manual | Run a small plan to final review in the web app and click 'Generate report'. | dotnet run --project CodeAssistant.WebApp; open Runs, start a run, wait for the final review card, click Generate report. | The button and the Approve and Request changes buttons are disabled, and reporter agent activity appears in the timeline with the reporter color. |

### AC-03

Given the report generator is invoked, then a Reporter agent runs with claude-opus-5.5 and reasoning effort high. It reviews the full branch diff (BaseCommit..HEAD) against the plan and must call submit_report with a verdict of acceptable or needs_changes and a Markdown report. It has no write or merge tools.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Unit | The ImplementationRunnerTests reporter scenario: session options (model and effort), the tool set and the completion. ReporterToolsTests validation. The ImplementationWorkspaceTests BranchDiff test. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ImplementationRunnerTests\|FullyQualifiedName~ReporterToolsTests\|FullyQualifiedName~ImplementationWorkspaceTests" | All tests pass. The reporter session uses claude-opus-5.5/high, its tools contain no write tools, and an invalid verdict is rejected. |

### AC-04

Given a report is submitted, then it is saved as `<app>/Reports/<timestamp>-<planId>-<repo>.report.md` with a header (plan, repository, branch, commits, verdict, model) and the reporter's cost appears under a Reporter role in the run costs.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-04.1 | Unit | The ImplementationRunnerTests reporter scenario with a temp ReportsDirectory. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ImplementationRunnerTests" | The file exists with the expected name pattern, header and Markdown body. The saved costs include a reporter entry. |
| AT-04.2 | Manual | After generating a report in the web app, open the Reports folder. | Open CodeAssistant.WebApp/bin/Debug/net10.0/Reports. | A .report.md file matching the timeline report is present. |

### AC-05

Given the reporter runs, then it can read the worktree, the CodeAssistant repo at <DevFolder>/CodeAssistant (whatever the target repo is), and the Copilot session-state folders of every run agent and of the planning session, including files under bin. It cannot escape these roots. Sessions without logs are listed as unavailable.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-05.1 | Unit | MultiRootReadOnlyToolsTests, plus the ImplementationRunnerTests checks that the session roots come from GetSessionLogDirectory and that the 'logs unavailable' fallback works. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~MultiRootReadOnlyToolsTests\|FullyQualifiedName~ImplementationRunnerTests" | All tests pass. Traversal and unknown roots are rejected, and session roots expose events.jsonl. |
| AT-05.2 | Manual | Generate a report for a run on a repository other than CodeAssistant. | Run a plan on another repository under DevFolder, then generate the report and read it. | The report quotes evidence from the session logs (agent struggles) and proposes improvements referencing CodeAssistant files. |

### AC-06

Given the prompt library, then the three Reporter prompts are embedded, extracted with the manifest, render without unknown placeholders, substitute {{submit_report}}, and are documented in the README.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-06.1 | Unit | PromptLibraryTests: the prompt count is 23, the resources match PromptNames, and every implementation prompt renders. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~PromptLibraryTests" | All tests pass. |

### AC-07

Given a report finishes, then it is shown in the Runs timeline with its verdict, Markdown and saved file path. It is not sent to the orchestrator. The user can then approve and merge, request changes, or regenerate the report.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-07.1 | Manual | Complete a report in the web app, then approve. | dotnet run --project CodeAssistant.WebApp; generate a report at final review; once it is shown, click Approve and merge. | The report card shows the verdict badge, Markdown and file path. The buttons re-enable, 'Regenerate report' is offered, the orchestrator receives no new message, and the merge proceeds. |
| AT-07.2 | Integration | The frontend type-check and build. | cd CodeAssistant.WebApp/ClientApp && npm run build | The build succeeds with no TypeScript errors. |

### AC-08

Given the GenericLibs packages LLMLib 0.4.1 and CopilotLib 0.7.1 in the local feed, then the CodeAssistant solution restores, builds and passes its full test suite.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-08.1 | Integration | Full build and test. | dotnet build && dotnet test | The build succeeds and all tests pass. |

## Relevant files

- `CodeAssistant.Lib/Implementation/ImplementationRunner.cs` (modify) — Pass the report generator in RunReview and attach the orchestrator session id.
- `CodeAssistant.Lib/Implementation/SubAgentRunner.cs` (modify) — Add RunReporterAsync and attach sub-agent session ids.
- `CodeAssistant.Lib/Implementation/ISubAgentRunner.cs` (modify) — Add RunReporterAsync to the seam.
- `CodeAssistant.Lib/Implementation/ImplementationModels.cs` (modify) — AgentRole.Reporter, RunReport, and RunReview.GenerateReportAsync.
- `CodeAssistant.Lib/Implementation/ImplementationOptions.cs` (modify) — Report model, effort, directories and the log size limit.
- `CodeAssistant.Lib/Implementation/RunCostTracker.cs` (modify) — AttachSession.
- `CodeAssistant.Lib/Models/PlanCosts.cs` (modify) — SessionId on agent and planning costs.
- `CodeAssistant.Lib/Planning/PlanningCostTracker.cs` (modify) — Accept the planning session id.
- `CodeAssistant.Lib/Planning/FeaturePlanner.cs` (modify) — Pass session.SessionId to the cost tracker.
- `CodeAssistant.Lib/Implementation/GitClient.cs` (modify) — BranchDiffAsync.
- `CodeAssistant.Lib/Implementation/ImplementationWorkspace.cs` (modify) — BranchDiffAsync over BaseCommit..HEAD.
- `CodeAssistant.Lib/Implementation/ImplementationPrompts.cs` (modify) — Reporter prompt wrappers.
- `CodeAssistant.Lib/Tools/ReadOnlyRepositoryTools.cs` (modify) — Share the helpers with the multi-root tools.
- `CodeAssistant.Lib/Tools/RepositorySandbox.cs` (reference) — Per-root path containment.
- `CodeAssistant.Lib/Tools/WritableRepositoryTools.cs` (modify) — Reuse run_command and add a branch-wide git_diff for the reporter.
- `CodeAssistant.Lib/Tools/ReviewerTools.cs` (reference) — Completion tool pattern.
- `CodeAssistant.Lib/Tools/CommandPolicy.cs` (reference) — Command restrictions applied to the reporter's run_command.
- `CodeAssistant.Lib/Tools/MultiRootReadOnlyTools.cs` (create) — Root-aware read tools.
- `CodeAssistant.Lib/Tools/ReporterTools.cs` (create) — The submit_report tool.
- `CodeAssistant.Lib/Prompts/Implementation.Reporter.System.md` (create) — Reporter system prompt.
- `CodeAssistant.Lib/Prompts/Implementation.Reporter.Task.md` (create) — Reporter task prompt.
- `CodeAssistant.Lib/Prompts/Implementation.Reporter.Reminder.md` (create) — Reporter reminder.
- `CodeAssistant.Lib/Prompts/PromptNames.cs` (modify) — New prompt constants.
- `CodeAssistant.Lib/Prompts/PromptLibrary.cs` (modify) — The submit_report placeholder.
- `CodeAssistant.Lib/CodeAssistant.Lib.csproj` (modify) — LLMLib 0.4.1.
- `CodeAssistant.WebApp/CodeAssistant.WebApp.csproj` (modify) — CopilotLib 0.7.1.
- `CodeAssistant.TUI/CodeAssistant.TUI.csproj` (modify) — CopilotLib 0.7.1.
- `CodeAssistant.WebApp/Services/ImplementationRun.cs` (modify) — Report generation state, events and approval blocking.
- `CodeAssistant.WebApp/Hubs/AssistantHub.cs` (modify) — GenerateRunReport.
- `CodeAssistant.WebApp/Program.cs` (modify) — CodeAssistantRepositoryPath from DevFolder.
- `CodeAssistant.WebApp/ClientApp/src/types.ts` (modify) — The reporter role, report events and sessionId fields.
- `CodeAssistant.WebApp/ClientApp/src/components/ReviewCard.tsx` (modify) — The disabled prop and extra actions.
- `CodeAssistant.WebApp/ClientApp/src/views/RunsView.tsx` (modify) — The Generate report button and the report card.
- `CodeAssistant.WebApp/ClientApp/src/components/PlanCosts.tsx` (modify) — The Reporter cost group.
- `CodeAssistant.WebApp/ClientApp/src/index.css` (modify) — Reporter color and verdict badges.
- `CodeAssistant.WebApp.Tests/ImplementationRunnerTests.cs` (modify) — Reporter and session-id tests (contains ScriptedLLMService).
- `CodeAssistant.WebApp.Tests/ImplementationRunTests.cs` (modify) — GenerateReport state tests.
- `CodeAssistant.WebApp.Tests/AssistantHubRunTests.cs` (modify) — Hub routing test.
- `CodeAssistant.WebApp.Tests/FeaturePlannerTests.cs` (modify) — Planning session id test.
- `CodeAssistant.WebApp.Tests/PromptLibraryTests.cs` (modify) — Prompt count and render coverage.
- `CodeAssistant.WebApp.Tests/ImplementationWorkspaceTests.cs` (modify) — BranchDiff test.
- `CodeAssistant.WebApp.Tests/OrchestratorToolsTests.cs` (modify) — FakeRunner stub for the new ISubAgentRunner member.
- `CodeAssistant.WebApp.Tests/MultiRootReadOnlyToolsTests.cs` (create) — Root-aware tool tests.
- `CodeAssistant.WebApp.Tests/ReporterToolsTests.cs` (create) — submit_report validation tests.
- `README.md` (modify) — Feature, prompt and placeholder documentation.

## Decisions

- The report is shown in the Runs timeline (a `report` event) and saved to `Reports/<yyyyMMdd-HHmmss>-<planId>-<repo>.report.md` next to the app executable (`AppContext.BaseDirectory/Reports`, configurable through ImplementationOptions.ReportsDirectory).
- The CodeAssistant repo path is always `Path.Combine(DevFolder, "CodeAssistant")`, with no new config key. If the folder does not exist, the `codeassistant` root is left out and the prompt says so.
- Logs covered: every agent session of the current run (from the RunCostTracker snapshot) plus the planning session (Plan.Costs.Planning.SessionId). Earlier runs are out of scope.
- The reporter gets run_command (same CommandPolicy as reviewers), so it can parse JSONL logs with PowerShell. The prompt forbids modifying files.
- While a report is generating, Approve and Request changes are disabled in the UI and rejected by the server. The report is never sent to the orchestrator automatically.
- Session log paths are resolved through `ILLMService.GetSessionLogDirectory` (GenericLibs plan). The packages go to LLMLib 0.4.1 / CopilotLib 0.7.1 (patch bump, non-breaking).
- Model and effort come from ImplementationOptions.ReportModel = `claude-opus-5.5` and ReportReasoningEffort = `high`, which keeps them overridable in configuration like the other agent models.
- The report generator is passed to the interaction as an optional `RunReview.GenerateReportAsync` delegate. The UI layer triggers it on demand without new Lib→WebApp coupling, and the TUI can ignore it.
- A report can be generated again after it finishes or fails; each run writes a new file.

## Out of scope

- Reading the session logs of previous or resumed runs of the same plan.
- Sending the report to the orchestrator automatically, or applying its suggestions automatically.
- A configuration key for the CodeAssistant repo location (always <DevFolder>/CodeAssistant).
- A report button in the TUI (it can ignore RunReview.GenerateReportAsync).
- Publishing the GenericLibs packages to nuget.org (handled in the GenericLibs plan's further considerations).

## Further considerations

1. Reports longer than 16,000 characters are truncated in the timeline event. The full text is always in the saved file.
2. Session logs may contain sensitive tool output or secrets. Reports are stored locally under the app folder, and the prompt treats log content as untrusted.
3. Opus with high effort over large logs can be costly. MaxSessionLogFileBytes and the prompt's advice to grep or parse with run_command help limit token use.
4. A later improvement could feed selected report findings back to the orchestrator, or aggregate reports across runs.
5. Users with extracted, customized prompt folders get the new Reporter prompts on the next extraction, following the existing manifest behavior.
