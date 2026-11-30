using System.Collections.Concurrent;
using System.Threading.Channels;
using System.Text.Json;
using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using CodeAssistant.WebApp.Hubs;
using CodeAssistant.WebApp.Models;
using CodeAssistant.WebApp.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public class ImplementationRunTests
    {
        [Fact]
        public async Task Run_StreamsOrderedEvents_ReplaysSnapshot_AndResolvesInteractions()
        {
            RecordingHub hub = new();
            InteractionRunner runner = new();
            await using ImplementationRun run = new(hub, NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", [new PlanTask { Id = "T1" }]);
            run.Start(runner, new ImplementationRequest { RepositoryRoot = "repo", PlanMarkdownPath = "plan.plan.md" });

            var questionEvent = await hub.Client.ReadThroughAsync("question");
            PendingQuestion question = Assert.IsType<PendingQuestion>(questionEvent.Data);
            Assert.Equal("Choose?", question.Question);
            RunSnapshot waiting = run.Snapshot();
            Assert.Equal(new[] { "state", "message", "usage", "taskStatus", "question" }, waiting.Events.Select(e => e.Type));
            Assert.True(waiting.Summary.Active);
            Assert.Equal(0.25m, waiting.Summary.Cost);
            Assert.Equal(1, waiting.Summary.DoneCount);
            run.Answer(question.Id, "yes");

            await hub.Client.ReadThroughAsync("finalReview");
            HubException emptyException = Assert.Throws<HubException>(() => run.Review(false, ""));
            Assert.Equal("Explain what should change.", emptyException.Message);
            HubException exception = Assert.Throws<HubException>(() => run.Review(false, "  "));
            Assert.Equal("Explain what should change.", exception.Message);
            Assert.True(run.Snapshot().Summary.Active);
            run.Review(false, "Please revise");
            await hub.Client.ReadThroughAsync("finished");

            Assert.Equal("yes", runner.Answer);
            Assert.Equal(new PlanReview(false, "Please revise"), runner.Review);
            RunSnapshot snapshot = run.Snapshot();
            Assert.False(snapshot.Summary.Active);
            Assert.Equal("completed", snapshot.Summary.State);
            Assert.Equal(new[] { "state", "message", "usage", "taskStatus", "question", "questionAnswered", "finalReview", "reviewed", "finished" }, snapshot.Events.Select(e => e.Type));
            Assert.Equal(Enumerable.Range(1, snapshot.Events.Count).Select(n => (long)n), snapshot.Events.Select(e => e.Seq));
            var sent = hub.Client.Sent.ToArray();
            Assert.Equal($"run:{run.RunId}", hub.GroupName);
            Assert.All(sent, item =>
            {
                Assert.Equal("RunEvent", item.Method);
                Assert.Equal(run.RunId, item.Args[0]);
                Assert.Equal(2, item.Args.Length);
            });
            Assert.Equal(snapshot.Events, sent.Select(item => Assert.IsType<RunEvent>(item.Args[1])));
            JsonElement finished = JsonSerializer.SerializeToElement(snapshot.Events[^1].Data);
            Assert.Equal("completed", finished.GetProperty("outcome").GetString());
            Assert.Equal("all done", finished.GetProperty("message").GetString());
        }

        [Fact]
        public async Task SaturatedLog_DropsOldestVerboseEvents_TruncatesText_AndPreservesSequence()
        {
            RecordingHub hub = new();
            ImplementationOptions options = new() { MaxRunEvents = 3, MaxEventTextChars = 5 };
            await using ImplementationRun run = new(hub, NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", [], options);
            run.OnStateChanged(RunState.Running);
            run.OnAgentFinished("agent", "abcdefghij");
            for (int i = 0; i < 10; i++) run.OnAgentMessage("agent", "abcdefghij");
            run.OnAgentMessage("agent", "abcd\U0001F600z");
            run.OnToolInvoked("agent", "tool", "abcdefghij");
            RunSnapshot snapshot = run.Snapshot();
            Assert.Contains(snapshot.Events, e => e.Type == "state");
            Assert.Contains(snapshot.Events, e => e.Type == "agentFinished");
            Assert.Equal(3, snapshot.Events.Count);
            Assert.True(snapshot.Events.Zip(snapshot.Events.Skip(1), (a, b) => a.Seq < b.Seq).All(x => x));
            Assert.Equal(14, snapshot.Events[^1].Seq);
            Assert.Equal("abcde… (truncated 5 characters)", JsonSerializer.SerializeToElement(snapshot.Events[^1].Data).GetProperty("summary").GetString());
            Assert.Equal("abcde… (truncated 5 characters)", JsonSerializer.SerializeToElement(snapshot.Events.Single(e => e.Type == "agentFinished").Data).GetProperty("summary").GetString());
        }

        [Fact]
        public async Task Truncation_DoesNotSplitSurrogatePairs()
        {
            await using ImplementationRun run = new(new RecordingHub(), NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", [], new ImplementationOptions { MaxEventTextChars = 5 });
            run.OnAgentMessage("agent", "abcd\U0001F600z");
            JsonElement data = JsonSerializer.SerializeToElement(run.Snapshot().Events.Single().Data);
            Assert.Equal("abcd\u2026 (truncated 3 characters)", data.GetProperty("markdown").GetString());
        }

        [Fact]
        public async Task CriticalEventsRemainWhenTheyAloneExceedLimit()
        {
            await using ImplementationRun run = new(new RecordingHub(), NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", [], new ImplementationOptions { MaxRunEvents = 1 });
            run.OnStateChanged(RunState.Running);
            run.OnAgentFinished("a", "done");
            run.OnAgentMessage("a", "discarded");
            Assert.Equal(new[] { "state", "agentFinished" }, run.Snapshot().Events.Select(e => e.Type));
        }

        [Fact]
        public async Task FinalReview_ClipsDisplayText_AndPreservesWireEnumShape()
        {
            await using ImplementationRun run = new(new RecordingHub(), NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", [], new ImplementationOptions { MaxEventTextChars = 5 });
            FeaturePlan plan = new() { Title = "abcdefghij", Phases = [new PlanPhase { Tasks = [new PlanTask { Id = "T1", Status = PlanTaskStatus.Done }] }] };
            using CancellationTokenSource cancellation = new();
            Task<PlanReview> review = run.ReviewRunAsync(new RunReview("abcdefghij", "abcdefghij", plan, "branch", "path"), cancellation.Token);
            JsonElement data = JsonSerializer.SerializeToElement(run.Snapshot().Events.Single().Data);
            Assert.Equal("abcde… (truncated 5 characters)", data.GetProperty("summary").GetString());
            Assert.Equal("abcde… (truncated 5 characters)", data.GetProperty("plan").GetProperty("title").GetString());
            Assert.Equal("done", data.GetProperty("plan").GetProperty("phases")[0].GetProperty("tasks")[0].GetProperty("status").GetString());
            Assert.Equal("abcdefghij", plan.Title);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => review);
        }

        [Fact]
        public async Task SlowClient_DoesNotBlockCallbacks_AndReplayRetainsDroppedLiveEvents()
        {
            RecordingHub hub = new(blockSends: true);
            ImplementationOptions options = new() { MaxRunEvents = 2 };
            await using ImplementationRun run = new(hub, NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", [], options);
            try
            {
                run.OnAgentMessage("agent", "first");
                await hub.Client.SendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Run(() => { for (int i = 0; i < 1000; i++) run.OnAgentMessage("agent", $"message {i}"); }).WaitAsync(TimeSpan.FromSeconds(5));
                using CancellationTokenSource questionCancellation = new();
                Task<string> answer = run.AskUserAsync(new PlannerQuestion("Question?", ["yes"], false), questionCancellation.Token);
                RunSnapshot replay = run.Snapshot();
                Assert.Equal(2, replay.Events.Count);
                Assert.Contains(replay.Events, e => e.Type == "question");
                Assert.Single(hub.Client.Sent);
                questionCancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answer);
                hub.Client.ReleaseSends();
                using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
                while (hub.Client.Sent.Count < 3) await Task.Delay(10, timeout.Token);
                Assert.Equal(new long[] { 1, 2, 3 }, hub.Client.Sent.Select(item => ((RunEvent)item.Args[1]!).Seq));
            }
            finally { hub.Client.ReleaseSends(); }
        }

        private sealed class InteractionRunner : IImplementationRunner
        {
            public string? Answer { get; private set; }
            public PlanReview? Review { get; private set; }

            public async Task<ImplementationResult> RunAsync(ImplementationRequest request, IImplementationInteraction interaction, CancellationToken cancellationToken)
            {
                interaction.OnStateChanged(RunState.Running);
                interaction.OnAgentMessage("agent", "working");
                interaction.OnUsage(0.25m);
                interaction.OnTaskStatusChanged("T1", PlanTaskStatus.Done);
                Answer = await interaction.AskUserAsync(new PlannerQuestion("Choose?", ["yes", "no"], false), cancellationToken);
                Review = await interaction.ReviewRunAsync(new RunReview("Ready", "stat", new FeaturePlan(), "branch", "worktree"), cancellationToken);
                return new ImplementationResult(RunState.Completed, "all done", "branch", "worktree");
            }
        }
    }

    internal sealed class RecordingHub : IHubContext<AssistantHub>, IHubClients
    {
        public RecordingHub(bool blockSends = false) => Client = new RecordingClient(blockSends);
        public RecordingClient Client { get; }
        public string? GroupName { get; private set; }
        public IHubClients Clients => this;
        public IGroupManager Groups => throw new NotSupportedException();
        public IClientProxy All => Client;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => Client;
        IClientProxy IHubClients<IClientProxy>.Client(string connectionId) => Client;
        ISingleClientProxy IHubClients.Client(string connectionId) => Client;
        IClientProxy IHubClients<IClientProxy>.Clients(IReadOnlyList<string> connectionIds) => Client;
        public IClientProxy Group(string groupName) { GroupName = groupName; return Client; }
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => Client;
        IClientProxy IHubClients<IClientProxy>.Groups(IReadOnlyList<string> groupNames) => Client;
        public IClientProxy User(string userId) => Client;
        public IClientProxy Users(IReadOnlyList<string> userIds) => Client;
    }

    internal sealed class RecordingClient : ISingleClientProxy
    {
        private readonly Channel<RunEvent> _received = Channel.CreateUnbounded<RunEvent>();
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool _blockSends;
        public TaskCompletionSource SendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public RecordingClient(bool blockSends = false) => _blockSends = blockSends;
        public void ReleaseSends() => _release.TrySetResult();
        public ConcurrentQueue<(string Method, object?[] Args)> Sent { get; } = new();

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            Sent.Enqueue((method, args));
            _received.Writer.TryWrite((RunEvent)args[1]!);
            SendStarted.TrySetResult();
            return _blockSends ? _release.Task : Task.CompletedTask;
        }

        public Task<T> InvokeCoreAsync<T>(string method, object?[] args, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async Task<RunEvent> ReadThroughAsync(string type)
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            while (true)
            {
                RunEvent item = await _received.Reader.ReadAsync(timeout.Token);
                if (item.Type == type) return item;
            }
        }
    }
}
