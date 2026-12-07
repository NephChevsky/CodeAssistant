using System.Diagnostics;
using System.Text;
using LLMLib;
using LLMLib.DTO;

namespace CodeAssistant.Lib.Agents
{
    internal sealed class AgentConversation
    {
        private static readonly TimeSpan DefaultReasoningFlushInterval = TimeSpan.FromMilliseconds(250);

        private readonly ILLMSession _session;
        private readonly Action<string> _onMessage;
        private readonly Action<decimal, decimal> _onUsage;
        private readonly Action<string>? _onReasoning;
        private readonly Action<string>? _onToolStarted;
        private readonly TimeSpan _reasoningFlushInterval;
        private readonly StringBuilder _pending = new();
        private readonly StringBuilder _pendingReasoning = new();
        private readonly Lock _lock = new();
        private long _lastReasoningFlush = Stopwatch.GetTimestamp();

        public AgentConversation(
            ILLMSession session,
            Action<string> onMessage,
            Action<decimal, decimal> onUsage,
            Action<string>? onReasoning = null,
            Action<string>? onToolStarted = null,
            TimeSpan? reasoningFlushInterval = null)
        {
            _session = session;
            _onMessage = onMessage;
            _onUsage = onUsage;
            _onReasoning = onReasoning;
            _onToolStarted = onToolStarted;
            _reasoningFlushInterval = reasoningFlushInterval ?? DefaultReasoningFlushInterval;
        }

        public void Flush()
        {
            FlushReasoning();

            string text;
            lock (_lock)
            {
                text = _pending.ToString();
                _pending.Clear();
            }

            if (!string.IsNullOrWhiteSpace(text))
            {
                _onMessage(text.Trim());
            }
        }

        public void FlushReasoning()
        {
            string text;
            lock (_lock)
            {
                text = _pendingReasoning.ToString();
                _pendingReasoning.Clear();
                _lastReasoningFlush = Stopwatch.GetTimestamp();
            }

            if (text.Length > 0)
            {
                _onReasoning?.Invoke(text);
            }
        }

        public async Task AskAsync(string prompt, CancellationToken cancellationToken)
        {
            try
            {
                await foreach (LLMStreamItem item in _session.AskStreamingAsync(prompt, cancellationToken: cancellationToken))
                {
                    switch (item)
                    {
                        case LLMTextChunk t:
                            lock (_lock)
                            {
                                _pending.Append(t.Text);
                            }
                            break;
                        case LLMReasoningChunk r:
                            bool due;
                            lock (_lock)
                            {
                                _pendingReasoning.Append(r.Text);
                                due = _reasoningFlushInterval <= TimeSpan.Zero
                                    || Stopwatch.GetElapsedTime(_lastReasoningFlush) >= _reasoningFlushInterval;
                            }
    
                            if (due)
                            {
                                FlushReasoning();
                            }
                            break;
                        case LLMToolCallStarted t:
                            Flush();
                            _onToolStarted?.Invoke(t.ToolName);
                            break;
                        case LLMUsageUpdate u:
                            _onUsage(u.ResponseCost, u.SessionCost);
                            break;
                    }
                }
            }
            catch
            {
                FlushReasoning();
                throw;
            }

            Flush();
        }

        public async Task<T> AwaitCompletionAsync<T>(string prompt, Func<T?> takeResult, string reminder, int maxReminders, CancellationToken cancellationToken)
            where T : class
        {
            await AskAsync(prompt, cancellationToken);
            for (int reminders = 0; ; reminders++)
            {
                if (takeResult() is { } result)
                {
                    return result;
                }

                if (reminders >= maxReminders)
                {
                    throw new InvalidOperationException($"The agent did not complete the phase after {reminders} reminder(s).");
                }

                await AskAsync(reminder, cancellationToken);
            }
        }
    }
}
