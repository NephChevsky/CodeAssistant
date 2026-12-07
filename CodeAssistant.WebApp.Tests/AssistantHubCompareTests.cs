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
    public sealed class AssistantHubCompareTests : IAsyncLifetime
    {
        private readonly ImplementationGitFixture _fixture = new();
        private readonly ImplementationRegistry _registry;
        private readonly AssistantHub _hub;

        public AssistantHubCompareTests()
        {
            string plansRoot = Path.Combine(Path.GetDirectoryName(_fixture.Root)!, "Plans");
            _registry = new ImplementationRegistry(new RecordingHub(), new BlockingRunner(), _fixture.Options, new PlannerOptions { PlansRoot = plansRoot }, NullLoggerFactory.Instance);
            _hub = new AssistantHub(null!, null!, null!, null!, null!, null!, null!,
                new PlanLibrary(Path.GetDirectoryName(_fixture.Root), plansRoot: plansRoot), _registry, new BranchComparer(_fixture.Options))
            {
                Context = new TestContext(), Groups = new NoopGroups(),
            };
        }

        [Fact]
        public async Task ListBranches_ListsMainAndRejectsUnknownRepository()
        {
            BranchListResult result = await _hub.ListBranches("repo");
            Assert.Equal("Repo", result.Repository);
            Assert.Equal(["main"], result.Branches);
            Assert.Equal("main", result.CurrentBranch);
            await Assert.ThrowsAsync<HubException>(() => _hub.ListBranches("unknown"));
        }

        [Fact]
        public async Task CompareBranches_ReturnsChangesAndRejectsUnknownBranch()
        {
            _fixture.Git(_fixture.Root, "checkout", "-b", "feature");
            File.WriteAllText(Path.Combine(_fixture.Root, "added.txt"), "new\n");
            _fixture.Git(_fixture.Root, "add", ".");
            _fixture.Git(_fixture.Root, "commit", "-m", "feature change");

            BranchComparison result = await _hub.CompareBranches("Repo", "main", "feature");
            Assert.Contains("added.txt", result.Patch);
            Assert.Equal(1, result.FilesChanged);

            HubException error = await Assert.ThrowsAsync<HubException>(() => _hub.CompareBranches("Repo", "main", "missing"));
            Assert.Contains("Unknown branch", error.Message);
        }

        [Fact]
        public async Task RunBranches_TrackSourceBranchAndRunBranchExistence()
        {
            string id = await _hub.StartImplementation(new ImplementationSettings("Repo", "feature.plan.md"));
            Assert.Equal("main", _registry.Get(id)!.SourceBranch);

            RunBranches branches = await _hub.GetRunBranches(id);
            Assert.Equal("Repo", branches.Repository);
            Assert.Equal("main", branches.SourceBranch);
            Assert.Equal("codeassistant/feature", branches.Branch);
            Assert.False(branches.BranchExists);

            _fixture.Git(_fixture.Root, "branch", "codeassistant/feature");
            Assert.True((await _hub.GetRunBranches(id)).BranchExists);

            _fixture.Git(_fixture.Root, "branch", "-D", "codeassistant/feature");
            Assert.False((await _hub.GetRunBranches(id)).BranchExists);
        }

        [Fact]
        public async Task StartImplementation_OnDetachedHead_HasNoSourceBranch()
        {
            _fixture.Git(_fixture.Root, "checkout", "--detach");
            string id = await _hub.StartImplementation(new ImplementationSettings("Repo", "feature.plan.md"));
            Assert.Null(_registry.Get(id)!.SourceBranch);
            Assert.Null((await _hub.GetRunBranches(id)).SourceBranch);
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            await _registry.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            _fixture.Dispose();
        }

        private sealed class BlockingRunner : IImplementationRunner
        {
            public async Task<ImplementationResult> RunAsync(ImplementationRequest request, IImplementationInteraction interaction, CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("The runner should remain blocked until cancelled.");
            }
        }

        private sealed class NoopGroups : IGroupManager
        {
            public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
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
