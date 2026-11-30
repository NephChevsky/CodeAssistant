import { useState, type ReactNode } from 'react';
import { errorMessage } from '../hub';
import type { PendingQuestion } from '../types';

type QuestionCardProps = {
  question: PendingQuestion;
  answer?: string;
  active: boolean;
  onAnswer: (value: string) => Promise<void>;
  extra?: ReactNode;
};

export function QuestionCard({ question, answer: previousAnswer, active, onAnswer, extra }: QuestionCardProps) {
  const [text, setText] = useState('');
  const [sending, setSending] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function answer(value: string) {
    setSending(true);
    setError(null);
    try {
      await onAnswer(value);
    } catch (err) {
      setError(errorMessage(err));
    } finally {
      setSending(false);
    }
  }

  const pending = previousAnswer === undefined && active;

  return (
    <div className="card">
      <p className="card-title">{question.question}</p>
      {extra}
      {previousAnswer !== undefined ? (
        <p className="answer">{previousAnswer || '(skipped)'}</p>
      ) : (
        pending && (
          <>
            {question.choices.length > 0 && (
              <div className="choices">
                {question.choices.map((choice) => (
                  <button key={choice} disabled={sending} onClick={() => answer(choice)}>
                    {choice}
                  </button>
                ))}
              </div>
            )}
            <div className="inline-form">
              {question.allowFreeform && (
                <input
                  value={text}
                  placeholder="Your answer"
                  disabled={sending}
                  onChange={(e) => setText(e.target.value)}
                  onKeyDown={(e) => e.key === 'Enter' && text.trim() && answer(text.trim())}
                />
              )}
              {question.allowFreeform && (
                <button className="primary" disabled={sending || !text.trim()} onClick={() => answer(text.trim())}>
                  Answer
                </button>
              )}
              <button disabled={sending} onClick={() => answer('')}>
                Skip
              </button>
            </div>
          </>
        )
      )}
      {error && <p className="error">{error}</p>}
    </div>
  );
}
