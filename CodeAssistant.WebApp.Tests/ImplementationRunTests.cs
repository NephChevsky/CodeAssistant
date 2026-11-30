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
        public RecordingClient Client { get; } = new();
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
        public ConcurrentQueue<(string Method, object?[] Args)> Sent { get; } = new();

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            Sent.Enqueue((method, args));
            _received.Writer.TryWrite((RunEvent)args[1]!);
            return Task.CompletedTask;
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
