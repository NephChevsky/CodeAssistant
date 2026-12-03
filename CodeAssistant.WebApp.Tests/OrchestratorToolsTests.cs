using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using CodeAssistant.Lib.Tools;
using Xunit;
using static CodeAssistant.WebApp.Tests.OrchestratorToolsTestSupport;

namespace CodeAssistant.WebApp.Tests;

public sealed class OrchestratorToolsTests
{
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
            var writable = new WritableRepositoryTools(new RepositorySandbox(root, [".git"]), repo.Options, task.Id, workspace.ProtectedPaths, repo.CreateGitClient());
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

    private static ImplementationGitFixture TwoPhases(PlanTask first, PlanTask second) =>
        ImplementationGitFixture.WithPhases(new PlanPhase { Name = "One", Tasks = [first] }, new PlanPhase { Name = "Two", Tasks = [second] });

    [Fact]
    public async Task Spawn_RejectsTaskWhileEarlierPhaseUnfinished()
    {
        using var repo = TwoPhases(Task1(), Task2());
        var (workspace, tools, runner) = await CreateAsync(repo);
        string todo = await tools.SpawnImplementerAsync(["T2"]);
        Assert.StartsWith("Rejected:", todo);
        Assert.Contains("T1", todo);
        await workspace.SetStatusAsync("T1", PlanTaskStatus.Failed);
        string failed = await tools.SpawnImplementerAsync(["T2"]);
        Assert.StartsWith("Rejected:", failed);
        Assert.Contains("T1", failed);
        Assert.Empty(runner.PreviousReviews);
        Assert.Equal(PlanTaskStatus.Todo, workspace.Plan.Phases[1].Tasks[0].Status);
    }

    [Theory]
    [InlineData(PlanTaskStatus.Done)]
    [InlineData(PlanTaskStatus.Skipped)]
    public async Task Spawn_AllowsTaskOnceEarlierPhaseDoneOrSkipped(PlanTaskStatus status)
    {
        using var repo = TwoPhases(Task1(), Task2());
        var (workspace, tools, _) = await CreateAsync(repo);
        await workspace.SetStatusAsync("T1", status);
        Assert.Contains("T2: completed", await tools.SpawnImplementerAsync(["T2"]));
    }

    [Fact]
    public async Task Spawn_FeedbackRoundReopenedEarlierTaskBlocksLaterPhase()
    {
        using var repo = TwoPhases(Task1(), Task2());
        var (workspace, tools, runner) = await CreateAsync(repo);
        await workspace.SetStatusAsync("T1", PlanTaskStatus.Done);
        await workspace.SetStatusAsync("T2", PlanTaskStatus.Done);
        tools.BeginFeedbackRound();
        string reopened = await tools.SpawnImplementerAsync(["T1"]);
        Assert.False(reopened.StartsWith("Rejected:", StringComparison.Ordinal), reopened);
        string blocked = await tools.SpawnImplementerAsync(["T2"]);
        Assert.StartsWith("Rejected:", blocked);
        Assert.Contains("T1", blocked);
        runner.Verdict = ReviewVerdict.Approve;
        Assert.Contains("approved", await tools.SpawnReviewerAsync("T1"));
        Assert.Contains("T2: completed", await tools.SpawnImplementerAsync(["T2"]));
    }

    [Fact]
    public async Task Spawn_RejectsMixedPhaseBatchWithReopenedEarlierTask()
    {
        var first = Task1();
        first.ParallelWith.Add("T2");
        using var repo = TwoPhases(first, Task2());
        var (workspace, tools, runner) = await CreateAsync(repo);
        await workspace.SetStatusAsync("T1", PlanTaskStatus.Done);
        await workspace.SetStatusAsync("T2", PlanTaskStatus.Done);
        tools.BeginFeedbackRound();
        string result = await tools.SpawnImplementerAsync(["T1", "T2"]);
        Assert.StartsWith("Rejected:", result);
        Assert.Contains("T1", result);
        Assert.Empty(runner.PreviousReviews);
    }}
