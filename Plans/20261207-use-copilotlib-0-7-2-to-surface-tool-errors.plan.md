# Plan: Use CopilotLib 0.7.2 to surface tool errors

Repository: `D:\dev\CodeAssistant`

## TL;DR

Move CodeAssistant.WebApp and CodeAssistant.TUI to CopilotLib 0.7.2, which comes from the GenericLibs.Net plan. In that version, a tool that throws is logged with its full exception (tool name, session id, stack trace) and the model receives `Error: tool '<name>' failed: <Type>: <message>` instead of the SDK's generic "Tool execution failed". No CodeAssistant tool code changes. The README is updated, and the full suite plus a manual check confirm the behaviour.

## Findings

- The generic "Tool execution failed" comes from the Copilot SDK. A session log (events.jsonl) showed `ask_user` failing with no detail, because exceptions escaping a tool are hidden by the SDK.
- CodeAssistant.WebApp.csproj and CodeAssistant.TUI.csproj reference Neph.GenericLibs.Net.CopilotLib 0.7.1 and restore it from D:\dev\GenericLibs.Net\local-nuget-feed (nuget.config).
- Tools are built with AIFunctionFactory in CodeAssistant.Lib/Tools. Some expected errors are already returned as text (ReadOnlyRepositoryTools.Run, WritableRepositoryTools.Run, OrchestratorTools); anything else escapes to the SDK.
- The WebApp uses the default ASP.NET Core console logging (appsettings.json, Information level), so Error entries from CopilotService are visible without config changes.
- CodeAssistant tests invoke AIFunctions directly, without CopilotLib's wrapper, so they are unaffected.
- README.md line 19 says the app requires LLMLib 0.4.1 and CopilotLib 0.7.1 or later.

## Acceptance criteria

### AC-01

Given CopilotLib 0.7.2 in D:\dev\GenericLibs.Net\local-nuget-feed, when the CodeAssistant solution is restored, built and tested, then WebApp and TUI both use CopilotLib 0.7.2 and every existing test passes.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Integration | Run the full CodeAssistant test suite after the package update. | dotnet test CodeAssistant.slnx | Restore picks up Neph.GenericLibs.Net.CopilotLib 0.7.2. The build succeeds with no new warnings, and all tests pass. |

### AC-02

Given the web app running with CopilotLib 0.7.2, when a tool throws during an agent session, then the app log shows an Error entry with the tool name, the session id and the exception, and the session's events.jsonl tool result contains `Error: tool '<name>' failed: <Type>: <message>` instead of only "Tool execution failed".

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Manual | Start the web app (`dotnet run --project CodeAssistant.WebApp`). In Chat mode, ask the assistant to call read_file with startLine set to the text 'abc'; argument binding then throws inside the tool. If the model refuses or the SDK rejects the call first, reproduce any tool failure that previously showed "Tool execution failed". Then check the console log and the session's events.jsonl under bin/Debug/net10.0/Copilot/session-state/<id>/. | Manual, in the browser at http://localhost:5080 with the console log visible. | The console shows `Tool read_file failed in Copilot session <id>` with the exception and its stack trace. The `tool.execution_complete` event for that call contains the `Error: tool 'read_file' failed: ...` text with the real exception type and message. The assistant's reply can refer to that cause. |

### AC-03

Given the README, when a reader looks up the requirements and tool behaviour, then it states CopilotLib 0.7.2 or later and explains that tool exceptions are logged and returned to the model as error text.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Manual | Read the requirements paragraph of README.md. | Open README.md and check the paragraph about streaming reasoning and tool activity. | It mentions LLMLib 0.4.1 and CopilotLib 0.7.2 or later, plus one sentence on tool exceptions being logged and returned to the model. |

## Relevant files

- `CodeAssistant.WebApp/CodeAssistant.WebApp.csproj` (modify) — CopilotLib 0.7.1 → 0.7.2.
- `CodeAssistant.TUI/CodeAssistant.TUI.csproj` (modify) — CopilotLib 0.7.1 → 0.7.2 (single version across the solution).
- `README.md` (modify) — Requirement line and a note on tool exception reporting.
- `nuget.config` (reference) — Maps Neph.GenericLibs.Net.* to the local feed.
- `CodeAssistant.Lib/Tools/PlannerInteractionTools.cs` (reference) — ask_user tool whose failure was hidden in the session log.
- `CodeAssistant.WebApp/appsettings.json` (reference) — Logging configuration (Information level, console).

## Decisions

- The fix lives in GenericLibs.Net CopilotLib (the shared tool wrapper), so every tool of every CodeAssistant agent is covered without changing tool code.
- Use CopilotLib 0.7.2 in both CodeAssistant.WebApp and CodeAssistant.TUI.
- No UI change: the app log and the model's reply are enough.
- Existing per-tool 'Error: ...' handling stays as it is.

## Out of scope

- Showing tool errors live in the web app UI.
- Changes to tool code or to existing error texts in CodeAssistant.Lib.
- Fixing the underlying cause of the earlier ask_user failure (this feature only makes it visible).
- The GenericLibs.Net changes themselves, which are covered by the GenericLibs.Net plan.

## Further considerations

1. Before tagging a release, publish CopilotLib 0.7.2 to nuget.org with GenericLibs.Net's publish-copilotlib-nuget workflow, because the release workflow restores from nuget.org.
2. Once failures are visible, investigate the actual cause of the earlier ask_user failure seen in the session log.
