# Plan: Syntax highlighting in the diff viewer

Repository: `D:\dev\CodeAssistant`

## TL;DR

Add syntax highlighting to the Compare tab diff viewer with diff2html's slim UI bundle (curated highlight.js language set). DiffViewer keeps rendering diff2html html() through dangerouslySetInnerHTML; a useEffect then runs Diff2HtmlUI.highlightCode() on the rendered markup. Diffs over 20,000 lines are not highlighted and show a short notice. highlight.js becomes an explicit dependency, jsdom is added as a dev dependency so tests can check the real hljs output in unified and split modes, and the README is updated.

## Findings

- The only diff viewer is ClientApp/src/components/DiffViewer.tsx. It renders diff2html html(patch, {drawFileList, matching:'lines', outputFormat, colorScheme: DARK}) in a useMemo and injects it with dangerouslySetInnerHTML into a .diff-viewer div. Its only consumer is CompareView.tsx (the Compare tab).
- diff2html ^3.5.0 lists highlight.js 11.12.0 as an optional dependency, already present in package-lock.json. The UI layer 'diff2html/lib/ui/js/diff2html-ui-slim' exports Diff2HtmlUI, which bundles a curated hljs language set. new Diff2HtmlUI(target, undefined, config) reads target.innerHTML, and highlightCode() highlights each file using its data-lang, which comes from the file extension.
- main.tsx imports diff2html.min.css, which contains the hljs token colours scoped to the d2h light and dark colour schemes. index.css (lines 831-904) overrides the .diff-viewer .d2h-* styles, including .d2h-code-line-ctn { color: var(--text) }.
- Patches can reach 5,000,000 characters (MaxComparePatchChars), and highlightCode() runs synchronously over every line.
- Client tests are node --test files in ClientApp/tests. compare.test.mjs renders the real DiffViewer with react-dom/server renderToStaticMarkup, where effects don't run. The CompareView tests replace DiffViewer with a stub through harness.mjs. No DOM library is installed, and package.json has no test script.
- tsconfig is strict, with noUnusedLocals and moduleResolution bundler. The build is 'tsc && vite build'. The existing code already imports the CJS path 'diff2html/lib/types', so 'diff2html/lib/...' imports work in both Vite and the CommonJS test harness.

## Acceptance criteria

### AC-01

Given a comparison whose patch contains a file in a supported language (e.g. .ts or .cs), when the Compare tab shows it in unified mode, then the code tokens are wrapped in highlight.js spans (hljs-* classes) and shown in colour.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-01.1 | Unit | Render DiffViewer (unified) with a patch containing a .ts file into a jsdom document, call highlightDiff, and check the .ts lines. | cd CodeAssistant.WebApp/ClientApp && node --test tests/compare.test.mjs | The highlighted markup contains hljs-keyword spans for the .ts lines. |

### AC-02

Given the same comparison, when the user switches to Split mode, then the side-by-side diff is highlighted too.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-02.1 | Unit | Render DiffViewer in split mode into jsdom, call highlightDiff, and check that the side-by-side markup contains hljs spans. | cd CodeAssistant.WebApp/ClientApp && node --test tests/compare.test.mjs | d2h-file-side-diff markup contains hljs-keyword spans. |

### AC-03

Given a patch containing HTML or script text and files in unknown languages, when it is highlighted, then the content stays escaped (no injected elements), the added and removed line markers are kept, and highlighting twice gives the same output.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-03.1 | Unit | After highlightDiff, check that the element has no <script> element, that the escaped script text and the d2h-ins/d2h-del classes are present, and that a second highlightDiff call leaves innerHTML unchanged. | cd CodeAssistant.WebApp/ClientApp && node --test tests/compare.test.mjs | All assertions pass. |

### AC-04

Given a patch with more than 20,000 lines, when it is shown, then it is rendered without syntax highlighting and a notice says highlighting is turned off for large diffs. Patches with 20,000 lines or fewer are highlighted with no notice.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-04.1 | Unit | Render DiffViewer with a patch of MAX_HIGHLIGHT_LINES + 1 lines and with a small patch, and check countLines at the boundary. | cd CodeAssistant.WebApp/ClientApp && node --test tests/compare.test.mjs | The notice appears only for the oversized patch, and a patch of exactly MAX_HIGHLIGHT_LINES lines counts as highlightable. |
| AT-04.2 | Manual | Compare two branches with a very large diff in the Compare tab. | dotnet run --project CodeAssistant.WebApp, open the Compare tab, and compare branches whose diff is over 20,000 lines. | The notice is shown, the diff renders without hljs colours, and the UI stays responsive. |

### AC-05

Given the changes, when the client is built and opened, then the strict TypeScript build succeeds and the token colours are readable on the dark theme, with the added and removed backgrounds still visible.

| Test | Kind | Description | How to run | Expected result |
|------|------|-------------|------------|-----------------|
| AT-05.1 | Integration | Run the full client test suite and the production build. | cd CodeAssistant.WebApp/ClientApp && npm test && npm run build | All tests pass and tsc + vite build complete without errors. |
| AT-05.2 | Manual | Visually check the highlighted diff in the browser in both modes. | dotnet run --project CodeAssistant.WebApp, open the Compare tab, compare two branches with .cs/.ts changes, and toggle Unified/Split. | Keywords, strings and comments are coloured and readable on the dark background, and the added and removed line backgrounds and word-level highlights remain visible. |

## Relevant files

- `CodeAssistant.WebApp/ClientApp/src/components/DiffViewer.tsx` (modify) — Adds the highlightDiff effect, the line-count guard and the notice.
- `CodeAssistant.WebApp/ClientApp/package.json` (modify) — Adds the highlight.js dependency, the jsdom devDependency and the test script.
- `CodeAssistant.WebApp/ClientApp/package-lock.json` (modify) — Lockfile update from npm install.
- `CodeAssistant.WebApp/ClientApp/src/index.css` (modify) — Minimal .diff-viewer tweaks if needed so hljs colours show on the dark theme.
- `CodeAssistant.WebApp/ClientApp/tests/compare.test.mjs` (modify) — jsdom tests for highlighting, escaping, idempotency and the size guard.
- `README.md` (modify) — Documents the syntax highlighting and the size threshold.
- `CodeAssistant.WebApp/ClientApp/src/views/CompareView.tsx` (reference) — The only DiffViewer consumer (passes patch and mode).
- `CodeAssistant.WebApp/ClientApp/src/main.tsx` (reference) — Imports diff2html.min.css, which provides the hljs dark-scheme token colours.
- `CodeAssistant.WebApp/ClientApp/tests/harness.mjs` (reference) — loadComponent transpiles TSX to CommonJS for the tests.

## Decisions

- Use diff2html's slim UI bundle (diff2html/lib/ui/js/diff2html-ui-slim) and its curated language set, a compromise between language coverage and bundle size.
- Skip highlighting when the patch has more than 20,000 lines (exported constant MAX_HIGHLIGHT_LINES in DiffViewer.tsx), and show a .notice saying highlighting is turned off for large diffs.
- Highlighting is always on, with no toggle.
- Keep the static diff2html html() markup as the rendered output and highlight it afterwards in a useEffect that depends on the generated HTML, so a mode or patch change re-renders and re-highlights. The existing server-side render tests are unaffected.
- Add jsdom as a dev dependency so the tests check the real hljs spans on markup produced by DiffViewer.
- Declare highlight.js 11.12.0 as an explicit dependency instead of relying on diff2html's optional one.
- Add an npm 'test' script ('node --test tests/') for convenience.
- Files in unknown languages stay as plain text. diff2html's HTML escaping is kept, because highlightCode() re-highlights each line's textContent through hljs, which escapes its output.

## Out of scope

- A toggle to turn highlighting on or off.
- Highlighting in RunsView's diffStat block or in Markdown code blocks.
- Chunked or asynchronous highlighting of very large diffs.
- Languages outside diff2html's slim highlight.js set.
- Server-side (.NET) changes.

## Further considerations

1. If the bundle grows too much, lazy-load the slim UI bundle with dynamic import() so it's only fetched when the Compare tab shows a diff.
2. The 20,000-line threshold is a constant; it could become a setting if users need it.
3. If highlighting of patches just under the threshold is still slow, consider chunked highlighting per file with requestIdleCallback.
