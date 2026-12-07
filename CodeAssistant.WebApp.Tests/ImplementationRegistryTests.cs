using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using CodeAssistant.Lib.Planning;
using CodeAssistant.WebApp.Models;
using CodeAssistant.WebApp.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public sealed class ImplementationRegistryTests : IAsyncDisposable
    {
        private const string PlanId = "sample-plan";
        private readonly string _root = Path.Combine(Path.GetTempPath(), "ImplementationRegistryTests-" + Guid.NewGuid().ToString("N"));
        private readonly BlockingRunner _runner = new();
        private readonly ImplementationRegistry _registry;
        private readonly ImplementationOptions _options;
        private readonly RepositoryInfo _repository;
        private string PlansRoot => Path.Combine(_root, "Plans");
        private string Plans => Path.Combine(PlansRoot, "repo");

        public ImplementationRegistryTests()
        {
            string repository = Path.Combine(_root, "repo");
            string plans = Plans;
            Directory.CreateDirectory(plans);
            File.WriteAllText(Path.Combine(plans, PlanId + ".plan.json"), FeaturePlanJson.Serialize(Plan("Original", 1, 0)));
            _repository = new RepositoryInfo("repo", repository);
            _options = new ImplementationOptions { WorktreesRoot = Path.Combine(_root, "worktrees") };
            _registry = new ImplementationRegistry(new RecordingHub(), _runner, _options, new PlannerOptions { PlansRoot = PlansRoot }, NullLoggerFactory.Instance);
        }

        [Fact]
        public async Task Start_SamePlanWhileActive_Throws()
        {
            ImplementationRun first = _registry.Start(_repository, PlanId + ".plan.md", "dev");
            Assert.Equal("dev", first.SourceBranch);
            Assert.Equal(_options.BranchPrefix + PlanId, first.Branch);
            await _runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(first.Snapshot().Summary.Active);
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => _registry.Start(_repository, PlanId + ".plan.md"));
            Assert.Equal("A run is already active for this plan", error.Message);
            Assert.Same(first, _registry.Get(first.RunId));
        }

        [Fact]
        public void List_IncludesResumableWorktreeWithTaskCountsFromCentralPlan()
        {
            string plans = Path.Combine(_root, "worktrees", PlanId, _repository.Name, "Plans");
            Directory.CreateDirectory(plans);
            File.WriteAllText(Path.Combine(plans, PlanId + ".plan.json"), FeaturePlanJson.Serialize(Plan("Ignored worktree plan", 1, 0)));
            File.WriteAllText(Path.Combine(Plans, PlanId + ".plan.json"), FeaturePlanJson.Serialize(Plan("Central plan", 3, 2)));

            RunSummary summary = Assert.Single(_registry.List());
            Assert.Equal(PlanId, summary.PlanId);
            Assert.Equal(_repository.Name, summary.Repository);
            Assert.Equal("Central plan", summary.Title);
            Assert.Equal(3, summary.TaskCount);
            Assert.Equal(2, summary.DoneCount);
            Assert.True(summary.Resumable);
            Assert.False(summary.Active);
            Assert.Null(summary.RunId);
        }

        [Fact]
        public void List_DiskOnlyWorktreeUsesSavedPlanWithoutWorktreeJson()
        {
            Directory.CreateDirectory(Path.Combine(_options.WorktreesRoot, PlanId, _repository.Name));
            RunSummary summary = Assert.Single(_registry.List());
            Assert.Equal("Original", summary.Title);
            Assert.Equal("stopped", summary.State);
            Assert.Equal(1, summary.TaskCount);
            Assert.Equal(0, summary.DoneCount);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void List_DiskOnlyWorktreeSkipsMissingOrInvalidCentralPlan(bool invalid)
        {
            string worktreePlans = Path.Combine(_options.WorktreesRoot, PlanId, _repository.Name, "Plans");
            Directory.CreateDirectory(worktreePlans);
            File.WriteAllText(Path.Combine(worktreePlans, PlanId + ".plan.json"), FeaturePlanJson.Serialize(Plan("Ignored", 2, 1)));
            string centralJson = Path.Combine(Plans, PlanId + ".plan.json");
            if (invalid) File.WriteAllText(centralJson, "{ invalid");
            else File.Delete(centralJson);
            Assert.Empty(_registry.List());
        }

        [Theory]
        [InlineData("..")]
        [InlineData("../other")]
        [InlineData(@"..\other")]
        public void Start_RejectsUnsafeRepositoryName(string name)
        {
            Assert.Throws<ArgumentException>(() => _registry.Start(new RepositoryInfo(name, _repository.Path), PlanId + ".plan.md"));
        }

        [Fact]
        public async Task Start_UsesCentralPlanAndPassesItsAbsoluteMarkdownPath()
        {
            string worktreePlans = Path.Combine(_options.WorktreesRoot, PlanId, _repository.Name, "Plans");
            Directory.CreateDirectory(worktreePlans);
            File.WriteAllText(Path.Combine(worktreePlans, PlanId + ".plan.json"), FeaturePlanJson.Serialize(Plan("Ignored", 3, 2)));
            ImplementationRun run = _registry.Start(_repository, PlanId + ".plan.md");
            await _runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(Path.GetFullPath(Path.Combine(Plans, PlanId + ".plan.md")), _runner.Request!.PlanMarkdownPath);
            Assert.Equal("Original", run.Summary().Title);
            Assert.Equal(1, run.Summary().TaskCount);
        }

        [Fact]
        public void List_IgnoresTasksFolderUnderPlanDirectory()
        {
            string planDirectory = Path.Combine(_root, "worktrees", PlanId);
            string plans = Path.Combine(planDirectory, _repository.Name, "Plans");
            Directory.CreateDirectory(plans);
            File.WriteAllText(Path.Combine(plans, PlanId + ".plan.json"), FeaturePlanJson.Serialize(Plan("Worktree plan", 1, 0)));
            string taskPlans = Path.Combine(planDirectory, ".tasks", _repository.Name, "T1", "Plans");
            Directory.CreateDirectory(taskPlans);
            File.WriteAllText(Path.Combine(taskPlans, PlanId + ".plan.json"), FeaturePlanJson.Serialize(Plan("Task plan", 1, 0)));
            Directory.CreateDirectory(Path.Combine(planDirectory, ".tasks", "Plans"));
            File.WriteAllText(Path.Combine(planDirectory, ".tasks", "Plans", PlanId + ".plan.json"), FeaturePlanJson.Serialize(Plan("Tasks plan", 1, 0)));

            RunSummary summary = Assert.Single(_registry.List());
            Assert.Equal(_repository.Name, summary.Repository);
            Assert.Equal("Original", summary.Title);
        }

        [Fact]
        public async Task RemoveConnection_LeavesRunActive()
        {
            ImplementationRun run = _registry.Start(_repository, PlanId + ".plan.md");
            await _runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            AssistantConnections connections = new();
            ConnectionState state = connections.Get("connection");

            await connections.RemoveAsync("connection").WaitAsync(TimeSpan.FromSeconds(10));

            Assert.NotSame(state, connections.Get("connection"));
            Assert.Same(run, _registry.Get(run.RunId));
            Assert.True(run.Snapshot().Summary.Active);
            Assert.True(Assert.Single(_registry.List()).Active);
            Assert.False(_runner.Cancelled);
        }

        [Fact]
        public async Task ActiveRunLimit_RejectsAdditionalDistinctPlan()
        {
            _options.MaxActiveRuns = 1;
            File.WriteAllText(Path.Combine(Plans, "other.plan.json"), FeaturePlanJson.Serialize(Plan("Other", 0, 0)));
            _registry.Start(_repository, PlanId + ".plan.md");
            await _runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => _registry.Start(_repository, "other.plan.md"));
            Assert.Equal("Too many active runs (max 1)", error.Message);
        }

        [Fact]
        public async Task FinishedRunRetention_EvictsOldestOnCompletion()
        {
            _options.MaxFinishedRuns = 1;
            ImplementationRun first = _registry.Start(_repository, PlanId + ".plan.md");
            await _runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await _registry.CancelAsync(first.RunId).WaitAsync(TimeSpan.FromSeconds(10));
            ImplementationRun second = _registry.Start(_repository, PlanId + ".plan.md");
            await _registry.CancelAsync(second.RunId).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(_registry.Get(first.RunId));
            Assert.Same(second, _registry.Get(second.RunId));
            Assert.Single(_registry.List());
        }

        [Fact]
        public async Task CancelAfterBudgetStop_RemainsUsable()
        {
            _options.MaxRunEvents = 3;
            ImplementationRun run = _registry.Start(_repository, PlanId + ".plan.md");
            await _runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            run.OnStateChanged(RunState.Running);
            run.OnAgentFinished("a", "done");
            await _registry.CancelAsync(run.RunId).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(_runner.Cancelled);
            RunSnapshot snapshot = run.Snapshot();
            Assert.Equal("failed", snapshot.Summary.State);
            Assert.Equal("finished", snapshot.Events[^1].Type);
            Assert.True(snapshot.Events.Count <= _options.MaxRunEvents);
            await _registry.CancelAsync(run.RunId).WaitAsync(TimeSpan.FromSeconds(10));
        }

        [Fact]
        public async Task List_DoesNotAllocateEventHistoryCopies()
        {
            ImplementationRun run = _registry.Start(_repository, PlanId + ".plan.md");
            await _runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            for (int i = 0; i < 5000; i++) run.OnAgentMessage("agent", "message");
            _registry.List();
            run.Snapshot();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 20; i++) _registry.List();
            long listing = GC.GetAllocatedBytesForCurrentThread() - before;
            before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 20; i++) run.Snapshot();
            long snapshots = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(listing < snapshots / 3, $"Listing allocated {listing} bytes vs snapshots {snapshots} bytes.");
        }

        public async ValueTask DisposeAsync()
        {
            await _registry.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Directory.Delete(_root, recursive: true);
        }

        private static FeaturePlan Plan(string title, int taskCount, int doneCount) => new()
        {
            Title = title,
            Phases = [new PlanPhase
            {
                Name = "Phase",
                Tasks = Enumerable.Range(1, taskCount).Select(i => new PlanTask
                {
                    Id = $"T{i}", Title = $"Task {i}", Status = i <= doneCount ? PlanTaskStatus.Done : PlanTaskStatus.Todo,
                }).ToList(),
            }],
        };

        private sealed class BlockingRunner : IImplementationRunner
        {
            public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool Cancelled { get; private set; }
            public ImplementationRequest? Request { get; private set; }

            public async Task<ImplementationResult> RunAsync(ImplementationRequest request, IImplementationInteraction interaction, CancellationToken cancellationToken)
            {
                Request = request;
                Started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    throw new InvalidOperationException("The runner should remain blocked until cancelled.");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    Cancelled = true;
                    throw;
                }
            }
        }
    }
}
