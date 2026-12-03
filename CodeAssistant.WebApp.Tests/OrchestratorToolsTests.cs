using System.Collections.Concurrent;
using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using CodeAssistant.Lib.Tools;
using Xunit;

namespace CodeAssistant.WebApp.Tests;

[Collection("Isolated git environment")]
public sealed class OrchestratorToolsTests
{
    private static PlanTask Task1() => new() { Id = "T1", Title = "One" };
    private static PlanTask Task2() => new() { Id = "T2", Title = "Two" };

    [Fact]
    public async Task Spawn_RejectsUnfinishedDependencyAndMissingParallelLink()
    {
        var second = Task2();
        second.DependsOn.Add("T1");
        using var repo = new ImplementationGitFixture(Task1(), second);
        var (workspace, tools, runner) = await CreateAsync(repo);
        string dependency = await tools.SpawnImplementerAsync(["T2"]);
        Assert.StartsWith("Rejected:", dependency);
        Assert.Contains("T1", dependency);
        workspace.Plan.Phases[0].Tasks[1].DependsOn.Clear();
        string parallel = await tools.SpawnImplementerAsync(["T1", "T2"]);
        Assert.StartsWith("Rejected:", parallel);
        Assert.Contains("parallelWith", parallel);
        Assert.Contains("T1", parallel);
        Assert.Contains("T2", parallel);
        Assert.Empty(runner.PreviousReviews);
    }

    [Fact]
    public async Task ParallelSpawns_ReachBarrierAndBothWritesAreAccepted()
    {
        var first = Task1();
        first.ParallelWith.Add("T2");
        using var repo = new ImplementationGitFixture(first, Task2());
        var (workspace, tools, runner) = await CreateAsync(repo);
        var firstWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int arrivals = 0;
        string? second = null;
        runner.Implement = async (task, _) =>
        {
            string root = workspace.TaskWorktreePath(task.Id);
            var writable = new WritableRepositoryTools(new RepositorySandbox(root, [".git"]), repo.Options, task.Id, workspace.ProtectedPaths, new GitClient());
            if (task.Id == "T1")
            {
                Assert.StartsWith("Wrote ", writable.WriteFile("task.txt", "first\n"));
                firstWritten.TrySetResult();
            }
            else
            {
                await firstWritten.Task.WaitAsync(TimeSpan.FromSeconds(10));
                second = writable.WriteFile("task.txt", "second\n");
            }
            if (Interlocked.Increment(ref arrivals) == 2) bothReached.TrySetResult();
            await bothReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return Report(task.Id) with { FilesChanged = ["task.txt"] };
        };
        string result = await tools.SpawnImplementerAsync(["T1", "T2"]).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(2, arrivals);
        Assert.Contains("T1: completed", result);
        Assert.Contains("T2: completed", result);
        Assert.Contains("task.txt", result);
        Assert.DoesNotContain("being changed by task", result);
        Assert.StartsWith("Wrote ", second);
        Assert.Equal("first\n", File.ReadAllText(Path.Combine(workspace.TaskWorktreePath("T1"), "task.txt")));
        Assert.Equal("second\n", File.ReadAllText(Path.Combine(workspace.TaskWorktreePath("T2"), "task.txt")));
        Assert.Equal("initial\n", File.ReadAllText(Path.Combine(workspace.WorktreePath, "task.txt")));
        Assert.Equal("", repo.Git(workspace.WorktreePath, "status", "--porcelain", "--", "task.txt").Trim());
    }

    [Fact]
    public async Task ApproveOverlappingTaskReturnsConflictAndRespawnReceivesIt()
    {
        var first = Task1();
        first.ParallelWith.Add("T2");
        using var repo = new ImplementationGitFixture(first, Task2());
        var (workspace, tools, runner) = await CreateAsync(repo);
        runner.Verdict = ReviewVerdict.Approve;
        runner.Implement = async (task, _) =>
        {
            await File.WriteAllTextAsync(Path.Combine(workspace.TaskWorktreePath(task.Id), "task.txt"), task.Id + " edit\n");
            return Report(task.Id) with { FilesChanged = ["task.txt"] };
        };
        await tools.SpawnImplementerAsync(["T1", "T2"]);
        Assert.Contains("approved, committed", await tools.SpawnReviewerAsync("T1"));
        string head = repo.Git(workspace.WorktreePath, "rev-parse", "HEAD").Trim();

        string conflict = await tools.SpawnReviewerAsync("T2");
        Assert.Contains("Integration conflict", conflict);
        Assert.Contains("task.txt", conflict);
        Assert.Contains("attempt 1/3", conflict);
        Assert.Equal(PlanTaskStatus.InProgress, workspace.Plan.Phases[0].Tasks[1].Status);
        Assert.Equal(head, repo.Git(workspace.WorktreePath, "rev-parse", "HEAD").Trim());
        Assert.Contains("<<<<<<<", File.ReadAllText(Path.Combine(workspace.TaskWorktreePath("T2"), "task.txt")));

        string respawn = await tools.SpawnImplementerAsync(["T2"]);
        Assert.False(respawn.StartsWith("Rejected:", StringComparison.Ordinal), respawn);
        Assert.Contains("Integration conflict", runner.PreviousReviews.Last());
        Assert.Contains("task.txt", runner.PreviousReviews.Last());
    }

    [Fact]
    public async Task ReviewerWithoutPendingReportIsRejected()
    {
        using var repo = new ImplementationGitFixture(Task1());
        var (_, tools, _) = await CreateAsync(repo);
        string result = await tools.SpawnReviewerAsync("T1");
        Assert.StartsWith("Rejected:", result);
        Assert.Contains("pending report", result);
    }

    [Fact]
    public async Task ApproveCommitsTaskChangesAndDoneStatusOnRunBranch()
    {
        using var repo = new ImplementationGitFixture(Task1());
        var (workspace, tools, runner) = await CreateAsync(repo);
        runner.Verdict = ReviewVerdict.Approve;
        await tools.SpawnImplementerAsync(["T1"]);
        string before = repo.Git(workspace.WorktreePath, "rev-list", "--count", "HEAD").Trim();
        Assert.Equal("initial\n", File.ReadAllText(Path.Combine(workspace.WorktreePath, "task.txt")));
        string taskPath = workspace.TaskWorktreePath("T1");
        string taskBranch = workspace.TaskBranch("T1");
        string result = await tools.SpawnReviewerAsync("T1");
        Assert.Equal(int.Parse(before) + 1, int.Parse(repo.Git(workspace.WorktreePath, "rev-list", "--count", "HEAD").Trim()));
        Assert.Equal("T1: One", repo.Git(workspace.WorktreePath, "log", "-1", "--format=%s").Trim());
        Assert.False(Directory.Exists(taskPath));
        Assert.Equal("", repo.Git(workspace.WorktreePath, "branch", "--list", taskBranch).Trim());
        Assert.Contains("approved, committed", result);
        Assert.Equal(PlanTaskStatus.Done, repo.ReadPlan(workspace).Phases[0].Tasks[0].Status);
        string names = repo.Git(workspace.WorktreePath, "show", "--format=", "--name-only", "HEAD");
        Assert.Contains("task.txt", names);
        Assert.Contains(workspace.PlanJsonRelativePath, names);
        Assert.Equal("T1 change\n", repo.Git(workspace.WorktreePath, "show", "HEAD:task.txt"));
        Assert.Contains("done", repo.Git(workspace.WorktreePath, "show", "HEAD:" + workspace.PlanJsonRelativePath));
        Assert.Contains(("T1", PlanTaskStatus.Done), runner.Interaction.Statuses);
    }

    [Fact]
    public async Task ThreeRejectsFailAndRetryReceivesFindingsWithResetAttempts()
    {
        using var repo = new ImplementationGitFixture(Task1());
        var (workspace, tools, runner) = await CreateAsync(repo);
        string result = "";
        for (int i = 0; i < 3; i++)
        {
            await tools.SpawnImplementerAsync(["T1"]);
            result = await tools.SpawnReviewerAsync("T1");
        }
        Assert.Contains("ask_user", result);
        Assert.Equal(PlanTaskStatus.Failed, repo.ReadPlan(workspace).Phases[0].Tasks[0].Status);
        Assert.StartsWith("Rejected:", await tools.CompleteRunAsync("not complete"));
        string retry = await tools.SpawnImplementerAsync(["T1"]);
        Assert.False(retry.StartsWith("Rejected:", StringComparison.Ordinal), retry);
        Assert.Equal("fix the test", runner.PreviousReviews.Last());
        Assert.Equal(PlanTaskStatus.InProgress, workspace.Plan.Phases[0].Tasks[0].Status);
        string retryReview = await tools.SpawnReviewerAsync("T1");
        Assert.Contains("attempt 1/3", retryReview);
        Assert.Equal(PlanTaskStatus.InProgress, workspace.Plan.Phases[0].Tasks[0].Status);
    }

    [Fact]
    public async Task SkipOnlyFailed_RemovesTaskWorktreeAndPersistsSkipped()
    {
        using var repo = new ImplementationGitFixture(Task1());
        var (workspace, tools, _) = await CreateAsync(repo);
        Assert.StartsWith("Rejected:", await tools.SkipTaskAsync("T1", "not failed"));
        for (int i = 0; i < 3; i++)
        {
            await tools.SpawnImplementerAsync(["T1"]);
            await tools.SpawnReviewerAsync("T1");
        }
        Assert.Equal("T1 change\n", File.ReadAllText(Path.Combine(workspace.TaskWorktreePath("T1"), "task.txt")));
        Assert.StartsWith("Skipped", await tools.SkipTaskAsync("T1", "test skip"));
        Assert.False(Directory.Exists(workspace.TaskWorktreePath("T1")));
        Assert.Equal("", repo.Git(workspace.WorktreePath, "branch", "--list", workspace.TaskBranch("T1")).Trim());
        Assert.Equal("initial\n", File.ReadAllText(Path.Combine(workspace.WorktreePath, "task.txt")));
        Assert.Equal(PlanTaskStatus.Skipped, repo.ReadPlan(workspace).Phases[0].Tasks[0].Status);
        Assert.Equal("", repo.Git(workspace.WorktreePath, "status", "--porcelain").Trim());
        Assert.Contains("skipped", repo.Git(workspace.WorktreePath, "show", "HEAD:" + workspace.PlanJsonRelativePath));
    }

    [Fact]
    public async Task CompleteRunRejectsTodoAndDoneCanReopenOnlyInFeedbackRound()
    {
        using var repo = new ImplementationGitFixture(Task1());
        var (workspace, tools, runner) = await CreateAsync(repo);
        Assert.StartsWith("Rejected:", await tools.CompleteRunAsync("unfinished"));
        runner.Verdict = ReviewVerdict.Approve;
        await tools.SpawnImplementerAsync(["T1"]);
        await tools.SpawnReviewerAsync("T1");
        Assert.StartsWith("Rejected:", await tools.SpawnImplementerAsync(["T1"]));
        Assert.Equal("Run completed.", await tools.CompleteRunAsync("done"));
        Assert.Equal(RunState.Completed, tools.TakeCompletion()!.Outcome);
        tools.BeginFeedbackRound();
        string reopened = await tools.SpawnImplementerAsync(["T1"]);
        Assert.False(reopened.StartsWith("Rejected:", StringComparison.Ordinal), reopened);
        Assert.Equal(PlanTaskStatus.InProgress, workspace.Plan.Phases[0].Tasks[0].Status);
    }

    [Fact]
    public async Task CompleteRunRejectsUntrackedNonIgnoredFileInRunWorktree()
    {
        using var repo = new ImplementationGitFixture(Task1());
        var (workspace, tools, runner) = await CreateAsync(repo);
        runner.Verdict = ReviewVerdict.Approve;
        await tools.SpawnImplementerAsync(["T1"]);
        await tools.SpawnReviewerAsync("T1");
        string file = Path.Combine(workspace.WorktreePath, "notes for review.txt");
        File.WriteAllText(file, "notes\n");

        string rejected = await tools.CompleteRunAsync("done");
        Assert.StartsWith("Rejected: the run worktree has uncommitted changes:", rejected);
        Assert.Contains("notes for review.txt", rejected);
        Assert.Contains("Resolve, commit or discard them before completing.", rejected);
        Assert.Null(tools.TakeCompletion());

        File.Delete(file);
        Assert.Equal("Run completed.", await tools.CompleteRunAsync("done"));
    }

    [Fact]
    public async Task CompleteRunIgnoresIgnoredFilesAndPlanFiles()
    {
        using var repo = new ImplementationGitFixture(Task1());
        File.WriteAllText(Path.Combine(repo.Root, ".gitignore"), "bin/\n");
        repo.Git(repo.Root, "add", ".gitignore");
        repo.Git(repo.Root, "commit", "-m", "ignore bin");
        var (workspace, tools, runner) = await CreateAsync(repo);
        runner.Verdict = ReviewVerdict.Approve;
        await tools.SpawnImplementerAsync(["T1"]);
        await tools.SpawnReviewerAsync("T1");
        Directory.CreateDirectory(Path.Combine(workspace.WorktreePath, "bin"));
        File.WriteAllText(Path.Combine(workspace.WorktreePath, "bin", "output.txt"), "out\n");
        string planJson = Path.Combine(workspace.WorktreePath, workspace.PlanJsonRelativePath);
        File.AppendAllText(planJson, "\n");
        foreach (string protectedPath in workspace.ProtectedPaths.Where(p => p.EndsWith(".plan.md", StringComparison.Ordinal)))
            File.AppendAllText(Path.Combine(workspace.WorktreePath, protectedPath), "\n");
        Assert.NotEqual("", repo.Git(workspace.WorktreePath, "status", "--porcelain", "--", workspace.PlanJsonRelativePath).Trim());

        Assert.Equal("Run completed.", await tools.CompleteRunAsync("done"));
        Assert.Equal(RunState.Completed, tools.TakeCompletion()!.Outcome);
    }

    [Fact]
    public async Task CompleteRunRejectsWhenRunWorktreeCannotBeInspected()
    {
        using var repo = new ImplementationGitFixture(Task1());
        var (workspace, tools, runner) = await CreateAsync(repo);
        runner.Verdict = ReviewVerdict.Approve;
        await tools.SpawnImplementerAsync(["T1"]);
        await tools.SpawnReviewerAsync("T1");
        string gitFile = Path.Combine(workspace.WorktreePath, ".git");
        string backup = gitFile + ".bak";
        File.Move(gitFile, backup);
        try
        {
            Assert.StartsWith("Rejected: could not inspect the run worktree:", await tools.CompleteRunAsync("done"));
            Assert.Null(tools.TakeCompletion());
        }
        finally
        {
            File.Move(backup, gitFile);
        }
    }

    [Fact]
    public async Task IncompleteReportLeavesInProgressAndDoesNotConsumeReviewAttempt()
    {
        using var repo = new ImplementationGitFixture(Task1());
        var (workspace, tools, runner) = await CreateAsync(repo);
        runner.Implement = (task, _) => Task.FromResult(Report(task.Id) with { Completed = false });
        await tools.SpawnImplementerAsync(["T1"]);
        Assert.Equal(PlanTaskStatus.InProgress, repo.ReadPlan(workspace).Phases[0].Tasks[0].Status);
        Assert.StartsWith("Rejected:", await tools.SpawnReviewerAsync("T1"));
        runner.Implement = null;
        await tools.SpawnImplementerAsync(["T1"]);
        Assert.Contains("attempt 1/3", await tools.SpawnReviewerAsync("T1"));
    }

    private static TaskReport Report(string id) => new(id, true, "implemented", [], [], [], null);

    private static async Task<(ImplementationWorkspace, OrchestratorTools, FakeRunner)> CreateAsync(ImplementationGitFixture repo)
    {
        var workspace = await repo.OpenAsync();
        var interaction = new RecordingInteraction();
        var runner = new FakeRunner(interaction);
        return (workspace, new OrchestratorTools(workspace, runner, interaction, repo.Options), runner);
    }

    private sealed class FakeRunner(RecordingInteraction interaction) : ISubAgentRunner
    {
        public RecordingInteraction Interaction { get; } = interaction;
        public ConcurrentQueue<string?> PreviousReviews { get; } = new();
        public ReviewVerdict Verdict { get; set; } = ReviewVerdict.Reject;
        public Func<PlanTask, string?, Task<TaskReport>>? Implement { get; set; }

        public async Task<TaskReport> RunImplementerAsync(IReadOnlyList<PlanTask> tasks, TaskWorktree taskWorktree, string? instructions, string? previousReview, AgentModel model, CancellationToken cancellationToken)
        {
            PlanTask task = Assert.Single(tasks);
            PreviousReviews.Enqueue(previousReview);
            if (Implement is not null) return await Implement(task, previousReview);
            string path = task.Id == "T1" ? "task.txt" : "other.txt";
            await File.WriteAllTextAsync(Path.Combine(taskWorktree.Path, path), task.Id + " change\n", cancellationToken);
            return Report(task.Id) with { FilesChanged = [path] };
        }

        public Task<ReviewReport?> RunReviewerAsync(PlanTask task, TaskWorktree taskWorktree, TaskReport report, AgentModel model, CancellationToken cancellationToken) =>
            Task.FromResult<ReviewReport?>(new(task.Id, Verdict, ["fix the test"], "verified"));

        public Task<RunReport> RunReporterAsync(string summary, string diffStat, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class RecordingInteraction : IImplementationInteraction
    {
        public ConcurrentQueue<(string, PlanTaskStatus)> Statuses { get; } = new();
        public ConcurrentQueue<PlannerQuestion> Questions { get; } = new();
        public void OnStateChanged(RunState state) { }
        public void OnAgentStarted(AgentInfo agent) { }
        public void OnAgentFinished(string agentId, string summary) { }
        public void OnAgentMessage(string agentId, string markdown) { }
        public void OnToolInvoked(string agentId, string toolName, string summary) { }
        public void OnAgentReasoning(string agentId, string text) { }
        public void OnAgentToolStarted(string agentId, string toolName) { }
        public void OnUsage(decimal runCost) { }
        public void OnTaskStatusChanged(string taskId, PlanTaskStatus status) => Statuses.Enqueue((taskId, status));
        public Task<string> AskUserAsync(PlannerQuestion question, CancellationToken cancellationToken) { Questions.Enqueue(question); return Task.FromResult("answer"); }
        public Task<PlanReview> ReviewRunAsync(RunReview review, CancellationToken cancellationToken) => Task.FromResult(new PlanReview(true));
    }
}
