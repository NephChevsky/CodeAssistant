# Plan: Live reasoning and tool activity in web app

Repository: `D:\dev\CodeAssistant`

## TL;DR

Replace the static 'Working...' in the web app with live model activity. The app uses the new GenericLibs.Net stream items (LLMLib 0.4.0 `LLMReasoningChunk`, CopilotLib 0.7.0 `LLMToolCallStarted`). `AgentConversation` batches reasoning and keeps it in order with messages and tool events, then passes it to new planner and implementation callbacks. The server forwards it over SignalR: PlanReasoning and PlanToolStarted for planning, new chat chunk kinds for chat, and droppable reasoning and toolStarted run events for implementation runs. The Plan, Chat and Runs views show a live, collapsible Thinking block per turn plus a 'Running <tool>…' status. The Design phase, which is mostly one long submit_plan call, then shows what the model is thinking instead of a silent spinner.

## Findings

- `AgentConversation` (CodeAssistant.Lib/Agents) handles only `LLMTextChunk` (buffered until Flush) and `LLMUsageUpdate`. FeaturePlanner, ImplementationRunner (orchestrator) and SubAgentRunner (implementer and reviewer) all use it.
- During Design the agent mostly makes one long `submit_plan` call. `PlannerInteractionTools.SubmitPlan` reports through `OnToolInvoked` only after the full JSON arrives, so the UI shows only 'Working...' (PlanView.tsx line 236).
- PlanningRun forwards `IPlanningInteraction` callbacks to SignalR as ordered events (PlanPhase, PlanMessage, PlanTool, PlanUsage…) through a single-reader channel.
- ChatConversation maps stream items to `ChatChunk(ChatChunkKind.Text|Tool|Usage)` (Models/HubModels.cs). ChatView appends text to the last assistant entry and shows 'Thinking...' while busy.
- ImplementationRun appends RunEvents with a replay budget. `droppable = type is "message" or "tool" or "usage"` controls eviction, and `Truncate` caps free-text fields. RunsView renders one element per event.
- Test fakes that implement the changed interfaces: FeaturePlannerTests.ScriptedInteraction, PlanningRunTests fakes (IFeaturePlanner only), ImplementationRunnerTests.RecordingInteraction and OrchestratorToolsTests.RecordingInteraction (IImplementationInteraction). ChatConversationTests has a FakeLLMSession.
- Package references: CodeAssistant.Lib uses LLMLib 0.3.0, and CodeAssistant.WebApp and CodeAssistant.TUI use CopilotLib 0.6.0. They restore from the git-ignored nuget.config, which points to D:\dev\GenericLibs.Net\local-nuget-feed. The ClientApp has no test runner (`npm run build` = `tsc && vite build`).

## Acceptance criteria

### AC-01

Given the CodeAssistant solution with LLMLib 0.4.0 and CopilotLib 0.7.0 from the local feed, when it is built and tested, then the build succeeds and every existing test still passes.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Integration | Build the solution and run all tests. | dotnet build CodeAssistant.slnx && dotnet test CodeAssistant.WebApp.Tests | The build succeeds and all tests pass. Tests that need symlink privileges are skipped, as the README already documents. |
| AT-01.2 | Integration | Type-check and build the client. | cd CodeAssistant.WebApp/ClientApp && npm run build | `tsc` and `vite build` succeed with no errors. |

### AC-02

Given an agent conversation, when the session streams reasoning chunks, text and tool starts, then reasoning is delivered in batches, at most once per batching interval while streaming. All pending reasoning is delivered before the next assistant message or tool event and at the end of the turn. No reasoning is lost or duplicated, and none of it appears in saved .plan.md or .plan.json files.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Unit | AgentConversationTests: with a fake ILLMSession that yields reasoning chunks, then text, then LLMToolCallStarted, then more reasoning, and the interval set to TimeSpan.MaxValue, record the callback order. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~AgentConversationTests" | The order is: reasoning 'ab' (flushed before the tool), the text message, toolStarted, then reasoning 'cd' at the end of the turn. The concatenated reasoning equals the input. |
| AT-02.2 | Unit | AgentConversationTests: with the interval set to TimeSpan.Zero, every reasoning chunk is delivered immediately. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~AgentConversationTests" | One onReasoning call per chunk, in order. |
| AT-02.3 | Unit | FeaturePlannerTests: the scripted session yields an LLMReasoningChunk('secret-thought') in the design turn. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~FeaturePlannerTests" | ScriptedInteraction records 'secret-thought' through OnReasoning, and the saved .plan.md and .plan.json do not contain 'secret-thought'. |

### AC-03

Given a planning session in the Design phase, when the model streams reasoning, then the Plan view shows a live, expanded 'Thinking…' block that grows as text arrives. When the next message, tool, question, review or final status arrives, the block collapses but stays in the timeline and can be expanded again. When a tool starts, the status line shows 'Running <tool>…' instead of 'Working...'.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Unit | PlanningRunTests: a fake planner calls OnReasoning('x') and OnToolStarted('submit_plan'). | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~PlanningRunTests" | The client receives PlanReasoning('x') and PlanToolStarted('submit_plan') in order, before PlanCompleted. |
| AT-03.2 | Manual | Manual check: run the web app (`dotnet run --project CodeAssistant.WebApp`), start a plan with a reasoning model (claude-opus-5.5, high), and approve Discovery and Alignment. | Manual in the browser at http://localhost:5173, Plan tab | During Design a 'Thinking…' block streams text instead of a static 'Working...'. When the plan review card appears, the block collapses into 'Thought' and can be expanded again. A 'Running submit_plan…' status appears briefly before the plan is validated. |

### AC-04

Given a chat, when the model reasons before replying or calls a tool, then the Chat view shows a live Thinking block inside the turn. The block collapses once the reply text or a tool entry arrives, and a 'Running <tool>…' status replaces 'Thinking...' while a tool runs.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-04.1 | Unit | ChatConversationTests: FakeLLMSession yields LLMReasoningChunk('hmm'), LLMToolCallStarted('read_file'), then LLMTextChunk('hi'). | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ChatConversationTests" | SendAsync yields ChatChunk(Reasoning, 'hmm'), ChatChunk(ToolStarted, '', 'read_file') and ChatChunk(Text, 'hi'), in order. |
| AT-04.2 | Manual | Manual check: in the Chat tab, ask a question that needs reading files. | Manual in the browser, Chat tab | A Thinking block streams, a 'Running read_file…' status shows while the tool runs, and the Thinking block collapses when the reply streams. |

### AC-05

Given an implementation run, when the orchestrator, implementers or reviewers reason or start tools, then the Runs view shows a Thinking block per agent turn, labelled with the agent and merged across batched events, plus a live per-agent activity line. Reasoning and toolStarted events are kept for replay but evicted first under the replay budget. Re-attaching rebuilds the same blocks from the snapshot.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-05.1 | Unit | ImplementationRunTests: a fake runner calls OnAgentReasoning('impl-1', text) and OnAgentToolStarted('impl-1', 'run_command'). | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ImplementationRunTests" | Snapshot().Events contains 'reasoning' {agentId:'impl-1', text} and 'toolStarted' {agentId:'impl-1', toolName:'run_command'}. Reasoning text longer than the per-field limit is truncated with the marker. |
| AT-05.2 | Unit | ImplementationRunTests: with a small event budget, append many reasoning events, then a taskStatus event. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ImplementationRunTests" | The oldest reasoning events are evicted, the taskStatus event is kept, and the run is not stopped for budget. |
| AT-05.3 | Unit | ImplementationRunnerTests: the scripted orchestrator or sub-agent session yields an LLMReasoningChunk. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ImplementationRunnerTests" | RecordingInteraction records OnAgentReasoning with the orchestrator or agent id. |
| AT-05.4 | Manual | Manual check: implement a small plan from the Plans tab and watch the Runs tab, then reload the page and re-attach. | Manual in the browser, Plans then Runs tab | Each agent shows labelled Thinking blocks and a 'Running <tool>…' activity line. After re-attaching, the same Thinking blocks are rebuilt (collapsed for finished turns). |

### AC-06

Given the README, when a user reads the Web app and Implementation runs sections, then they find a description of the live Thinking blocks and tool activity in the Plan, Chat and Runs views, and of how reasoning events count against the replay budget.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-06.1 | Manual | Review README.md. | Open README.md | The Web app section mentions Thinking blocks and the tool activity status. The Implementation runs section lists the reasoning and toolStarted events as evicted first and says reasoning is not saved to plan files. |

## Relevant files

- `CodeAssistant.Lib/CodeAssistant.Lib.csproj` (modify) — Upgrade LLMLib to 0.4.0.
- `CodeAssistant.WebApp/CodeAssistant.WebApp.csproj` (modify) — Upgrade CopilotLib to 0.7.0.
- `CodeAssistant.TUI/CodeAssistant.TUI.csproj` (modify) — Keep a single CopilotLib version across the solution.
- `CodeAssistant.Lib/Agents/AgentConversation.cs` (modify) — Batch reasoning and expose tool-start callbacks.
- `CodeAssistant.Lib/Planning/IPlanningInteraction.cs` (modify) — Add OnReasoning and OnToolStarted.
- `CodeAssistant.Lib/Planning/FeaturePlanner.cs` (modify) — Wire the new callbacks into the planner conversation.
- `CodeAssistant.Lib/Implementation/IImplementationInteraction.cs` (modify) — Add OnAgentReasoning and OnAgentToolStarted.
- `CodeAssistant.Lib/Implementation/ImplementationRunner.cs` (modify) — Wire the orchestrator conversation callbacks.
- `CodeAssistant.Lib/Implementation/SubAgentRunner.cs` (modify) — Wire the implementer and reviewer conversation callbacks.
- `CodeAssistant.WebApp/Services/PlanningRun.cs` (modify) — Send PlanReasoning and PlanToolStarted.
- `CodeAssistant.WebApp/Hubs/AssistantHub.cs` (modify) — Document the new planning events.
- `CodeAssistant.WebApp/Models/HubModels.cs` (modify) — Add the Reasoning and ToolStarted chat chunk kinds.
- `CodeAssistant.WebApp/Services/ChatConversation.cs` (modify) — Map the new stream items to chat chunks.
- `CodeAssistant.WebApp/Services/ImplementationRun.cs` (modify) — Record droppable reasoning and toolStarted run events.
- `CodeAssistant.WebApp/ClientApp/src/types.ts` (modify) — Add the new ChatChunk kinds and RunEvent types.
- `CodeAssistant.WebApp/ClientApp/src/components/ThinkingBlock.tsx` (create) — Reusable collapsible Thinking block.
- `CodeAssistant.WebApp/ClientApp/src/index.css` (modify) — Styles for the reasoning block.
- `CodeAssistant.WebApp/ClientApp/src/views/PlanView.tsx` (modify) — Live Thinking blocks and tool activity in planning.
- `CodeAssistant.WebApp/ClientApp/src/views/ChatView.tsx` (modify) — Thinking blocks and tool activity in chat.
- `CodeAssistant.WebApp/ClientApp/src/views/RunsView.tsx` (modify) — Per-agent Thinking blocks and activity in runs.
- `CodeAssistant.WebApp.Tests/AgentConversationTests.cs` (create) — Tests for reasoning batching and ordering.
- `CodeAssistant.WebApp.Tests/FeaturePlannerTests.cs` (modify) — Update the fake and test that reasoning is not saved to plan files.
- `CodeAssistant.WebApp.Tests/PlanningRunTests.cs` (modify) — Test that the new hub events are forwarded.
- `CodeAssistant.WebApp.Tests/ChatConversationTests.cs` (modify) — Test the new chat chunks.
- `CodeAssistant.WebApp.Tests/ImplementationRunTests.cs` (modify) — Test run-event recording and eviction.
- `CodeAssistant.WebApp.Tests/ImplementationRunnerTests.cs` (modify) — Update the fake and test agent reasoning wiring.
- `CodeAssistant.WebApp.Tests/OrchestratorToolsTests.cs` (modify) — Update the fake interaction.
- `README.md` (modify) — Document live reasoning and tool activity.
- `CodeAssistant.Lib/Tools/PlannerInteractionTools.cs` (reference) — Shows that submit_plan reports only after the full JSON arrives.

## Decisions

- Reasoning is shown as a live, collapsible Thinking block for each turn, in the Plan, Chat and Runs views. This was the user's choice.
- Two repositories are involved: this plan depends on the GenericLibs.Net plan (LLMLib 0.4.0 `LLMReasoningChunk`, CopilotLib 0.7.0 `LLMToolCallStarted`).
- `AgentConversation` batches reasoning, by default at most one delivery every 250 ms (the interval can be set, for tests). Pending reasoning is always delivered before assistant text, tool-start and tool-result events, and at the end of the turn, so the timeline order is correct.
- A block's live or collapsed state is derived on the client. A Thinking block stays live until the next non-reasoning entry arrives for the same agent or conversation, or until the turn or run ends. No extra 'turn end' event is needed.
- Tool starts are transient status only: they replace the 'Working...' or 'Thinking...' line, and don't create timeline entries, so they don't duplicate the existing PlanTool or tool entries sent after a tool finishes.
- Chat streams reasoning chunks unbatched over the existing SignalR stream, matching how text chunks are already streamed; batching is applied only in `AgentConversation`.
- Runs: 'reasoning' and 'toolStarted' are droppable events (evicted first, like message, tool and usage) and truncated per field.
- Reasoning is display-only: not saved in plan files, not sent back to agents, and with no effect on costs.

## Out of scope

- Any TUI display change. The TUI keeps CopilotLib 0.6.0 (or 0.7.0 if bumped) and ignores the new items.
- Saving reasoning to plan files, run history on disk, or prompts.
- Elapsed-time counters or progress bars that don't come from model events.
- Front-end automated tests (no test runner exists).
- Changes to the GenericLibs.Net libraries (covered by that repository's plan).

## Further considerations

1. The release workflow (.github/workflows/publish.yml) restores packages from nuget.org. Publish LLMLib 0.4.0 and CopilotLib 0.7.0 there, using the GenericLibs.Net workflows, before tagging a release.
2. If the SDK exposes response-size progress while the model writes tool arguments, a 'writing plan… N KB' indicator could be added later. Today `submit_plan` gets no signal until its arguments are complete.
3. Some models return little or no reasoning text. The view then keeps showing 'Working...' or tool activity, and an elapsed-time counter could be a cheap complement.
4. Add a front-end test runner (for example Vitest) to cover the Thinking-block grouping logic in RunsView.
