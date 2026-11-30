# CodeAssistant

Terminal chat assistant powered by GitHub Copilot. Windows x64, no .NET install required.

## Download and run

```powershell
iwr https://github.com/NephChevsky/CodeAssistant/releases/latest/download/CodeAssistant.TUI.exe -OutFile CodeAssistant.TUI.exe; .\CodeAssistant.TUI.exe
```

The app asks for a GitHub token on start. Type `exit` to quit.

## Web app

`CodeAssistant.WebApp` is an ASP.NET Core app with a React front end (`ClientApp`), offering the chat modes and the feature planner. It only listens on `http://localhost:5080` and has no authentication. Requires Node.js. The Chat and Plan views show the current session cost, updated live, in US dollars (GitHub AI credits / 100). The Plans tab lists the plans saved in `Plans/` by the git repositories under `DevFolder`, and shows each plan's markdown and its tasks (from the `.plan.json`). Saved `.plan.md` files no longer contain the task tables, because tasks live in the `.plan.json`.

```powershell
dotnet user-secrets set ConnectionStrings:Copilot "YOUR_TOKEN" --project CodeAssistant.WebApp
dotnet run --project CodeAssistant.WebApp
```

In development, the Vite dev server is started automatically and the browser opens `http://localhost:5173`. `dotnet publish` builds the React app into `wwwroot`; the published app reads the token from the `ConnectionStrings__Copilot` environment variable.

## Implementation runs

In the Plans tab, select a saved plan with tasks and choose **Implement**. When its worktree already exists, the action is **Resume implementation**. The **Runs** tab lists implementation runs and shows run state, task progress, agent activity, and review events.

Each run has an orchestrator that coordinates the work, an implementer for each task, and a reviewer that checks each completed task. The default models are:

| Task complexity | Default model | Reasoning effort |
| --- | --- | --- |
| Low | `claude-sonnet-5.5` | `medium` |
| Medium | `claude-sonnet-5.5` | `medium` |
| High | `claude-opus-5.5` | `high` |

The orchestrator defaults to `claude-opus-5.5` with `high` reasoning effort. An implementer handling multiple selected tasks uses the highest task complexity; a reviewer uses the complexity of its task.

By default, worktrees are created beside the application executable at `worktrees/{PlanId}/{Repository}`. Set `Implementation:WorktreesRoot` in app configuration to override the worktree root. Runs use the branch `codeassistant/{PlanId}`.

When a task is approved, its changed files and updated plan JSON status are committed together on the worktree branch as `<task-id>: <title>`; no empty commit is created when there are no changes. After three reviewed attempts without approval, a task is marked failed and the orchestrator asks whether to **Skip**, **Retry**, or **Stop**. Skipping restores that task's files and records it as skipped; retrying starts another attempt cycle, while stopping ends the run.

Once every task is approved or skipped, the orchestrator requests a final review. If it is rejected, the orchestrator continues with the review feedback. On approval, the app commits the final plan status and merges the implementation branch into the original repository's current branch with `--no-ff`. On a successful merge it removes the worktree and deletes the implementation branch. The merge handles the run's `Plans/{PlanId}.plan.md` and `Plans/{PlanId}.plan.json` files specially: it temporarily moves existing copies in the original repository aside and restores them if the merge fails. It refuses to merge if the plan Markdown is missing or differs from the branch copy, or if other files being merged have overlapping uncommitted changes in the original repository.

Resuming reuses the existing worktree and branch after checking that they belong to the expected repository. Tasks left `InProgress` are reset to `Todo`; `Done` and `Skipped` tasks are kept. Runs continue on the server if the browser disconnects, but active agent conversations and run history do not survive an app restart. The worktree remains on disk and can be resumed as a new run.

The implementer and reviewer both have `run_command`. It starts in the worktree. The default timeout is 10 minutes, capped by a configurable maximum that also defaults to 10 minutes; captured output is capped at 30,000 characters by default. A best-effort policy denies `gh`, references to `.git`, Git `push`, `remote`, `fetch`, `pull`, `commit`, `checkout`, `switch`, `reset`, `rebase`, `merge`, `cherry-pick`, `revert`, `branch`, `tag`, `worktree`, `stash`, and `clean` commands, plus `git restore --staged` (or `-S`). This denylist is not complete Git isolation. Commands are not OS-sandboxed: they run with the app user's permissions and environment and can access files outside the worktree or reach the network.

## Prompts

The TUI and WebApp include built-in Markdown prompts embedded in `CodeAssistant.Lib.dll` (and the Native AOT TUI executable). On launch, both write them to a `Prompts/` folder next to the executable, along with `.prompts-manifest.json`. Edit these files to customize behavior; prompts are read from disk each time they are used, so changes apply to the next chat or planning session and later planner phases without restarting.

At launch, missing or deleted files are restored, unedited files are updated when their built-in version changes, and edited or pre-existing untracked files are kept. Delete a prompt file to restore its built-in version. The extracted files are local overrides and are not tracked by Git; edit `CodeAssistant.Lib/Prompts/` to change the defaults for everyone.

Placeholders use `{{name}}` syntax. Tool-name placeholders available in every prompt are `{{list_dir}}`, `{{read_file}}`, `{{grep_search}}`, `{{file_search}}`, `{{ask_user}}`, `{{complete_discovery}}`, `{{complete_alignment}}`, `{{submit_plan}}`, `{{write_file}}`, `{{edit_file}}`, `{{delete_file}}`, `{{run_command}}`, `{{git_diff}}`, `{{spawn_implementer}}`, `{{spawn_reviewer}}`, `{{skip_task}}`, `{{stop_run}}`, `{{complete_run}}`, `{{complete_task}}`, and `{{submit_review}}`. Runtime placeholders are `{{featureDescription}}` (Planner.Discovery.md), `{{phase}}` and `{{completionTool}}` (Planner.CompletionReminder.md and Planner.PhaseFeedback.md), and `{{feedback}}` (Planner.PhaseFeedback.md and Planner.Revision.md). Substitution is single-pass; inserted user text is never expanded again.

Implementation prompt files follow the `Implementation.*.md` naming pattern: orchestrator System, Start, Reminder, and FinalFeedback; implementer System, Task, and Reminder; reviewer System, Task, and Reminder. Their template-specific placeholders are `{{planTitle}}`, `{{repositoryName}}`, `{{worktreePath}}`, `{{planJson}}`, and `{{resumeNote}}` (Implementation.Orchestrator.Start.md); `{{taskDetails}}`, `{{acceptanceCriteria}}`, `{{planContext}}`, `{{previousReview}}`, and `{{instructions}}` (Implementation.Implementer.Task.md); `{{taskDetails}}`, `{{acceptanceCriteria}}`, `{{implementerReport}}`, and `{{diff}}` (Implementation.Reviewer.Task.md); and `{{feedback}}` (Implementation.Orchestrator.FinalFeedback.md).

An empty or whitespace-only, unreadable, or unknown-placeholder file falls back to the built-in prompt and logs a warning naming the file. If the `Prompts/` folder cannot be created or written (for example, under Program Files), the app still starts with built-in prompts and logs a warning.

## Releases

Push a tag such as `v1.0.0` to trigger the publish workflow, which attaches the exe to a GitHub release.
