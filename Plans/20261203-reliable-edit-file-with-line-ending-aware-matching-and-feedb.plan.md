# Plan: Reliable edit_file with line-ending-aware matching and feedback

Repository: `D:\dev\CodeAssistant`

## TL;DR

Make edit_file work like Claude's str_replace. Matching ignores line-ending differences only (exact otherwise), and the file's main line ending and UTF-8 BOM are kept. Ambiguous and not-found errors explain why (match line numbers, whitespace-only mismatch with its line). A successful edit returns the edited lines with 3 lines of context and line numbers, plus a targeted indentation warning. write_file also keeps an existing file's line endings and BOM when it overwrites. The matching and formatting logic goes into a new pure helper. WritableRepositoryTools only reads, writes and verifies paths.

## Findings

- EditFile (WritableRepositoryTools.cs lines 91-123) reads with a StreamReader, which drops the BOM. It matches with an exact ordinal IndexOf and writes through ReplaceFile, whose StreamWriter writes UTF-8 with no BOM. So it silently removes BOMs, and multi-line oldText sent with \n never matches CRLF files.
- read_file (ReadOnlyRepositoryTools.ReadFileCore) uses File.ReadAllLines and prints 'N: text', so agents never see CRLF. The user decided read_file stays unchanged.
- The current messages are 'Error: oldText has N matches in '<rel>'.' and 'Edited <rel> (N replacement(s)).'. Tests assert the 'Error: ' / 'Edited ' / 'Wrote ' prefixes.
- write_file writes the content as given, with no BOM. Sending \n into a CRLF file produces a whole-file line-ending change or mixed endings.
- Files written through run_command are already committed: IntegrateTaskAsync uses CommitAllAsync (git status), and FilesChanged comes from git. run_command already uses pwsh 7. Neither needs work.
- edit_file and write_file are exposed only to implementers, through CreateImplementerTools. Reviewers and reporters don't get them, and ImplementationRunnerAgentTests asserts this.
- WritableRepositoryTools is internal and the test project already uses it directly, so internals are visible to the tests.

## Acceptance criteria

### AC-01

Given a CRLF file, when edit_file is called with a multi-line oldText and newText using \n line breaks that otherwise match exactly, then the edit succeeds, every line break in the file (including the inserted ones) is still CRLF, and text outside the replaced region is unchanged byte-for-byte, including in mixed-ending files.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Unit | Write a CRLF file, edit it with a \n multi-line oldText/newText, and inspect the bytes. | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~WritableRepositoryToolsTests" | The result starts with 'Edited ', and the file contains the new text with CRLF and no lone LF. |
| AT-01.2 | Unit | Mixed-ending file: edit one region and compare the untouched lines' bytes. | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~WritableRepositoryToolsTests" | The bytes outside the replaced region are identical to the original. |

### AC-02

Given a UTF-8 file with a BOM, when edit_file succeeds, then the file still starts with the BOM.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Unit | Write a file with a BOM, edit it, and check the first three bytes. | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~WritableRepositoryToolsTests" | The bytes start with EF BB BF and the content holds the replacement. |

### AC-03

Given oldText that occurs more than once, when edit_file is called without replaceAll, then it returns an error starting with 'Error: ' that lists the starting line number of each match and suggests adding context or using replaceAll, and the file is unchanged.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Unit | A file with the anchor on lines 2 and 5; edit without replaceAll. | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~WritableRepositoryToolsTests" | The error contains '2' and '5' as line numbers plus the replaceAll hint, and the file content is unchanged. |

### AC-04

Given oldText that is not in the file, when edit_file is called, then the error says the text would match at line N if only indentation or whitespace differs; otherwise it says the text is not in the file (line endings already ignored) and suggests re-reading with read_file. The file is unchanged.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-04.1 | Unit | An oldText with different indentation from line 3 of the file. | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~WritableRepositoryToolsTests" | The error starts with 'Error: ' and mentions line 3 and whitespace; the file is unchanged. |
| AT-04.2 | Unit | An oldText that is entirely absent. | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~WritableRepositoryToolsTests" | The error starts with 'Error: ' and mentions read_file; the file is unchanged. |

### AC-05

Given a successful edit_file call, then the result starts with 'Edited <path> (N replacement(s)).' and shows the resulting lines in 'N: text' format with up to 3 context lines before and after each replaced region. With replaceAll, at most 5 regions are shown, with a note when more were left out.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-05.1 | Unit | Edit line 5 of a 10-line file and check the output lines. | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~WritableRepositoryToolsTests" | The output contains '2: ' through '8: ' with the new text on line 5, and no '1: ' or '9: '. |
| AT-05.2 | Unit | replaceAll over several far-apart occurrences. | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~WritableRepositoryToolsTests" | The output lists the replaced regions with line numbers, and the existing 'new new' assertion still passes. |

### AC-06

Given an oldText that starts mid-line and a newText that starts with spaces or tabs, when edit_file succeeds, then the result has a 'Warning:' line about indentation. A normal whole-line edit gives no warning.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-06.1 | Unit | Line '    var x = 1;': oldText 'x = 1;', newText '    x = 2;'; then a separate whole-line edit. | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~WritableRepositoryToolsTests" | The first result contains 'Warning:' and the second does not. |

### AC-07

Given an oldText equal to newText (after line-ending normalisation), when edit_file is called, then it returns an error starting with 'Error: ' and does not write the file.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-07.1 | Unit | Call edit_file with identical oldText and newText on a CRLF file, with newText using \n. | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~WritableRepositoryToolsTests" | The result starts with 'Error: ' and the file bytes are unchanged. |

### AC-08

Given an existing file with CRLF line endings and/or a BOM, when write_file overwrites it with \n content, then the new file uses CRLF and keeps the BOM. A new file is written exactly as given with no BOM.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-08.1 | Unit | Overwrite a CRLF file with a BOM using \n content; also create a new file with \n content. | dotnet test CodeAssistant.WebApp.Tests --no-build --filter "FullyQualifiedName~WritableRepositoryToolsTests" | The overwritten file has the BOM and only CRLF line breaks; the new file has no BOM and only LF; both results start with 'Wrote '. |

### AC-09

Given the change, then existing behaviour is preserved: protected, .git and outside paths are still rejected; uniqueness is still required unless replaceAll; reviewers still have no edit_file; the README describes the new edit_file and write_file behaviour; and the full test suite passes.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-09.1 | Integration | Run the full test suite. | dotnet build CodeAssistant.WebApp.Tests; dotnet test CodeAssistant.WebApp.Tests --no-build | All tests pass. |
| AT-09.2 | Manual | Read the README section on the implementer file tools. | Open README.md near the write_file/edit_file/delete_file paragraph. | It describes line-ending-insensitive matching, line-ending and BOM preservation, the error details, the success snippet and the indentation warning. |

## Relevant files

- `CodeAssistant.Lib/Tools/TextFileEdit.cs` (create) — Pure helper: decode/encode (BOM, main line ending), line-ending-insensitive matching, diagnostics, snippet and warning.
- `CodeAssistant.Lib/Tools/WritableRepositoryTools.cs` (modify) — EditFile/WriteFile use the helper; ReplaceFile writes bytes; tool descriptions updated.
- `CodeAssistant.WebApp.Tests/WritableRepositoryToolsTests.cs` (modify) — Focused tests for line endings, BOM, errors, snippets, warning, and write_file preservation.
- `README.md` (modify) — Document the edit_file and write_file behaviour.
- `CodeAssistant.Lib/Tools/ReadOnlyRepositoryTools.cs` (reference) — The 'N: text' line format the snippet reuses; unchanged by decision.
- `CodeAssistant.WebApp.Tests/ImplementationRunnerAgentTests.cs` (reference) — Asserts reviewers have no edit_file; must keep passing.

## Decisions

- Matching ignores line-ending differences only (CRLF and LF are treated alike) and is exact otherwise. Fuzzy whitespace matching is never applied (user choice).
- Text outside the replaced region keeps its original bytes. Inserted text uses the file's main line ending (whichever of CRLF or LF is used by most line breaks). A file with no line breaks uses CRLF only if newText contains CRLF, otherwise LF. An existing UTF-8 BOM is kept.
- write_file, when overwriting an existing file, converts the content's line breaks to the existing file's main line ending (only if that file has line breaks) and keeps its UTF-8 BOM. New files are written exactly as given, with no BOM.
- A successful edit returns 'Edited <rel> (N replacement(s)).' followed by the resulting lines in read_file's 'N: text' format, with 3 lines of context before and after. With replaceAll, at most 5 regions are shown (overlapping ones merged), with a note when more were left out. The total snippet is capped at about 8,000 characters.
- The indentation warning fires only when the match starts after non-whitespace text on its line and newText starts with a space or tab.
- An ambiguous match lists the starting line numbers (at most 10) and suggests adding surrounding lines or using replaceAll.
- Not found: if oldText matches when leading and trailing whitespace on each line is ignored, the error names the line and says indentation or whitespace differs. Otherwise it says the text is not in the file and suggests re-reading it with read_file. The file is never changed.
- oldText equal to newText after line-ending normalisation is rejected and nothing is written.
- No multi-edit, no change to read_file, no change to the implementer prompt (user choices). The improved guidance goes into the edit_file and write_file tool and parameter descriptions instead.
- The logic lives in a new internal static helper (TextFileEdit) so the security-sensitive file code in WritableRepositoryTools stays small.

## Out of scope

- Fuzzy or whitespace-tolerant replacement (whitespace is only used for diagnostics).
- Multi-edit or batch replacement in a single call.
- Changes to read_file output (no CRLF/BOM indication).
- Changes to the implementer, reviewer or other prompt files.
- Blocking or discouraging file edits through run_command.
- Non-UTF-8 encodings (UTF-16, legacy code pages).
- Committing files changed via run_command and pwsh 5.1 BOM behaviour, both already resolved by per-task worktrees and the pwsh 7 change.

## Further considerations

1. If agents still edit files through run_command, revisit adding prompt guidance (declined for now).
2. A multi-edit variant could cut the number of calls for large refactors later.
3. read_file could later flag CRLF or BOM files if line-ending confusion continues in other tools.
4. Consider a size limit for files edited by edit_file and write_file, like read_file's MaxFileBytes.
