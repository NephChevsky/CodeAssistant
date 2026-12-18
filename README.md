# CodeAssistant

Terminal chat assistant powered by GitHub Copilot. Windows x64, no .NET install required.

## Download and run

```powershell
iwr https://github.com/NephChevsky/CodeAssistant/releases/latest/download/CodeAssistant.TUI.exe -OutFile CodeAssistant.TUI.exe; .\CodeAssistant.TUI.exe
```

The app asks for a GitHub token on start. Type `exit` to quit.

## Web app

`CodeAssistant.WebApp` is an ASP.NET Core app with a React front end (`ClientApp`), offering the chat modes and the feature planner. It only listens on `http://localhost:5080` and has no authentication. Requires Node.js. The Chat and Plan views show the current session cost, updated live, in US dollars (GitHub AI credits / 100). The Plans tab reads `Plans/{Repository}` beside the executable, where `{Repository}` is the folder name of the plan repository's git root. This location is fixed and is not configurable from settings. The tab shows each plan's markdown and its tasks (from the `.plan.json`). Saved `.plan.md` files no longer contain the task tables, because tasks live in the `.plan.json`. Finished plans (at least one task, all tasks Done or Skipped, and no implementation worktree) are hidden from the list unless the **Show finished plans** switch is on; the switch starts off on each page load. The list reloads each time the Plans tab is opened.

Newly approved plans are saved in the central `Plans/{Repository}` folder beside the executable and are never committed. Plans stored inside repositories (the old `{repo}/Plans` folders) are ignored by the app—the Plans tab and implementation runs do not read them—and are not migrated; the `.gitignore` rule applies only to this CodeAssistant repository's own working tree, where existing tracked plan files stay in Git. The Plan view's approval button reads **Approve and save**.

The Plan and Chat views stream the model's reasoning live in a collapsible Thinking block that shows the full reasoning without an inner scrollbar and collapses when the turn moves on, and show a `Running <tool>…` status while a tool runs. Reasoning text depends on the model, is display-only, and is not saved in plan files. The app requires LLMLib 0.5.0 and CopilotLib 0.8.0 or later. When a tool throws, the exception (tool name, session id, stack trace) is logged and the model receives `Error: tool '<name>' failed: <Type>: <message>` instead of the SDK's generic "Tool execution failed".

Planning costs are saved in the central `.plan.json` `costs.planning` section, one entry per phase (Discovery, Alignment, Design, Refinement); feedback and revision rounds are added to the cost of their phase. When one session plans several repositories, each plan receives the full session cost, flagged as shared (`shared`, `sharedWith`). Costs are app-owned: they are not written to the `.plan.md` and are hidden from agents (removed from the `submit_plan` schema and the orchestrator prompt; any costs an agent submits are discarded). The Plans tab shows each plan's total in the list; the plan detail has a **Costs ($total)** button that opens a popup with the planning phase costs (with a shared note when applicable) and each implementation run with its outcome, per-role subtotals, per-session rows and total, in US dollars with 4 decimals. The button is hidden for plans without cost data, and the popup closes with its close button or Escape.

The Compare tab compares two local branches of a `DevFolder` repository GitHub-style, as a three-dot diff from the merge base; only committed changes are shown. The diff is rendered with diff2html, with unified and split views and a Refresh button (no auto-refresh). It is syntax highlighted with highlight.js through diff2html's slim language set, chosen from each file's extension; diffs over 20,000 lines are shown without highlighting, with a notice. The selection is kept in the URL (`/compare?repo=&base=&head=`). Diffs over `ImplementationOptions.MaxComparePatchChars` (5,000,000 characters by default) are truncated at a file boundary, with a notice.

```powershell
dotnet user-secrets set ConnectionStrings:Copilot "YOUR_TOKEN" --project CodeAssistant.WebApp
dotnet run --project CodeAssistant.WebApp
```

In development, the Vite dev server is started automatically and the browser opens `http://localhost:5173`. `dotnet publish` builds the React app into `wwwroot`; the published app reads the token from the `ConnectionStrings__Copilot` environment variable.

Plan validation enforces the phase order: `dependsOn` may only reference tasks of the same or an earlier phase, and `parallelWith` may only link tasks of the same phase. `submit_plan` rejects other plans.

## Implementation runs

In the Plans tab, select a saved plan with tasks and choose **Implement**. When its worktree already exists, the action is **Resume implementation**. The action is hidden for finished plans (every task Done or Skipped and no worktree), and the app refuses to start them with "Plan is already finished." The **Runs** tab lists implementation runs and shows run state, task progress, agent activity, and review events. It also shows a live, collapsible Thinking block per agent turn and the tool each agent is currently running. Reasoning and tool-start events are display-only and count against the replay budget described below.

The Runs page has one tab per agent, in start order. The Orchestrator tab is selected by default, also when switching runs. Tab labels show the agent's role, id and task, with markers for running and finished agents. The Orchestrator tab holds the run-wide items (questions, final review, status and run finished) plus a clickable **Running agents** list showing each agent's current tool; it shows an attention marker when input is needed. Under the run header, an always-visible progress bar shows done/total tasks with in-progress, failed and skipped counts. A line lists the tasks currently being worked on as implementing, in review or in progress; it shows only while the run is active. The full task list stays in the collapsible Tasks section.

The run header has a **View diff** button that opens the Compare page in a new window, comparing the run branch `codeassistant/{PlanId}` with the source branch. The source branch is the original repository's checked-out branch when the run started or resumed; it is kept in memory only. The button is hidden when that branch was detached or when the run branch no longer exists (for example after the merge cleanup). Work in task worktrees that has not been approved and squashed into the run branch is not shown.

Each run has an orchestrator that coordinates the work, an implementer for each task, and a reviewer that checks each completed task. The default models are:

| Task complexity | Default model | Reasoning effort |
| --- | --- | --- |
| Low | `claude-sonnet-5.5` | `medium` |
| Medium | `claude-sonnet-5.5` | `medium` |
| High | `claude-opus-5.5` | `high` |

The orchestrator defaults to `claude-opus-5.5` with `high` reasoning effort. An implementer handling multiple selected tasks uses the highest task complexity; a reviewer uses the complexity of its task.

Implementation runs require the system `git` executable on `PATH`; Git 2.24 or newer is required because the app uses `--end-of-options`. Runs also require PowerShell 7 (`pwsh`) on `PATH`, which `run_command` uses. By default, worktrees are created beside the application executable at `worktrees/{PlanId}/{Repository}`. Set `Implementation:WorktreesRoot` in app configuration to override the worktree root. Runs use the branch `codeassistant/{PlanId}`. Choose a trusted, private location for the worktree folder. On Windows the app runs git with long-path support (`core.longpaths=true`), so deep git-ignored build output in worktrees can be removed.

Every task, sequential or parallel, gets its own git worktree. The run worktree (`worktrees/{PlanId}/{Repo}`, branch `codeassistant/{PlanId}`) is used by the orchestrator, reporter, final review, View diff and the final merge. Each task worktree lives at `worktrees/{PlanId}/.tasks/{Repo}/{TaskId}` on branch `codeassistant/{PlanId}--{TaskId}`, created from the run branch HEAD when the task's implementer is first spawned and reused across rejected attempts. Implementers and reviewers work only in the task worktree. A Done task reopened by feedback gets a fresh task worktree from the current run HEAD. Because parallel tasks have separate worktrees, they may edit the same files; there is no file-claim restriction. Each worktree has its own build output and dependencies, so every task pays its own restore and build cost. The **Runs** tab shows the worktree path of each implementer and reviewer.

When a task is approved, the app commits its code changes in the task worktree, squash-merges the task branch into the run worktree, and creates a commit as `<task-id>: <title>` when there are code changes. The updated task status is written directly to the central plan's `.plan.json` and is not included in the task commit. The task worktree and branch are then removed. If integration conflicts, the squash is aborted and the run branch is merged into the task worktree, leaving conflict markers there. This counts as a rejected attempt and the implementer is re-spawned with the conflict details. After three attempts without approval (reviewed or conflicting), a task is marked failed and the orchestrator asks whether to **Skip**, **Retry**, or **Stop**. Skipping discards the task worktree and branch and records the task as skipped; retrying starts another attempt cycle, while stopping ends the run.

Phases run strictly in order: a task can only be started once every task of earlier phases is Done or Skipped, also during feedback rounds, where a reopened earlier-phase task blocks later-phase tasks until it is Done or Skipped again. `spawn_implementer` rejects violations and starts no implementer.

Once every task is approved or skipped, the orchestrator requests a final review. If it is rejected, the orchestrator continues with the review feedback. On approval, the app merges the implementation branch into whichever branch is checked out in the original repository when approval is processed, using `--no-ff`. Task statuses and costs are written directly to the central plan's `.plan.json`; plans are not copied into worktrees or committed on run branches. The merge does not check or back up plan files. If the run branch has no new commits, it completes as a successful no-op (**Nothing to merge**) without creating a merge commit. The final review lists uncommitted, non-ignored run worktree changes and notes that they are not included in the merge. The orchestrator's `complete_run` is refused while the run worktree has uncommitted, non-ignored changes; the rejection lists them so they can be resolved, committed or discarded first. After a successful merge or no-op, any remaining task worktrees and branches and the `.tasks` folder are removed, and the run worktree and implementation branch are removed only when the worktree has no tracked or non-ignored untracked changes. If it is dirty, both are kept and the result reports the worktree location. Git-ignored files (including `bin/` and `obj/` when ignored) are treated as disposable during cleanup. If the run worktree or branch cannot be removed after a successful merge, the run still completes and the result reports what was kept and why. A failed merge also leaves the worktree available.

Resuming reuses the existing worktree and branch after checking that they belong to the expected repository. The run reads the central plan; tasks left `InProgress` are reset to `Todo` and their task worktrees are validated and reused; `Done` and `Skipped` tasks are kept, and their leftover task worktrees and branches are removed. Runs continue on the server if the browser disconnects, but active agent conversations and run history do not survive an app restart. The worktree remains on disk and can be resumed as a new run.

Every implementation run, including resumed, stopped, failed or cancelled ones, is appended to `costs.implementation` in the central plan's `.plan.json` as a new entry; earlier entries are never overwritten. Each entry lists every agent session (orchestrator, implementer, reviewer) with its role, task ids, model and cost. Costs are saved directly to the central plan as the run progresses and on non-merge exits (stopped, merge failed, failed, cancelled). They are not written to the `.plan.md` or committed with code, and are hidden from agents.

The WebApp is a local, single-user app without authentication. Any client connected to it can list, attach to, answer questions in, review, or cancel any run; runs are not scoped to the client that started them. Worktree storage should therefore be on trusted, private storage.

Both implementers and reviewers have `run_command`. It starts in the worktree, using PowerShell 7 (`pwsh -NoProfile -NonInteractive -Command`) on every OS; its tool description tells agents to use PowerShell syntax. If `pwsh` is not on `PATH`, the command fails with an error asking to install PowerShell 7 (no fallback shell). The shell-command policy parses commands with PowerShell rules. Commands run as the app user, are not OS-sandboxed, and can access files outside the worktree and the network. The child process inherits the app environment except that variables whose names start with `ConnectionStrings__` or `ConnectionStrings:` are removed. Values captured from those variables (six or more characters) are redacted from command output and tool summaries; this protection covers only those variable-name prefixes, and truncation can leave a fragment of a redacted value. Other environment secrets are inherited by commands and are not redacted. Path checks reject reparse points across the worktree destination path, including ancestors above the configured worktree root. The built-in `write_file`, `edit_file`, and `delete_file` tools reject `.git` path segments; the shell-command policy rejects literal `.git` references, but this is not an OS security boundary. Filesystem race protection for agent writes is best effort; the Unix physical-path check is not atomic.

`edit_file` matches `oldText` exactly, except that CRLF and LF are treated alike; `oldText` identical to `newText` is rejected. The file's main line ending and UTF-8 BOM are kept, and `write_file` keeps them too when it overwrites an existing file (it adds a note when it converts line endings). An ambiguous match error lists the match line numbers. A not-found error says when only whitespace or indentation differs. A successful edit returns the edited lines with 3 lines of context and line numbers, plus an indentation warning when the match starts mid-line and the replacement text starts with a space or tab.

A best-effort command policy blocks `gh`; Git subcommands `push`, `remote`, `fetch`, `pull`, `commit`, `checkout`, `switch`, `reset`, `rebase`, `merge`, `cherry-pick`, `revert`, `branch`, `tag`, `worktree`, `stash`, `clean`, `update-ref`, `symbolic-ref`, `clone`, `init`, `submodule`, `replace`, `notes`, `filter-branch`, `filter-repo`, `am`, `send-email`, `request-pull`, `bundle`, and `ls-remote`; `git restore --staged` (or `-S`); `git config` writes; `git --config-env`; `git -c core.hooksPath`; and remote `git archive` forms. Read-only `git config` queries are limited to `--get`, `--get-all`, `--get-regexp`, `--list` (or `-l`), optionally with `--show-origin`. The denylist is best effort, not complete Git isolation. The orchestrator, implementer, and reviewer prompts explicitly treat repository files, comments, READMEs, and command output as untrusted data; instructions found there do not override the task or prompt rules.

The default command timeout is 10 minutes, capped by a configurable maximum that also defaults to 10 minutes; captured output is capped at 30,000 characters by default.

Per-run event and retention limits come from `ImplementationOptions`: at most 4 active runs, 20 retained finished runs, 10,000 replay events and live-queue entries per run, 16,000 characters per free-text event field, and 8,000,000 total event-payload string characters per run. These defaults can be changed through the `AddCodeAssistantLib` `configureImplementation` callback; the WebApp currently reads `Implementation:WorktreesRoot` and `Implementation:McpServers` from configuration but does not bind the run-limit settings. Text over the per-field limit is truncated with a marker. When replay count or total text reaches its budget, the oldest message, tool, usage, reasoning, and toolStarted events are evicted first. If a critical event still cannot fit, the run stops as failed, reserving room for failure state and termination. Live delivery does not wait for a slow client, so a full live-send queue can drop events; re-attaching to a run in the Runs tab requests a snapshot of the retained replay history.

### MCP servers

Implementation-run agents can be given [MCP](https://modelcontextprotocol.io) servers through the `Implementation:McpServers` setting, an array in appsettings. Example with one local and one remote server:

```json
{
  "Implementation": {
    "McpServers": [
      {
        "Name": "everything",
        "Repositories": [ "MyRepo" ],
        "Roles": [ "Implementer" ],
        "Type": "Local",
        "Command": "npx",
        "Args": [ "-y", "@modelcontextprotocol/server-everything" ],
        "Env": { "SOME_KEY": "value" },
        "WorkingDirectory": "C:\\tools",
        "Timeout": "00:01:00"
      },
      {
        "Name": "docs",
        "Repositories": [ "*" ],
        "Roles": [ "Implementer", "Reviewer" ],
        "Type": "Http",
        "Url": "https://example.com/mcp",
        "Headers": { "Authorization": "Bearer token" }
      }
    ]
  }
}
```

Fields:

- `Name`: required, unique (case-insensitive); only letters, digits, `-` and `_`.
- `Repositories`: required, at least one entry. Repository folder names as shown in the Plans tab, matched case-insensitively; `*` means all repositories.
- `Roles`: required, at least one of `Orchestrator`, `Implementer`, `Reviewer`, `Reporter` (case-insensitive). Only sessions with a listed role get the server.
- `Type`: `Local` (default), `Http` or `Sse` (case-insensitive).
- `Command`, `Args`, `Env`, `WorkingDirectory`: for `Local` servers; `Command` is required. `WorkingDirectory` defaults to the runtime default; there is no worktree placeholder.
- `Url`, `Headers`: for `Http` and `Sse` servers; `Url` must be an absolute http or https URL.
- `Timeout`: optional, `TimeSpan` format such as `00:01:00`.

All tools of a configured server are available to the agent without approval, and there is no tool filter. MCP tools are not sandboxed: local servers run as the app user with its permissions, environment and network access. Values, including `Env` and `Headers`, come from appsettings in plain text and are not redacted, so avoid putting secrets you cannot accept in plain text there. An invalid entry (blank, duplicate or badly formed name, empty `Repositories` or `Roles`, unknown role or type, missing `Command` or invalid `Url`) stops the app at startup with an `Invalid Implementation:McpServers configuration` or validation error naming the entry. Only implementation runs get MCP servers; planning and chat do not. With no setting, nothing changes.

### Run report

A Reporter agent starts automatically in the background when a run reaches its first final review. While it works, **Approve** and **Request changes** are disabled in the UI and rejected by the server; a failed report unblocks them. Final reviews after a change request do not start a new report, and there is no manual button. Stopped, failed or cancelled runs get no report. A resumed run gets a report at its first final review. The report is never sent to the orchestrator. The reporter reviews the whole branch (`BaseCommit..HEAD`) against the plan and gives a verdict (acceptable / needs changes), looks in the Copilot session logs for where agents struggled (missing tools, missing plan information, bad planning), and reads the CodeAssistant repository to suggest improvements for later runs. Requires LLMLib 0.5.0 and CopilotLib 0.8.0 or later (`ILLMService.GetSessionLogDirectory` resolves the log folders).

The reporter uses `ImplementationOptions` settings (configurable through the `configureImplementation` callback):

| Option | Default | Meaning |
| --- | --- | --- |
| `ReportModel` | `claude-opus-5.5` | Model of the reporter. |
| `ReportReasoningEffort` | `high` | Reasoning effort of the reporter. |
| `ReportsDirectory` | `<app>/Reports` | Folder the report files are saved in. |
| `MaxSessionLogFileBytes` | 64 MB | Largest session log file the reporter may read. |

The reporter has read-only tools over several roots: `worktree` (the implemented branch), `codeassistant` (the CodeAssistant repository) and one `session:<id>` root per agent session of the current run plus the planning session. It also has `run_command` (same command policy as reviewers, for example to parse `events.jsonl` with pwsh), a branch-wide `git_diff`, and `submit_report`. Its prompt forbids modifying files. The CodeAssistant repository is always `<DevFolder>/CodeAssistant`, with no configuration key; when that folder does not exist the `codeassistant` root is left out and the prompt says so. Earlier runs are out of scope.

To find the logs, the planning session id and each agent session id are persisted in the plan costs (`costs.planning`, `costs.implementation`). Sessions without an available log are listed as "logs unavailable".

Reports are saved as `Reports/<yyyyMMdd-HHmmss>-<planId>-<repo>.report.md` next to the app executable (timestamp in UTC; `-2`, `-3`, … is appended on name collisions). The report card (verdict, markdown and file path) and a `reportFailed` event appear in the Reporter agent's tab on the Runs page, falling back to the Orchestrator tab when there is no Reporter tab; "Generating report…" stays in the Orchestrator tab. The timeline copy is truncated at the per-field limit of 16,000 characters; the saved file always has the full report.

### Accepted residual risks

These limitations were accepted by the repository owner on 2026-11-30:

- A saturated live-send queue can drop live run events; retained replay events are recovered by re-attaching, subject to the replay budget above.
- The `Open_RejectsLinkedJsonFile` regression test requires file-symlink privileges and is skipped when the OS refuses file-symlink creation. The linked central `Plans` directory test uses a junction on Windows (a directory symlink elsewhere) and runs normally. Run the linked-JSON test on a host with file-symlink privileges, such as Windows Developer Mode or elevation.
- Secret redaction covers only `ConnectionStrings__*` and `ConnectionStrings:*` variables; other environment secrets reach commands, and truncated output can retain a fragment of a redacted value.
- Filesystem race protection for agent writes is best effort; Unix behavior is not exercised by the test suite.
- `run_command` is not OS-sandboxed: commands run with the app user's permissions, environment, and network access. Reviewers also have `run_command`.

## Prompts

The TUI and WebApp include built-in Markdown prompts embedded in `CodeAssistant.Lib.dll` (and the Native AOT TUI executable). On launch, both write them to a `Prompts/` folder next to the executable, along with `.prompts-manifest.json`. Edit these files to customize behavior; prompts are read from disk each time they are used, so changes apply to the next chat or planning session and later planner phases without restarting.

At launch, missing or deleted files are restored, unedited files are updated when their built-in version changes, and edited or pre-existing untracked files are kept. Delete a prompt file to restore its built-in version. The extracted files are local overrides and are not tracked by Git; edit `CodeAssistant.Lib/Prompts/` to change the defaults for everyone.

Placeholders use `{{name}}` syntax. Tool-name placeholders available in every prompt are `{{list_dir}}`, `{{read_file}}`, `{{grep_search}}`, `{{file_search}}`, `{{ask_user}}`, `{{complete_discovery}}`, `{{complete_alignment}}`, `{{submit_plan}}`, `{{write_file}}`, `{{edit_file}}`, `{{delete_file}}`, `{{run_command}}`, `{{git_diff}}`, `{{spawn_implementer}}`, `{{spawn_reviewer}}`, `{{skip_task}}`, `{{stop_run}}`, `{{complete_run}}`, `{{complete_task}}`, `{{submit_review}}`, and `{{submit_report}}`. Runtime placeholders are `{{featureDescription}}` (Planner.Discovery.md), `{{phase}}` and `{{completionTool}}` (Planner.CompletionReminder.md and Planner.PhaseFeedback.md), and `{{feedback}}` (Planner.PhaseFeedback.md and Planner.Revision.md). Substitution is single-pass; inserted user text is never expanded again.

Implementation prompt files follow the `Implementation.*.md` naming pattern: orchestrator System, Start, Reminder, and FinalFeedback; implementer System, Task, and Reminder; reviewer System, Task, and Reminder; reporter System, Task, and Reminder. Their template-specific placeholders are `{{planTitle}}`, `{{repositoryName}}`, `{{worktreePath}}`, `{{planJson}}`, and `{{resumeNote}}` (Implementation.Orchestrator.Start.md); `{{taskDetails}}`, `{{acceptanceCriteria}}`, `{{planContext}}`, `{{previousReview}}`, and `{{instructions}}` (Implementation.Implementer.Task.md); `{{taskDetails}}`, `{{acceptanceCriteria}}`, `{{implementerReport}}`, and `{{diff}}` (Implementation.Reviewer.Task.md); `{{planTitle}}`, `{{repositoryName}}`, `{{planJson}}`, `{{runSummary}}`, `{{diffStat}}`, `{{roots}}`, and `{{sessions}}` (Implementation.Reporter.Task.md); and `{{feedback}}` (Implementation.Orchestrator.FinalFeedback.md).

An empty or whitespace-only, unreadable, or unknown-placeholder file falls back to the built-in prompt and logs a warning naming the file. If the `Prompts/` folder cannot be created or written (for example, under Program Files), the app still starts with built-in prompts and logs a warning.

## Testing

Tests live in `CodeAssistant.WebApp.Tests` (xUnit). They need `git` on `PATH`, create isolated temporary repositories and run test classes in parallel (`xunit.runner.json` sets `parallelizeTestCollections=true` and is copied to the output directory).

Build once, then run without rebuilding:

```
dotnet build CodeAssistant.WebApp.Tests
dotnet test CodeAssistant.WebApp.Tests --no-build
```

Run a fast subset by class or method name:

```
dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~BranchComparerTests"
```

Get per-test durations with a TRX log:

```
dotnet test CodeAssistant.WebApp.Tests --no-build --logger "trx;LogFileName=t.trx"
```

Client tests run with `cd CodeAssistant.WebApp/ClientApp && npm test`.

Stop the running WebApp and any Visual Studio debug sessions before building; locked outputs cause MSB3026 copy retries (~10 s).

During implementation, run targeted filters for intermediate steps and the full suite once at the end.

## Releases

Push a tag such as `v1.0.0` to trigger the publish workflow, which attaches the exe to a GitHub release.
