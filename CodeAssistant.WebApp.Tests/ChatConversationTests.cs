using System.Runtime.CompilerServices;
using CodeAssistant.Lib.Prompts;
using CodeAssistant.WebApp.Models;
using CodeAssistant.WebApp.Services;
using LLMLib;
using LLMLib.DTO;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public sealed class ChatConversationTests : IDisposable
    {
        private readonly string _promptDirectory = Path.Combine(Path.GetTempPath(), "ChatConversationTests-" + Guid.NewGuid().ToString("N"));

        public ChatConversationTests()
        {
            Directory.CreateDirectory(_promptDirectory);
        }

        public void Dispose()
        {
            Directory.Delete(_promptDirectory, recursive: true);
        }

        [Fact]
        public async Task SendAsync_MapsTextAndUsageInStreamOrder()
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            await using FakeLLMService service = new();
            await using ChatConversation chat = await ChatConversation.CreateAsync(service, new PromptLibrary(_promptDirectory), new ChatSettings(true, null, null), timeout.Token);
            List<ChatChunk> chunks = [];

            await foreach (ChatChunk chunk in chat.SendAsync("hello", timeout.Token))
            {
                chunks.Add(chunk);
            }

            Assert.Equal(
                [
                    new ChatChunk(ChatChunkKind.Text, "Hi"),
                    new ChatChunk(ChatChunkKind.Usage, string.Empty, null, 0.02m, 0.05m),
                    new ChatChunk(ChatChunkKind.Text, "!"),
                ],
                chunks);
        }

        [Fact]
        public async Task SendAsync_MapsReasoningAndToolStarted()
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            await using FakeLLMService service = new([new LLMReasoningChunk("hmm"), new LLMToolCallStarted(ToolName: "read_file", ToolCallId: "call-1"), new LLMTextChunk("hi")]);
            await using ChatConversation chat = await ChatConversation.CreateAsync(service, new PromptLibrary(_promptDirectory), new ChatSettings(true, null, null), timeout.Token);
            List<ChatChunk> chunks = [];

            await foreach (ChatChunk chunk in chat.SendAsync("hello", timeout.Token))
            {
                chunks.Add(chunk);
            }

            Assert.Equal(
                [
                    new ChatChunk(ChatChunkKind.Reasoning, "hmm"),
                    new ChatChunk(ChatChunkKind.ToolStarted, string.Empty, "read_file"),
                    new ChatChunk(ChatChunkKind.Text, "hi"),
                ],
                chunks);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CreateAsync_UsesEditedFileAccessPromptInSessionSystemMessage(bool productionMode)
        {
            const string editedTemplate = "Edited file access: {{read_file}} and {{list_dir}}.";
            File.WriteAllText(Path.Combine(_promptDirectory, PromptNames.ChatFileAccess), editedTemplate);
            PromptLibrary prompts = new(_promptDirectory);
            await using FakeLLMService service = new();
            await using ChatConversation chat = await ChatConversation.CreateAsync(
                service,
                prompts,
                new ChatSettings(productionMode, null, null),
                CancellationToken.None);

            const string expectedRenderedFileAccess = "Edited file access: read_file and list_dir.";
            string expectedSystemMessage = productionMode
                ? prompts.Render(PromptNames.ChatProduction) + "\n\n" + expectedRenderedFileAccess
                : expectedRenderedFileAccess;

            Assert.NotNull(service.SessionOptions);
            Assert.Equal(expectedSystemMessage, service.SessionOptions!.SystemMessage);
            Assert.Contains("read_file", expectedSystemMessage);
            Assert.Contains("list_dir", expectedSystemMessage);
            Assert.DoesNotContain("{{", service.SessionOptions.SystemMessage);
        }

        private sealed class FakeLLMService(IReadOnlyList<LLMStreamItem>? items = null) : ILLMService
        {
            public LLMSessionOptions? SessionOptions { get; private set; }

            public Task<ILLMSession> CreateSessionAsync(LLMSessionOptions? options = null, CancellationToken cancellationToken = default)
            {
                SessionOptions = options;
                return Task.FromResult<ILLMSession>(new FakeLLMSession(items));
            }

            public Task<ILLMSession?> OpenSessionAsync(string sessionId, LLMSessionOptions? options = null, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public Task<IReadOnlyList<ChatSessionInfo>> GetSessionsAsync(CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public Task<bool> DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class FakeLLMSession(IReadOnlyList<LLMStreamItem>? items = null) : ILLMSession
        {
            public string SessionId => "test-session";
            public decimal SessionCost => 0.05m;

            public async IAsyncEnumerable<LLMStreamItem> AskStreamingAsync(string prompt, IReadOnlyList<ChatAttachment>? attachments = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                foreach (LLMStreamItem item in items ?? [new LLMTextChunk("Hi"), new LLMUsageUpdate(0.02m, 0.05m), new LLMTextChunk("!")])
                {
                    yield return item;
                }
            }

            public Task<IReadOnlyList<ChatMessageInfo>> GetMessagesAsync(CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
