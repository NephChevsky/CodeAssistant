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
            ImplementationOptions options = new() { MaxRunEvents = 5, MaxEventTextChars = 5 };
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
            Assert.Equal("abcde\u2026 (truncated 5 characters)", JsonSerializer.SerializeToElement(snapshot.Events[^1].Data).GetProperty("summary").GetString());
            Assert.Equal("abcde\u2026 (truncated 5 characters)", JsonSerializer.SerializeToElement(snapshot.Events.Single(e => e.Type == "agentFinished").Data).GetProperty("summary").GetString());
        }

        [Fact]
        public async Task ReasoningAndToolStarted_AreRecordedAndReasoningIsTruncated()
        {
            ImplementationOptions options = new() { MaxEventTextChars = 5 };
            await using ImplementationRun run = new(new RecordingHub(), NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", [], options);
            run.OnAgentReasoning("impl-1", "abcdefghij");
            run.OnAgentToolStarted("impl-1", "run_command");
            RunEvent[] events = run.Snapshot().Events.ToArray();
            Assert.Equal(new[] { "reasoning", "toolStarted" }, events.Select(e => e.Type));
            JsonElement reasoning = JsonSerializer.SerializeToElement(events[0].Data);
            Assert.Equal("impl-1", reasoning.GetProperty("agentId").GetString());
            Assert.Equal("abcde\u2026 (truncated 5 characters)", reasoning.GetProperty("text").GetString());
            JsonElement tool = JsonSerializer.SerializeToElement(events[1].Data);
            Assert.Equal("impl-1", tool.GetProperty("agentId").GetString());
            Assert.Equal("run_command", tool.GetProperty("toolName").GetString());
        }

        [Fact]
        public async Task ReasoningEvents_AreEvictedFirstUnderBudget()
        {
            ImplementationOptions options = new() { MaxRunEvents = 6, MaxRunEventTextChars = 1_000 };
            await using ImplementationRun run = new(new RecordingHub(), NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", [], options);
            for (int i = 0; i < 10; i++) run.OnAgentReasoning("impl-1", $"thought {i}");
            run.OnTaskStatusChanged("T1", PlanTaskStatus.Done);
            RunSnapshot snapshot = run.Snapshot();
            Assert.True(snapshot.Summary.Active);
            Assert.Contains(snapshot.Events, e => e.Type == "taskStatus");
            Assert.DoesNotContain(snapshot.Events, e => e.Type == "finished");
            string[] texts = snapshot.Events.Where(e => e.Type == "reasoning").Select(e => JsonSerializer.SerializeToElement(e.Data).GetProperty("text").GetString()!).ToArray();
            Assert.Equal(3, texts.Length);
            Assert.Equal("thought 9", texts[^1]);
            Assert.DoesNotContain("thought 0", texts);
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
        public async Task CriticalEventSaturation_StopsRunAndCancelsPendingQuestion()
        {
            ImplementationOptions options = new() { MaxRunEvents = 5, MaxRunEventTextChars = 1_000 };
            SaturationRunner runner = new();
            await using ImplementationRun run = new(new RecordingHub(), NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", [], options);
            run.Start(runner, new ImplementationRequest { RepositoryRoot = "repo", PlanMarkdownPath = "plan.plan.md" });
            await runner.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitForFinished(run);
            Assert.True(runner.TokenCancelled);
            Assert.True(runner.QuestionCancelled);
            RunSnapshot snapshot = run.Snapshot();
            Assert.False(snapshot.Summary.Active);
            Assert.Equal("failed", snapshot.Summary.State);
            Assert.True(snapshot.Events.Count <= options.MaxRunEvents);
            Assert.True(snapshot.Events.Zip(snapshot.Events.Skip(1), (a, b) => a.Seq < b.Seq).All(increasing => increasing));
            Assert.Equal("finished", snapshot.Events[^1].Type);
            JsonElement finished = JsonSerializer.SerializeToElement(snapshot.Events[^1].Data);
            Assert.Equal("failed", finished.GetProperty("outcome").GetString());
            Assert.Equal("Run stopped: event log limit reached (5 events / 1000 chars)", finished.GetProperty("message").GetString());
            run.OnStateChanged(RunState.Running);
            run.OnAgentFinished("agent", "ignored");
            Assert.Equal(snapshot.Events, run.Snapshot().Events);
            await run.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task CriticalTextSaturation_StopsWithinCharacterBudget()
        {
            ImplementationOptions options = new() { MaxRunEvents = 30, MaxRunEventTextChars = 150, MaxEventTextChars = 100 };
            SaturationRunner runner = new(textMode: true);
            await using ImplementationRun run = new(new RecordingHub(), NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", [], options);
            run.Start(runner, new ImplementationRequest { RepositoryRoot = "repo", PlanMarkdownPath = "plan.plan.md" });
            await runner.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitForFinished(run);
            RunSnapshot snapshot = run.Snapshot();
            Assert.True(runner.TokenCancelled);
            Assert.True(snapshot.Events.Count <= options.MaxRunEvents);
            Assert.True(snapshot.Events.Sum(e => CountText(JsonSerializer.SerializeToElement(e.Data))) <= options.MaxRunEventTextChars);
            JsonElement finished = JsonSerializer.SerializeToElement(snapshot.Events[^1].Data);
            Assert.Equal("failed", finished.GetProperty("outcome").GetString());
            Assert.Equal("Run stopped: event log limit reached (30 events / 150 chars)", finished.GetProperty("message").GetString());
        }

        [Fact]
        public async Task TextBudget_EvictsVerboseEventsBeforeStopping()
        {
            ImplementationOptions options = new() { MaxRunEvents = 20, MaxRunEventTextChars = 150 };
            await using ImplementationRun run = new(new RecordingHub(), NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", [], options);
            run.OnAgentMessage("a", new string('x', 55));
            run.OnAgentMessage("a", new string('y', 55));
            RunSnapshot snapshot = run.Snapshot();
            Assert.True(snapshot.Summary.Active);
            RunEvent item = Assert.Single(snapshot.Events);
            Assert.Equal(new string('y', 55), JsonSerializer.SerializeToElement(item.Data).GetProperty("markdown").GetString());
            Assert.True(snapshot.Events.Sum(e => CountText(JsonSerializer.SerializeToElement(e.Data))) <= options.MaxRunEventTextChars);
        }

        [Fact]
        public void TooSmallBudgets_AreRejected()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new ImplementationRun(new RecordingHub(), NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", [], new ImplementationOptions { MaxRunEvents = 1 }));
            Assert.Throws<ArgumentOutOfRangeException>(() => new ImplementationRun(new RecordingHub(), NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", [], new ImplementationOptions { MaxRunEventTextChars = 1 }));
        }

        [Fact]
        public async Task BudgetStoppedBeforeStart_CannotBeStarted()
        {
            await using ImplementationRun run = new(new RecordingHub(), NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", [], new ImplementationOptions { MaxRunEvents = 2 });
            run.OnStateChanged(RunState.Running);
            Assert.Throws<InvalidOperationException>(() => run.Start(new InteractionRunner(), new ImplementationRequest { RepositoryRoot = "repo", PlanMarkdownPath = "plan.plan.md" }));
            Assert.Equal("failed", run.Snapshot().Summary.State);
        }

        [Fact]
        public async Task BudgetStop_CancelsPendingReview()
        {
            await using ImplementationRun run = new(new RecordingHub(), NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", [], new ImplementationOptions { MaxRunEvents = 4 });
            Task<PlanReview> review = run.ReviewRunAsync(new RunReview("ready", "stat", new FeaturePlan(), "branch", "path"), CancellationToken.None);
            run.OnStateChanged(RunState.Running);
            run.OnStateChanged(RunState.Running);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => review);
            Assert.Equal("finished", run.Snapshot().Events[^1].Type);
        }

        [Fact]
        public async Task AnswerThatExhaustsBudget_CancelsTheQuestionInsteadOfCompletingIt()
        {
            await using ImplementationRun run = new(new RecordingHub(), NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", [], new ImplementationOptions { MaxRunEvents = 4 });
            Task<string> answer = run.AskUserAsync(new PlannerQuestion("Choose?", ["yes"], false), CancellationToken.None);
            PendingQuestion question = Assert.IsType<PendingQuestion>(run.Snapshot().Events[0].Data);
            run.OnStateChanged(RunState.Running);
            run.Answer(question.Id, "yes");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answer);
            Assert.Equal("finished", run.Snapshot().Events[^1].Type);
        }

        private static long CountText(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.String => element.GetString()!.Length,
            JsonValueKind.Array => element.EnumerateArray().Sum(CountText),
            JsonValueKind.Object => element.EnumerateObject().Sum(property => CountText(property.Value)),
            _ => 0,
        };

        [Fact]
        public async Task FirstFinalReview_StartsReportAutomatically_AndBlocksReviewUntilDone()
        {
            RecordingHub hub = new();
            await using ImplementationRun run = new(hub, NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", [], new ImplementationOptions { MaxEventTextChars = 5 });
            TaskCompletionSource<RunReport> generated = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<PlanReview> review = run.ReviewRunAsync(ReportReview(_ => generated.Task), CancellationToken.None);

            Assert.True(run.Snapshot().ReportGenerating);
            Assert.Equal("A report is being generated.", Assert.Throws<HubException>(() => run.Review(true, null)).Message);
            Assert.Equal("A report is being generated.", Assert.Throws<HubException>(() => run.Review(false, "change")).Message);

            generated.SetResult(new RunReport("acceptable", "abcdefghij", "reports/run.report.md"));
            JsonElement report = JsonSerializer.SerializeToElement((await hub.Client.ReadThroughAsync("report")).Data);
            Assert.Equal("acceptable", report.GetProperty("verdict").GetString());
            Assert.Equal("abcde\u2026 (truncated 5 characters)", report.GetProperty("markdown").GetString());
            Assert.Equal("reports/run.report.md", report.GetProperty("filePath").GetString());
            await WaitForReportDone(run);

            run.Review(true, null);
            Assert.Equal(new PlanReview(true, null), await review.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(new[] { "finalReview", "reportStarted", "report", "reviewed" }, run.Snapshot().Events.Select(e => e.Type));
        }

        [Fact]
        public async Task AutomaticReportFailure_EmitsReportFailed_AndUnblocksReview()
        {
            await using ImplementationRun run = new(new RecordingHub(), NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", []);
            TaskCompletionSource<RunReport> generated = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<PlanReview> review = run.ReviewRunAsync(ReportReview(_ => generated.Task), CancellationToken.None);
            generated.SetException(new InvalidOperationException("reporter crashed"));
            await WaitForReportDone(run);

            RunEvent failed = run.Snapshot().Events[^1];
            Assert.Equal("reportFailed", failed.Type);
            Assert.Equal("reporter crashed", JsonSerializer.SerializeToElement(failed.Data).GetProperty("message").GetString());
            run.Review(false, "Please revise");
            Assert.Equal(new PlanReview(false, "Please revise"), await review.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        [Fact]
        public async Task FinalReviewWithoutGenerator_StartsNoReport()
        {
            await using ImplementationRun run = new(new RecordingHub(), NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", []);
            using CancellationTokenSource cancellation = new();
            Task<PlanReview> review = run.ReviewRunAsync(new RunReview("ready", "stat", new FeaturePlan(), "branch", "path"), cancellation.Token);
            Assert.False(run.Snapshot().ReportGenerating);
            Assert.Equal(new[] { "finalReview" }, run.Snapshot().Events.Select(e => e.Type));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => review);
        }

        [Fact]
        public async Task LaterFinalReview_DoesNotStartAnotherReport()
        {
            await using ImplementationRun run = new(new RecordingHub(), NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", []);
            int calls = 0;
            Func<CancellationToken, Task<RunReport>> generator = _ =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(new RunReport("acceptable", "report", "path"));
            };
            Task<PlanReview> first = run.ReviewRunAsync(ReportReview(generator), CancellationToken.None);
            await WaitForReportDone(run);
            run.Review(false, "change");
            await first.WaitAsync(TimeSpan.FromSeconds(5));

            using CancellationTokenSource cancellation = new();
            Task<PlanReview> second = run.ReviewRunAsync(ReportReview(generator), cancellation.Token);
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.Equal(new[] { "finalReview", "reportStarted", "report", "reviewed", "finalReview" }, run.Snapshot().Events.Select(e => e.Type));
            Assert.False(run.Snapshot().ReportGenerating);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        }

        [Fact]
        public async Task Dispose_CancelsTheReportWithoutAppendingEvents()
        {
            ImplementationRun run = new(new RecordingHub(), NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", []);
            TaskCompletionSource<CancellationToken> started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<PlanReview> review = run.ReviewRunAsync(ReportReview(async token =>
            {
                started.SetResult(token);
                await Task.Delay(Timeout.Infinite, token);
                return new RunReport("acceptable", "unreachable", "path");
            }), CancellationToken.None);
            CancellationToken reportToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await run.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(reportToken.IsCancellationRequested);
            Assert.False(run.Snapshot().ReportGenerating);
            Assert.Equal(new[] { "finalReview", "reportStarted" }, run.Snapshot().Events.Select(e => e.Type));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => review);
        }

        private static RunReview ReportReview(Func<CancellationToken, Task<RunReport>> generator) =>
            new("ready", "stat", new FeaturePlan(), "branch", "path", generator);

        private static async Task WaitForReportDone(ImplementationRun run)
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
            while (run.Snapshot().ReportGenerating) await Task.Delay(10, timeout.Token);
        }

        private static async Task WaitForFinished(ImplementationRun run)
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
            while (run.Summary().Active) await Task.Delay(10, timeout.Token);
        }

        private sealed class SaturationRunner(bool textMode = false) : IImplementationRunner
        {
            public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool TokenCancelled { get; private set; }
            public bool QuestionCancelled { get; private set; }

            public async Task<ImplementationResult> RunAsync(ImplementationRequest request, IImplementationInteraction interaction, CancellationToken cancellationToken)
            {
                Task<string>? pending = textMode ? null : interaction.AskUserAsync(new PlannerQuestion("Choose?", ["yes"], false), CancellationToken.None);
                for (int i = 0; i < 50; i++)
                {
                    if (textMode) interaction.OnAgentFinished("a", new string('x', 55));
                    else switch (i % 4)
                    {
                        case 0: interaction.OnAgentStarted(new AgentInfo("a", AgentRole.Implementer, [], "model", "high")); break;
                        case 1: interaction.OnAgentFinished("a", "done"); break;
                        case 2: interaction.OnTaskStatusChanged("T1", PlanTaskStatus.Done); break;
                        default: interaction.OnStateChanged(RunState.Running); break;
                    }
                }
                TokenCancelled = cancellationToken.IsCancellationRequested;
                if (pending is not null)
                {
                    try { await pending.WaitAsync(TimeSpan.FromSeconds(3)); }
                    catch (OperationCanceledException) { QuestionCancelled = true; }
                }
                Completed.TrySetResult();
                return new ImplementationResult(RunState.Completed, "unexpected", "branch", "path");
            }
        }

        [Fact]
        public async Task FinalReview_ClipsDisplayText_AndPreservesWireEnumShape()
        {
            await using ImplementationRun run = new(new RecordingHub(), NullLogger.Instance, "plan", "repo", "plan.plan.md", "Plan", [], new ImplementationOptions { MaxEventTextChars = 5 });
            FeaturePlan plan = new() { Title = "abcdefghij", Phases = [new PlanPhase { Tasks = [new PlanTask { Id = "T1", Status = PlanTaskStatus.Done }] }] };
            using CancellationTokenSource cancellation = new();
            Task<PlanReview> review = run.ReviewRunAsync(new RunReview("abcdefghij", "abcdefghij", plan, "branch", "path"), cancellation.Token);
            JsonElement data = JsonSerializer.SerializeToElement(run.Snapshot().Events.Single().Data);
            Assert.Equal("abcde\u2026 (truncated 5 characters)", data.GetProperty("summary").GetString());
            Assert.Equal("abcde\u2026 (truncated 5 characters)", data.GetProperty("plan").GetProperty("title").GetString());
            Assert.Equal("done", data.GetProperty("plan").GetProperty("phases")[0].GetProperty("tasks")[0].GetProperty("status").GetString());
            Assert.Equal("abcdefghij", plan.Title);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => review);
        }

        [Fact]
        public async Task SlowClient_DoesNotBlockCallbacks_AndReplayRetainsDroppedLiveEvents()
        {
            RecordingHub hub = new(blockSends: true);
            ImplementationOptions options = new() { MaxRunEvents = 4 };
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
                while (hub.Client.Sent.Count < 5) await Task.Delay(10, timeout.Token);
                Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, hub.Client.Sent.Select(item => ((RunEvent)item.Args[1]!).Seq));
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
