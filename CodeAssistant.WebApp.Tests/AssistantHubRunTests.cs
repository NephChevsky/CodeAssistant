using System.Security.Claims;
using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using CodeAssistant.Lib.Planning;
using CodeAssistant.WebApp.Hubs;
using CodeAssistant.WebApp.Models;
using CodeAssistant.WebApp.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public sealed class AssistantHubRunTests : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "AssistantHubRunTests-" + Guid.NewGuid().ToString("N"));
        private readonly RecordingHub _events = new();
        private readonly QuestionRunner _runner = new();
        private readonly ImplementationRegistry _registry;
        private readonly AssistantHub _hub;
        private readonly RecordingGroups _groups = new();

        public AssistantHubRunTests()
        {
            string repository = Path.Combine(_root, "repo");
            string plansRoot = Path.Combine(_root, "plans");
            string plans = Path.Combine(plansRoot, "repo");
            Directory.CreateDirectory(Path.Combine(repository, ".git"));
            Directory.CreateDirectory(plans);
            File.WriteAllText(Path.Combine(plans, "example.plan.md"), "# Plan: Example");
            File.WriteAllText(Path.Combine(plans, "example.plan.json"), FeaturePlanJson.Serialize(new FeaturePlan
            {
                Title = "Example", Phases = [new PlanPhase { Tasks = [new PlanTask { Id = "T1" }] }],
            }));
            File.WriteAllText(Path.Combine(plans, "finished.plan.md"), "# Plan: Finished");
            File.WriteAllText(Path.Combine(plans, "finished.plan.json"), FeaturePlanJson.Serialize(new FeaturePlan
            {
                Title = "Finished",
                Phases = [new PlanPhase { Tasks = [new PlanTask { Id = "T1", Status = PlanTaskStatus.Done }, new PlanTask { Id = "T2", Status = PlanTaskStatus.Skipped }] }],
            }));
            File.WriteAllText(Path.Combine(plans, "empty.plan.md"), "# Plan: Empty");
            File.WriteAllText(Path.Combine(plans, "empty.plan.json"), FeaturePlanJson.Serialize(new FeaturePlan()));
            File.WriteAllText(Path.Combine(plans, "missing-tasks.plan.md"), "# Plan: Missing tasks");
            _registry = new ImplementationRegistry(_events, _runner,
                new ImplementationOptions { WorktreesRoot = Path.Combine(_root, "worktrees") }, new PlannerOptions { PlansRoot = plansRoot }, NullLoggerFactory.Instance);
            _hub = new AssistantHub(null!, null!, null!, null!, null!, null!, null!, new PlanLibrary(_root, plansRoot: plansRoot), _registry, new BranchComparer(new ImplementationOptions()))
            {
                Context = new TestContext(), Groups = _groups,
            };
        }

        [Fact]
        public async Task Start_ValidatesRepositoryPlanAndDuplicate()
        {
            foreach (ImplementationSettings invalid in new[]
            {
                new ImplementationSettings("missing", "example.plan.md"),
                new ImplementationSettings("repo", "../example.plan.md"),
                new ImplementationSettings("repo", @"sub\example.plan.md"),
                new ImplementationSettings("repo", "other..example.plan.md"),
                new ImplementationSettings("repo", "absent.plan.md"),
                new ImplementationSettings("repo", "missing-tasks.plan.md"),
                new ImplementationSettings("repo", "empty.plan.md"),
            })
            {
                await Assert.ThrowsAsync<HubException>(() => _hub.StartImplementation(invalid));
            }
            Assert.Empty(_registry.List());

            string id = await _hub.StartImplementation(new ImplementationSettings("REPO", "example.plan.md"));
            Assert.Equal(("connection", $"run:{id}"), Assert.Single(_groups.Added));
            Assert.Same(_registry.Get(id), _registry.Get(Assert.Single(_hub.ListRuns()).RunId!));
            HubException duplicate = await Assert.ThrowsAsync<HubException>(() => _hub.StartImplementation(new ImplementationSettings("repo", "example.plan.md")));
            Assert.Equal("A run is already active for this plan", duplicate.Message);
        }

        [Fact]
        public async Task Start_RejectsFinishedPlan()
        {
            HubException ex = await Assert.ThrowsAsync<HubException>(() => _hub.StartImplementation(new ImplementationSettings("repo", "finished.plan.md")));
            Assert.Equal("Plan is already finished.", ex.Message);
            Assert.Empty(_registry.List());
        }

        [Fact]
        public async Task Attach_JoinsBeforeSnapshotAndInteractionsWorkAfterReconnection()
        {
            string id = await _hub.StartImplementation(new ImplementationSettings("repo", "example.plan.md"));
            RunEvent questionEvent = await _events.Client.ReadThroughAsync("question");
            PendingQuestion question = Assert.IsType<PendingQuestion>(questionEvent.Data);
            ImplementationRun run = _registry.Get(id)!;
            _groups.OnAdd = () => run.OnAgentMessage("agent", "during attach");

            RunSnapshot snapshot = await _hub.AttachRun(id);
            Assert.Equal(("connection", $"run:{id}"), _groups.Added[^1]);
            Assert.Equal("message", snapshot.Events[^1].Type);
            Assert.Equal(Enumerable.Range(1, snapshot.Events.Count).Select(n => (long)n), snapshot.Events.Select(e => e.Seq));
            _hub.AnswerRunQuestion(id, question.Id, "yes");
            await _events.Client.ReadThroughAsync("finalReview");
            _hub.ReviewRun(id, true, null);
            await _events.Client.ReadThroughAsync("finished");
            Assert.Equal("yes", _runner.Answer);
            Assert.True(_runner.Review!.Approved);
            await _hub.DetachRun(id);
            Assert.Equal(("connection", $"run:{id}"), Assert.Single(_groups.Removed));
        }

        [Fact]
        public async Task FinalReview_StartsReportAutomatically()
        {
            _runner.Generator = _ => Task.FromResult(new RunReport("acceptable", "# Report", "report.md"));
            string id = await _hub.StartImplementation(new ImplementationSettings("repo", "example.plan.md"));
            PendingQuestion question = Assert.IsType<PendingQuestion>((await _events.Client.ReadThroughAsync("question")).Data);
            _hub.AnswerRunQuestion(id, question.Id, "yes");
            await _events.Client.ReadThroughAsync("finalReview");
            await _events.Client.ReadThroughAsync("reportStarted");
            await _events.Client.ReadThroughAsync("report");
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
            while (_registry.Get(id)!.Snapshot().ReportGenerating) await Task.Delay(10, timeout.Token);
            _hub.ReviewRun(id, true, null);
            await _events.Client.ReadThroughAsync("finished");
            Assert.True(_runner.Review!.Approved);
        }

        [Fact]
        public async Task UnknownRunsAreRejected()
        {
            Assert.Equal("Unknown run", (await Assert.ThrowsAsync<HubException>(() => _hub.AttachRun("unknown"))).Message);
            Assert.Equal("Unknown run", (await Assert.ThrowsAsync<HubException>(() => _hub.DetachRun("unknown"))).Message);
            Assert.Equal("Unknown run", Assert.Throws<HubException>(() => _hub.AnswerRunQuestion("unknown", "q", "a")).Message);
            Assert.Equal("Unknown run", Assert.Throws<HubException>(() => _hub.ReviewRun("unknown", true, null)).Message);
            Assert.Equal("Unknown run", (await Assert.ThrowsAsync<HubException>(() => _hub.CancelRun("unknown"))).Message);
            Assert.Empty(_groups.Added);
            Assert.Empty(_groups.Removed);
        }

        public async ValueTask DisposeAsync()
        {
            await _registry.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Directory.Delete(_root, recursive: true);
        }

        private sealed class QuestionRunner : IImplementationRunner
        {
            public string? Answer { get; private set; }
            public PlanReview? Review { get; private set; }
            public async Task<ImplementationResult> RunAsync(ImplementationRequest request, IImplementationInteraction interaction, CancellationToken cancellationToken)
            {
                Answer = await interaction.AskUserAsync(new PlannerQuestion("Choose?", ["yes"], false), cancellationToken);
                Review = await interaction.ReviewRunAsync(new RunReview("Ready", "stat", new FeaturePlan(), "branch", "worktree", Generator), cancellationToken);
                return new ImplementationResult(RunState.Completed, "done", "branch", "worktree");
            }

            public Func<CancellationToken, Task<RunReport>>? Generator { get; set; }
        }

        private sealed class RecordingGroups : IGroupManager
        {
            public List<(string, string)> Added { get; } = [];
            public List<(string, string)> Removed { get; } = [];
            public Action? OnAdd { get; set; }
            public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            {
                Added.Add((connectionId, groupName));
                OnAdd?.Invoke();
                return Task.CompletedTask;
            }
            public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            {
                Removed.Add((connectionId, groupName));
                return Task.CompletedTask;
            }
        }

        private sealed class TestContext : HubCallerContext
        {
            public override string ConnectionId => "connection";
            public override string? UserIdentifier => null;
            public override ClaimsPrincipal? User => null;
            public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
            public override IFeatureCollection Features { get; } = new FeatureCollection();
            public override CancellationToken ConnectionAborted => CancellationToken.None;
            public override void Abort() { }
        }
    }
}
