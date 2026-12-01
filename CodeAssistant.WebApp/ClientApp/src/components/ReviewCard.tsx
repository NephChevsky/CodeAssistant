import { useState, type ReactNode } from 'react';
import { errorMessage } from '../hub';
import { Markdown } from './Markdown';

type ReviewCardProps = {
  title: string;
  markdown: string;
  active: boolean;
  verdict?: string;
  onReview: (approved: boolean, feedback: string) => Promise<void>;
  approveLabel?: string;
  extra?: ReactNode;
  disabled?: boolean;
  extraActions?: ReactNode;
};

export function ReviewCard({ title, markdown, active, verdict, onReview, approveLabel = 'Approve', extra, disabled = false, extraActions }: ReviewCardProps) {
  const [feedback, setFeedback] = useState('');
  const [sending, setSending] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function review(approved: boolean) {
    setSending(true);
    setError(null);
    try {
      await onReview(approved, feedback.trim());
    } catch (err) {
      setError(errorMessage(err));
    } finally {
      setSending(false);
    }
  }

  return (
    <div className="card review">
      <p className="card-title">{title}</p>
      <div className="plan-document">
        <Markdown text={markdown} />
      </div>
      {extra}
      {verdict !== undefined ? (
        <p className="answer">{verdict}</p>
      ) : (
        active && (
          <div className="review-actions">
            <textarea value={feedback} rows={3} placeholder="What should change?" disabled={sending} onChange={(e) => setFeedback(e.target.value)} />
            <div className="inline-form">
              <button disabled={disabled || sending || !feedback.trim()} onClick={() => review(false)}>
                Request changes
              </button>
              {extraActions}
              <button className="primary" disabled={disabled || sending} onClick={() => review(true)}>
                {approveLabel}
              </button>
            </div>
          </div>
        )
      )}
      {error && <p className="error">{error}</p>}
    </div>
  );
}
