using System.Runtime.CompilerServices;
using CodeAssistant.Lib.Agents;
using LLMLib;
using LLMLib.DTO;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public sealed class AgentConversationTests
    {
        [Fact]
        public async Task AskAsync_FlushesReasoningAtBoundariesInOrder_WhenIntervalIsMaxValue()
        {
            ScriptedSession session = new(
            [
                new LLMReasoningChunk("a"),
                new LLMReasoningChunk("b"),
                new LLMTextChunk("Hello"),
                new LLMToolCallStarted(ToolName: "read_file", ToolCallId: "call-1"),
                new LLMReasoningChunk("c"),
                new LLMReasoningChunk("d"),
            ]);
            List<string> events = [];
            List<string> reasoning = [];
            AgentConversation conversation = new(
                session,
                onMessage: m => events.Add("message:" + m),
                onUsage: (_, _) => { },
                onReasoning: r => { events.Add("reasoning:" + r); reasoning.Add(r); },
                onToolStarted: t => events.Add("toolStarted:" + t),
                reasoningFlushInterval: TimeSpan.MaxValue);

            await conversation.AskAsync("go", CancellationToken.None);

            Assert.Equal(["reasoning:ab", "message:Hello", "toolStarted:read_file", "reasoning:cd"], events);
            Assert.Equal("abcd", string.Concat(reasoning));
        }

        [Fact]
        public async Task AskAsync_DeliversEachReasoningChunkImmediately_WhenIntervalIsZero()
        {
            ScriptedSession session = new(
            [
                new LLMReasoningChunk("one "),
                new LLMReasoningChunk(" two"),
                new LLMReasoningChunk("\nthree"),
            ]);
            List<string> reasoning = [];
            AgentConversation conversation = new(
                session,
                onMessage: _ => { },
                onUsage: (_, _) => { },
                onReasoning: reasoning.Add,
                reasoningFlushInterval: TimeSpan.Zero);

            await conversation.AskAsync("go", CancellationToken.None);

            Assert.Equal(["one ", " two", "\nthree"], reasoning);
        }

        [Fact]
        public async Task AskAsync_FlushesPendingReasoningAndRethrows_WhenStreamFails()
        {
            ScriptedSession session = new(
                [new LLMReasoningChunk("a"), new LLMReasoningChunk("b")],
                throwAtEnd: new InvalidOperationException("boom"));
            List<string> reasoning = [];
            AgentConversation conversation = new(
                session,
                onMessage: _ => { },
                onUsage: (_, _) => { },
                onReasoning: reasoning.Add,
                reasoningFlushInterval: TimeSpan.MaxValue);

            await Assert.ThrowsAsync<InvalidOperationException>(() => conversation.AskAsync("go", CancellationToken.None));

            Assert.Equal(["ab"], reasoning);
        }

        private sealed class ScriptedSession(IReadOnlyList<LLMStreamItem> items, Exception? throwAtEnd = null) : ILLMSession
        {
            public string SessionId => "test-session";
            public decimal SessionCost => 0m;

            public async IAsyncEnumerable<LLMStreamItem> AskStreamingAsync(string prompt, IReadOnlyList<ChatAttachment>? attachments = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                foreach (LLMStreamItem item in items)
                {
                    await Task.Yield();
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return item;
                }

                if (throwAtEnd is not null)
                {
                    throw throwAtEnd;
                }
            }

            public Task<IReadOnlyList<ChatMessageInfo>> GetMessagesAsync(CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
