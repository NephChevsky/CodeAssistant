using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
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
        private readonly RepositoryInfo _repository;

        public ImplementationRegistryTests()
        {
            string repository = Path.Combine(_root, "repo");
            string plans = Path.Combine(repository, "Plans");
            Directory.CreateDirectory(plans);
            File.WriteAllText(Path.Combine(plans, PlanId + ".plan.json"), FeaturePlanJson.Serialize(Plan("Original", 1, 0)));
            _repository = new RepositoryInfo("repo", repository);
            _registry = new ImplementationRegistry(new RecordingHub(), _runner,
                new ImplementationOptions { WorktreesRoot = Path.Combine(_root, "worktrees") }, NullLoggerFactory.Instance);
        }

        [Fact]
        public async Task Start_SamePlanWhileActive_Throws()
        {
            ImplementationRun first = _registry.Start(_repository, PlanId + ".plan.md");
            await _runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(first.Snapshot().Summary.Active);
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => _registry.Start(_repository, PlanId + ".plan.md"));
            Assert.Equal("A run is already active for this plan", error.Message);
            Assert.Same(first, _registry.Get(first.RunId));
        }

        [Fact]
        public void List_IncludesResumableWorktreeWithTaskCountsFromItsPlan()
        {
            string plans = Path.Combine(_root, "worktrees", PlanId, _repository.Name, "Plans");
            Directory.CreateDirectory(plans);
            File.WriteAllText(Path.Combine(plans, PlanId + ".plan.json"), FeaturePlanJson.Serialize(Plan("Worktree plan", 3, 2)));

            RunSummary summary = Assert.Single(_registry.List());
            Assert.Equal(PlanId, summary.PlanId);
            Assert.Equal(_repository.Name, summary.Repository);
            Assert.Equal("Worktree plan", summary.Title);
            Assert.Equal(3, summary.TaskCount);
            Assert.Equal(2, summary.DoneCount);
            Assert.True(summary.Resumable);
            Assert.False(summary.Active);
            Assert.Null(summary.RunId);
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

            public async Task<ImplementationResult> RunAsync(ImplementationRequest request, IImplementationInteraction interaction, CancellationToken cancellationToken)
            {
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
