using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using Xunit;
using static CodeAssistant.WebApp.Tests.OrchestratorToolsTestSupport;

namespace CodeAssistant.WebApp.Tests;

public sealed class OrchestratorToolsCompletionTests
{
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
}
