using System.Text;
using LLMLib;
using LLMLib.DTO;

namespace CodeAssistant.Lib.Agents
{
    internal sealed class AgentConversation
    {
        private readonly ILLMSession _session;
        private readonly Action<string> _onMessage;
        private readonly Action<decimal, decimal> _onUsage;
        private readonly StringBuilder _pending = new();
        private readonly Lock _lock = new();

        public AgentConversation(ILLMSession session, Action<string> onMessage, Action<decimal, decimal> onUsage)
        {
            _session = session;
            _onMessage = onMessage;
            _onUsage = onUsage;
        }

        public void Flush()
        {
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

        public async Task AskAsync(string prompt, CancellationToken cancellationToken)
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
                    case LLMUsageUpdate u:
                        _onUsage(u.ResponseCost, u.SessionCost);
                        break;
                }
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
