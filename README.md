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

## Prompts

The TUI and WebApp include built-in Markdown prompts embedded in `CodeAssistant.Lib.dll` (and the Native AOT TUI executable). On launch, both write them to a `Prompts/` folder next to the executable, along with `.prompts-manifest.json`. Edit these files to customize behavior; prompts are read from disk each time they are used, so changes apply to the next chat or planning session and later planner phases without restarting.

At launch, missing or deleted files are restored, unedited files are updated when their built-in version changes, and edited or pre-existing untracked files are kept. Delete a prompt file to restore its built-in version. The extracted files are local overrides and are not tracked by Git; edit `CodeAssistant.Lib/Prompts/` to change the defaults for everyone.

Placeholders use `{{name}}` syntax. Tool-name placeholders available in every prompt are `{{list_dir}}`, `{{read_file}}`, `{{grep_search}}`, `{{file_search}}`, `{{ask_user}}`, `{{complete_discovery}}`, `{{complete_alignment}}`, and `{{submit_plan}}`. Runtime placeholders are `{{featureDescription}}` (Planner.Discovery.md), `{{phase}}` and `{{completionTool}}` (Planner.CompletionReminder.md and Planner.PhaseFeedback.md), and `{{feedback}}` (Planner.PhaseFeedback.md and Planner.Revision.md). Substitution is single-pass; inserted user text is never expanded again.

An empty or whitespace-only, unreadable, or unknown-placeholder file falls back to the built-in prompt and logs a warning naming the file. If the `Prompts/` folder cannot be created or written (for example, under Program Files), the app still starts with built-in prompts and logs a warning.

## Releases

Push a tag such as `v1.0.0` to trigger the publish workflow, which attaches the exe to a GitHub release.
