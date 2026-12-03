import { useEffect, useMemo, useRef } from 'react';
import { html } from 'diff2html';
import { ColorSchemeType } from 'diff2html/lib/types';
import { Diff2HtmlUI } from 'diff2html/lib/ui/js/diff2html-ui-slim';
import type { DiffViewMode } from '../types';

export const MAX_HIGHLIGHT_LINES = 20000;

export function countLines(patch: string): number {
  if (patch.length === 0) return 0;
  let count = 0;
  let pos = -1;
  while ((pos = patch.indexOf('\n', pos + 1)) !== -1) count++;
  return patch.endsWith('\n') ? count : count + 1;
}

export function highlightDiff(target: HTMLElement): void {
  if (target.dataset.highlighted === 'true') return;
  new Diff2HtmlUI(target, undefined, {
    highlight: true,
    colorScheme: ColorSchemeType.DARK,
    drawFileList: true,
    matching: 'lines',
  }).highlightCode();
  target.dataset.highlighted = 'true';
}

export function DiffViewer({ patch, mode }: { patch: string; mode: DiffViewMode }) {
  // diff2html escapes diff content, and hljs escapes its output, so injecting the HTML is safe.
  const __html = useMemo(
    () =>
      html(patch, {
        drawFileList: true,
        matching: 'lines',
        outputFormat: mode === 'split' ? 'side-by-side' : 'line-by-line',
        colorScheme: ColorSchemeType.DARK,
      }),
    [patch, mode],
  );
  const highlight = useMemo(() => countLines(patch) <= MAX_HIGHLIGHT_LINES, [patch]);
  const ref = useRef<HTMLDivElement>(null);
  const lastHtml = useRef<string | null>(null);

  useEffect(() => {
    const el = ref.current;
    if (!el) return;
    // React replaced the markup, so the previous highlight flag is stale.
    if (lastHtml.current !== __html) {
      delete el.dataset.highlighted;
      lastHtml.current = __html;
    }
    if (highlight) highlightDiff(el);
  }, [__html, highlight]);

  return (
    <>
      {!highlight && (
        <div className="notice">
          Syntax highlighting is turned off for diffs over {MAX_HIGHLIGHT_LINES.toLocaleString('en-US')} lines.
        </div>
      )}
      <div ref={ref} className="diff-viewer" dangerouslySetInnerHTML={{ __html }} />
    </>
  );
}
