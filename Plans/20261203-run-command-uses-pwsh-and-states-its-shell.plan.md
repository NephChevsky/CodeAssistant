# Plan: run_command uses pwsh and states its shell

Repository: `D:\dev\CodeAssistant`

## TL;DR

Switch run_command from powershell.exe (Windows) and /bin/sh (Unix) to PowerShell 7 (`pwsh -NoProfile -NonInteractive -Command`) on every OS. If pwsh cannot be started, the command returns a clear error, with no fallback. The run_command tool and parameter descriptions (implementer, reviewer, reporter) state that commands run in pwsh with PowerShell syntax. CommandPolicy uses PowerShell tokenization rules on every OS. Prompts, the README and the tests are updated to match. The shell is hard-coded; the only override is an internal test seam that is not bound from configuration.

## Findings

- CommandRunner.RunAsync (CodeAssistant.Lib/Tools/CommandRunner.cs) is the only command launcher: it starts `powershell.exe -NoProfile -NonInteractive -Command` on Windows and `/bin/sh -c` on other OSes.
- run_command is registered in WritableRepositoryTools.CreateImplementerTools, CreateReviewerTools and CreateReporterTools with the generic description 'Run a shell command in the worktree.'; the command parameter says 'Shell command to run in the worktree.'
- WritableRepositoryTools.RunCommandAsync already catches Win32Exception and returns 'Error: <message>' (redacted), so a clear Win32Exception message from CommandRunner reaches the agent.
- CommandPolicy tokenizes with OS-dependent rules: Windows uses the backtick escape, '' quote doubling, escapes inside double quotes and rejects typographic quotes; Unix uses the backslash escape and treats the backtick as a command boundary.
- The Reporter prompts already assume PowerShell (Get-Content | ConvertFrom-Json), which is wrong on Unix today. The implementer and reviewer prompts name no shell. The first sentences 'You are an implementer' and 'Review correctness' are used by ImplementationRunnerTestSupport to identify roles and must stay unchanged.
- README line 62 documents 'PowerShell on Windows and /bin/sh on Unix'; line 83 mentions PowerShell for the reporter.
- CommandRunnerTests, WritableRepositoryToolsTests and CommandPolicyTests branch commands on OperatingSystem.IsWindows(); the timeout test starts a powershell.exe child.
- ImplementationOptions already has a test-only internal property pattern (GitEnvironment: 'Null in production; set by tests; not bound from configuration').
- CI (.github/workflows/publish.yml) only publishes the TUI on windows-latest and runs no tests.

## Acceptance criteria

### AC-01

Given any OS (Windows, Linux, macOS), when an agent calls run_command, then the command runs in PowerShell 7 through `pwsh -NoProfile -NonInteractive -Command`, and exit codes, timeouts, truncation and redaction behave as before.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Unit | CommandRunnerTests.UsesPowerShell7 runs `$PSVersionTable.PSEdition; $PSVersionTable.PSVersion.Major`. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~CommandRunnerTests" | Exit code 0, output contains 'Core' and a major version >= 7; the existing redaction, truncation and timeout tests pass with PowerShell-only commands. |
| AT-01.2 | Integration | WritableRepositoryToolsTests.RunCommand_RunsAllowedCommandsInRoot runs `(Get-Location).Path` through the tool. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~WritableRepositoryToolsTests" | The result starts with 'exit code 0' and contains the worktree root path. |

### AC-02

Given pwsh cannot be started, when run_command is called, then it returns an error saying PowerShell 7 (pwsh) is required and must be on PATH, and no other shell is used.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Unit | CommandRunnerTests.MissingShell_ThrowsClearError calls RunAsync with a non-existent shell name. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~CommandRunnerTests" | A Win32Exception is thrown whose message contains 'PowerShell 7 (pwsh)' and 'PATH'. |
| AT-02.2 | Integration | WritableRepositoryTools is built with ImplementationOptions.CommandShell set to a missing executable, then RunCommandAsync("Write-Output hi") is called. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~WritableRepositoryToolsTests" | The result starts with 'Error: ' and contains 'PowerShell 7 (pwsh)'. |

### AC-03

Given implementer, reviewer or reporter tools, when the model reads the run_command tool definition, then its description and command parameter description state that commands run in PowerShell 7 (pwsh) with PowerShell syntax.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Unit | Gets run_command from CreateImplementerTools, CreateReviewerTools and CreateReporterTools and inspects Description and JsonSchema. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~WritableRepositoryToolsTests" | All three Descriptions contain 'pwsh'; the command parameter schema contains 'pwsh'; the reporter description still contains 'inspection only'. |

### AC-04

Given any OS, when a command is checked by the command policy, then PowerShell tokenization rules apply: backtick-escaped git (g`it push), $( ) subexpressions and typographic quotes are denied, and the existing allowed and denied lists are unchanged.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-04.1 | Unit | CommandPolicyTests with the updated shell-specific and typographic-quote theories plus the existing denied and allowed theories. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~CommandPolicyTests" | All denied cases return a reason, all allowed cases return null, on every OS. |

### AC-05

Given the built-in prompts and README, when a reader or agent reads them, then they say run_command uses PowerShell 7 (pwsh) on every OS and that pwsh is required; prompts still load without placeholder errors.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-05.1 | Unit | PromptLibraryTests validate the edited prompts (known placeholders, non-empty). | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~PromptLibraryTests" | All prompt library tests pass. |
| AT-05.2 | Manual | Read README.md (Implementation runs and Run report sections) and the four edited prompt files. | Open the files and search for 'pwsh', '/bin/sh' and 'powershell.exe'. | pwsh is documented as the shell on every OS and as a prerequisite; no '/bin/sh' or 'powershell.exe' references remain for run_command. |

### AC-06

Given pwsh is installed, when the full test suite runs, then all tests pass.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-06.1 | Integration | Run the full test project. | dotnet test CodeAssistant.WebApp.Tests | All tests pass. |

## Relevant files

- `CodeAssistant.Lib/Tools/CommandRunner.cs` (modify) — Launch pwsh on every OS and give a clear missing-pwsh error.
- `CodeAssistant.Lib/Implementation/ImplementationOptions.cs` (modify) — Internal CommandShell test seam (default pwsh, not bound from configuration).
- `CodeAssistant.Lib/Tools/CommandPolicy.cs` (modify) — Use PowerShell tokenization rules regardless of OS.
- `CodeAssistant.Lib/Tools/WritableRepositoryTools.cs` (modify) — Tool and parameter descriptions naming pwsh; pass the shell to CommandRunner.
- `CodeAssistant.Lib/Prompts/Implementation.Implementer.System.md` (modify) — Tell implementers that run_command is pwsh.
- `CodeAssistant.Lib/Prompts/Implementation.Reviewer.System.md` (modify) — Tell reviewers that run_command is pwsh.
- `CodeAssistant.Lib/Prompts/Implementation.Reporter.System.md` (modify) — Reporter wording: pwsh.
- `CodeAssistant.Lib/Prompts/Implementation.Reporter.Task.md` (modify) — Reporter JSONL parsing example: pwsh.
- `README.md` (modify) — Document pwsh as the shell on every OS and as a prerequisite.
- `CodeAssistant.WebApp.Tests/CommandRunnerTests.cs` (modify) — PowerShell-only commands, pwsh child, version and missing-shell tests.
- `CodeAssistant.WebApp.Tests/CommandPolicyTests.cs` (modify) — PowerShell-rule tests on every OS.
- `CodeAssistant.WebApp.Tests/WritableRepositoryToolsTests.cs` (modify) — PowerShell commands, description test, missing-pwsh tool error test.
- `CodeAssistant.WebApp.Tests/ImplementationRunnerTestSupport.cs` (reference) — Uses prompt first sentences to identify roles; they must stay unchanged.
- `CodeAssistant.WebApp.Tests/PromptLibraryTests.cs` (reference) — Validates edited prompts.

## Decisions

- pwsh on every OS (Windows, Linux, macOS), invoked as `pwsh -NoProfile -NonInteractive -Command <command>`.
- When pwsh cannot be started, run_command returns a clear error saying PowerShell 7 (pwsh) must be installed and on PATH; there is no fallback to powershell.exe or /bin/sh.
- No user-facing setting: the shell is hard-coded to pwsh. An internal ImplementationOptions.CommandShell (default "pwsh", not bound from configuration, like GitEnvironment) exists only so tests can simulate a missing pwsh.
- The run_command tool description and command parameter description state PowerShell 7 (pwsh) and PowerShell syntax for implementer, reviewer and reporter.
- CommandPolicy always applies PowerShell tokenization rules (backtick escape, '' doubling, typographic-quote rejection, backtick is not a boundary); its git/gh denylist is unchanged.
- Exit codes, timeouts, output capture and truncation, redaction and environment scrubbing are unchanged.

## Out of scope

- A user-facing setting to choose the shell or the pwsh path.
- Fallback to powershell.exe, cmd or /bin/sh when pwsh is missing.
- Installing pwsh automatically or checking for it at app startup.
- OS sandboxing or changes to the git/gh denylist content.
- Adding test runs to CI.

## Further considerations

1. pwsh is now a hard prerequisite for implementation runs and for running the test suite; developer machines and any future CI must have PowerShell 7 on PATH.
2. An optional startup check could warn in the UI when pwsh is missing, before a run starts, instead of only failing at the first run_command.
3. pwsh starts more slowly than /bin/sh on Linux/macOS; with -NoProfile this is usually under a second per command.
