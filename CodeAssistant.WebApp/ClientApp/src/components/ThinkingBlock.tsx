import { useEffect, useRef, useState, type ReactNode } from 'react';

export function ThinkingBlock({ text, live, label }: { text: string; live: boolean; label?: ReactNode }) {
  const [open, setOpen] = useState(live);
  const wasLive = useRef(live);
  const bodyRef = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (wasLive.current && !live) setOpen(false);
    wasLive.current = live;
  }, [live]);

  useEffect(() => {
    const body = bodyRef.current;
    if (live && open && body) body.scrollTop = body.scrollHeight;
  }, [text, live, open]);

  return (
    <details className="message-reasoning" open={open} onToggle={e => setOpen(e.currentTarget.open)}>
      <summary>
        {label}
        {label ? ' ' : null}
        {live ? <><span className="reasoning-pulse" />Thinking…</> : 'Thought'}
      </summary>
      <div className="reasoning-body" ref={bodyRef}>{text}</div>
    </details>
  );
}
