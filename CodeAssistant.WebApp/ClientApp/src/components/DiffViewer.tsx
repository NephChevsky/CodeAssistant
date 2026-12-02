import { useMemo } from 'react';
import { html } from 'diff2html';
import { ColorSchemeType } from 'diff2html/lib/types';
import type { DiffViewMode } from '../types';

export function DiffViewer({ patch, mode }: { patch: string; mode: DiffViewMode }) {
  // diff2html escapes diff content, so injecting its HTML is safe.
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
  return <div className="diff-viewer" dangerouslySetInnerHTML={{ __html }} />;
}
