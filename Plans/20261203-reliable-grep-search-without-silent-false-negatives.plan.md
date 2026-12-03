# Plan: Reliable grep_search without silent false negatives

Repository: `D:\dev\CodeAssistant`

## TL;DR

Make grep_search and file_search follow common agent grep conventions so that a wrong search can no longer look like a real 'nothing found':
- Queries are always case-insensitive regular expressions (the isRegex flag is removed).
- Brace globs such as {cs,razor} are expanded.
- A file path is accepted as the search target.
- Excluded folders (bin, obj, .git, .vs, node_modules) are still skipped by broad searches, but the read tools can open them when they are named explicitly.
- An empty result explains what was searched, filtered out and skipped.

The changes live in RepositorySandbox (a read-only resolve mode plus reporting of skipped folders) and ReadOnlyRepositoryTools (the shared Core methods). The multi-root variant picks them up automatically. Write tools keep the strict Resolve.

## Findings

- ReadOnlyRepositoryTools.GrepSearchCore escapes the query unless isRegex is true, so 'A|B' is searched literally and returns 'No matches.'. This happened twice during discovery.
- CreateMatcher passes patterns to Microsoft.Extensions.FileSystemGlobbing.Matcher, which does not expand {a,b}. Both GrepSearchCore (includePattern) and FileSearchCore use it.
- ResolveSearchDirectory throws "'x' is not a directory." when the target is a file.
- RepositorySandbox.Resolve rejects any path inside an excluded directory, and EnumerateFiles/ListDirectory (IsVisible) skip excluded children without notice. PlannerOptions.ExcludedDirectories defaults to bin, obj, .git, .vs and node_modules. Session roots in MultiRootReadOnlyTools have no exclusions.
- WritableRepositoryTools.ResolvePath also goes through RepositorySandbox.Resolve. WritableRepositoryToolsTests rely on bin/output.txt and .git/config being rejected, so Resolve must keep its current behaviour.
- GrepSearchCore skips files that are too large or binary without reporting them, and its empty result never says how many files were examined.
- MultiRootReadOnlyTools delegates to the internal static Core methods (ListDirCore, ReadFileCore, GrepSearchCore, FileSearchCore). Its GrepSearch has its own isRegex parameter and description.
- MultiRootReadOnlyToolsTests.BinFolder_IsVisibleInSessionRootOnly asserts that ReadFile('worktree','bin/hidden.txt') fails with 'excluded directory' and that FileSearch returns exactly 'No files found.'. Both assertions change with this feature.
- Tests are xUnit in CodeAssistant.WebApp.Tests, which can see the library's internal code, and build temp directories per test class. There is no ReadOnlyRepositoryToolsTests file yet.
- Tool errors are strings starting with 'Error: '. ReadOnlyRepositoryTools.Run converts ArgumentException, IOException and UnauthorizedAccessException, and regex timeouts get their own message.

## Acceptance criteria

### AC-01

Given files containing 'Alpha' and 'Beta', when grep_search is called with query 'Alpha|Beta' and no other flag, then both lines are returned.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Unit | ReadOnlyRepositoryToolsTests: grep 'Alpha\|Beta' over the temp repo. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ReadOnlyRepositoryToolsTests" | Output contains both 'path:line: ' matches. |

### AC-02

Given an invalid regex such as '(', when grep_search runs, then it returns an 'Error: invalid regular expression' message that suggests escaping special characters, not 'No matches.'.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Unit | ReadOnlyRepositoryToolsTests: grep '('. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ReadOnlyRepositoryToolsTests" | Result starts with 'Error: invalid regular expression' and mentions backslash escaping. |

### AC-03

Given .cs and .razor files, when grep_search uses includePattern '**/*.{cs,razor}' or file_search uses pattern '**/*.{cs,razor}', then files of both extensions are included.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Unit | ExpandBraces unit cases: single, multiple and nested groups, literal and unbalanced braces, and the expansion cap. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ReadOnlyRepositoryToolsTests" | Expected expansions; the cap throws an ArgumentException that surfaces as 'Error: '. |
| AT-03.2 | Unit | grep_search and file_search with '**/*.{cs,razor}' on single-root and multi-root tools. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ReadOnlyRepositoryToolsTests\|FullyQualifiedName~MultiRootReadOnlyToolsTests" | Both a.cs and b.razor appear in the results. |

### AC-04

Given a file path passed as directory, when grep_search or file_search runs, then only that file is searched or returned, instead of an 'is not a directory' error.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-04.1 | Unit | grep_search with directory 'src/a.cs', and file_search with a file as directory. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ReadOnlyRepositoryToolsTests" | Matches come only from src/a.cs; file_search returns src/a.cs. |

### AC-05

Given a node_modules folder (excluded by default), when an agent searches from the repository root, then node_modules is skipped. When it names node_modules (or a file inside it, or .git) in grep_search, file_search, list_dir or read_file, then the content is accessible.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-05.1 | Unit | RepositorySandboxTests: ResolveForRead and Resolve behaviour, and EnumerateFiles skipped-folder reporting. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~RepositorySandboxTests" | ResolveForRead accepts excluded paths but rejects outside paths; Resolve still rejects excluded paths; the callback reports node_modules. |
| AT-05.2 | Unit | Tool-level tests: root search versus explicit node_modules for grep and file_search; list_dir node_modules; read_file .git/HEAD; multi-root bin/hidden.txt read. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ReadOnlyRepositoryToolsTests\|FullyQualifiedName~MultiRootReadOnlyToolsTests" | Root searches skip the folder; explicit targets return its content. |

### AC-06

Given excluded folders are readable when named, when write_file, edit_file or delete_file target a path in bin, .git or node_modules, then they still return an error and leave the file unchanged.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-06.1 | Unit | WritableRepositoryToolsTests: the existing ProtectedPaths cases plus a new node_modules write/edit/delete test. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~WritableRepositoryToolsTests" | Every write operation returns 'Error: ' and the file content is unchanged. |

### AC-07

Given a search that finds nothing, when grep_search returns, then the output starts with 'No matches.' and states files searched, files left out by includePattern, binary/too-large files skipped, and excluded folders not searched, with a hint to name them. Zero searched files are called out explicitly. file_search's empty result reports files scanned and excluded folders.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-07.1 | Unit | Empty grep with an includePattern that filters files out, empty grep with a pattern that matches no file, and an empty file_search from the root with node_modules present. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ReadOnlyRepositoryToolsTests" | The summary lines contain the correct counts, the 'No files were searched' warning when applicable, and 'node_modules' in the excluded-folders line. |

### AC-08

Given the reporter's multi-root tools, when grep_search is used, then it behaves the same as the single-root tool (always regex, braces, file target, summary) and exposes no isRegex parameter. A call that still passes isRegex does not fail.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-08.1 | Unit | MultiRootReadOnlyToolsTests regex and brace checks, plus invoking the created AIFunction with an extra isRegex argument. | dotnet test CodeAssistant.WebApp.Tests --filter "FullyQualifiedName~ReadOnlyRepositoryToolsTests\|FullyQualifiedName~MultiRootReadOnlyToolsTests" | Matches are returned and the extra argument causes no error. |

### AC-09

Given all changes, when the full solution test suite runs, then every test passes.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-09.1 | Integration | Run the whole test suite. | dotnet test CodeAssistant.slnx | All tests pass. |

## Relevant files

- `CodeAssistant.Lib/Tools/RepositorySandbox.cs` (modify) — Add ResolveForRead and reporting of skipped excluded folders in EnumerateFiles; keep Resolve strict.
- `CodeAssistant.Lib/Tools/ReadOnlyRepositoryTools.cs` (modify) — Always-regex grep, brace expansion, file targets, read resolve for all read tools, empty-result summaries, descriptions.
- `CodeAssistant.Lib/Tools/MultiRootReadOnlyTools.cs` (modify) — Remove isRegex and align parameter and function descriptions.
- `CodeAssistant.Lib/Tools/WritableRepositoryTools.cs` (reference) — Uses RepositorySandbox.Resolve for writes; must stay strict.
- `CodeAssistant.Lib/Planning/PlannerOptions.cs` (reference) — Default excluded directories and search limits.
- `CodeAssistant.WebApp.Tests/RepositorySandboxTests.cs` (create) — Sandbox read-resolve and enumeration tests.
- `CodeAssistant.WebApp.Tests/ReadOnlyRepositoryToolsTests.cs` (create) — grep_search, file_search, list_dir and read_file behaviour tests.
- `CodeAssistant.WebApp.Tests/MultiRootReadOnlyToolsTests.cs` (modify) — Update the bin-folder expectations and add multi-root regex/brace checks.
- `CodeAssistant.WebApp.Tests/WritableRepositoryToolsTests.cs` (modify) — Show that writes into excluded folders are still rejected.

## Decisions

- The query is always a case-insensitive regular expression, as in ripgrep/Claude Code. The isRegex parameter is removed from both grep_search variants. The descriptions say that plain words work and that special characters ( . ( ) [ ] { } | * + ? ^ $ \ ) must be escaped with a backslash.
- An invalid regex returns 'Error: invalid regular expression: <reason>. Escape special characters with a backslash to search them literally.'
- Brace groups in globs are expanded before they reach the Matcher, including multiple and nested groups. Unbalanced braces are treated literally. Expansion is capped at 256 patterns; above that the tool returns an error.
- grep_search and file_search accept a file as 'directory'. grep_search searches only that file and ignores includePattern. file_search returns the file when the pattern matches its name or the path relative to its folder.
- Read tools (list_dir, read_file, grep_search, file_search) resolve paths with a new RepositorySandbox.ResolveForRead. It keeps the checks for paths outside the repository and links that escape it, but allows explicitly named excluded paths, .git included. Recursive enumeration still skips excluded subfolders below the starting point. RepositorySandbox.Resolve is unchanged, so write tools stay blocked.
- When grep_search finds nothing, it returns 'No matches.' followed by a summary. The summary covers files searched, files left out by includePattern, binary and too-large files skipped, and excluded folders not searched (at most 10 listed), with a hint to name one as 'directory' to search it. It warns explicitly when zero files were searched. file_search's empty result gets the same files-scanned count and excluded-folders line. Non-empty outputs keep their current format.

## Out of scope

- Honouring .gitignore files (only the configured excluded directory names are used).
- A switch to include excluded folders in broad recursive searches.
- Context lines, match-count modes or output modes such as files-only (ripgrep -C/-c/-l).
- Changes to agent prompts or to the write tools' protection rules.
- Changing PlannerOptions defaults or configuration binding.

## Further considerations

1. Agents could be steered further with a short tool-usage line in the planner, implementer and reviewer system prompts, for example 'grep_search queries are regular expressions; an empty result lists what was searched'.
2. Too-large files are still skipped by grep. A later change could stream large files line by line instead of skipping them.
3. A case-sensitive option could be added later if agents need exact-case searches.
