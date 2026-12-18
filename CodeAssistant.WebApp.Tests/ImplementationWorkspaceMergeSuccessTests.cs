using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using Xunit;

namespace CodeAssistant.WebApp.Tests;

public sealed class ImplementationWorkspaceMergeSuccessTests
{
    [Fact]
    public async Task Merge_CreatesMergeCommitAndRemovesWorktreeAndBranch()
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        File.WriteAllText(Path.Combine(workspace.WorktreePath, "task.txt"), "merged change\n");
        await workspace.CommitTaskAsync(workspace.Plan.Phases[0].Tasks[0], ["task.txt"]);
        string original = repo.Git(repo.Root, "rev-parse", "HEAD").Trim();
        var result = await workspace.MergeAsync();
        Assert.True(result.Succeeded, result.Output);
        string[] parents = repo.Git(repo.Root, "rev-list", "--parents", "-n", "1", "HEAD").Trim().Split(' ');
        Assert.Equal(3, parents.Length);
        Assert.Equal(original, parents[1]);
        Assert.False(Directory.Exists(workspace.WorktreePath));
        Assert.Equal("", repo.Git(repo.Root, "branch", "--list", workspace.Branch).Trim());
    }


    [Fact]
    public async Task Merge_KeepsLockedRunWorktreeAndReportsSuccess()
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        File.WriteAllText(Path.Combine(workspace.WorktreePath, "task.txt"), "merged change\n");
        await workspace.CommitTaskAsync(workspace.Plan.Phases[0].Tasks[0], ["task.txt"]);
        repo.Git(repo.Root, "worktree", "lock", workspace.WorktreePath);
        try
        {
            var result = await workspace.MergeAsync();
            Assert.True(result.Succeeded, result.Output);
            Assert.Equal(3, repo.Git(repo.Root, "rev-list", "--parents", "-n", "1", "HEAD").Trim().Split(' ').Length);
            Assert.Contains("worktree kept at", result.Output);
            Assert.Contains("could not be removed", result.Output);
            Assert.True(Directory.Exists(workspace.WorktreePath));
            Assert.NotEmpty(repo.Git(repo.Root, "branch", "--list", workspace.Branch).Trim());
        }
        finally
        {
            repo.Git(repo.Root, "worktree", "unlock", workspace.WorktreePath);
        }
    }

    [Fact]
    public async Task Merge_RemovesCleanWorktreeContainingOnlyIgnoredBuildOutput()
    {
        using var repo = new ImplementationGitFixture();
        File.WriteAllText(Path.Combine(repo.Root, ".gitignore"), "bin/\n");
        repo.Git(repo.Root, "add", ".gitignore");
        repo.Git(repo.Root, "commit", "-m", "Ignore build output");
        var workspace = await repo.OpenAsync();
        Directory.CreateDirectory(Path.Combine(workspace.WorktreePath, "bin"));
        File.WriteAllText(Path.Combine(workspace.WorktreePath, "bin", "output.txt"), "disposable");
        var result = await workspace.MergeAsync();
        Assert.True(result.Succeeded, result.Output);
        Assert.False(Directory.Exists(workspace.WorktreePath));
        Assert.Empty(repo.Git(repo.Root, "branch", "--list", workspace.Branch).Trim());
    }


    [Fact]
    public async Task Merge_RemovesWorktreeContainingIgnoredFilesWithLongPaths()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var repo = new ImplementationGitFixture();
        File.WriteAllText(Path.Combine(repo.Root, ".gitignore"), "deep/\n");
        repo.Git(repo.Root, "add", ".gitignore");
        repo.Git(repo.Root, "commit", "-m", "Ignore deep output");
        var workspace = await repo.OpenAsync();
        string directory = Path.Combine(workspace.WorktreePath, "deep");
        for (int i = 0; i < 8; i++) directory = Path.Combine(directory, new string('d', 40));
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "output.txt");
        File.WriteAllText(file, "disposable");
        Assert.True(file.Length > 300);

        var result = await workspace.MergeAsync();

        Assert.True(result.Succeeded, result.Output);
        Assert.DoesNotContain("could not be removed", result.Output);
        Assert.False(Directory.Exists(workspace.WorktreePath));
        Assert.Empty(repo.Git(repo.Root, "branch", "--list", workspace.Branch).Trim());
    }

    [Fact]
    public async Task Merge_NoCommitsSucceedsAndCleansUp()
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        await workspace.SetStatusAsync("T1", PlanTaskStatus.Done);
        string head = repo.Git(repo.Root, "rev-parse", "HEAD").Trim();
        var result = await workspace.MergeAsync();
        Assert.True(result.Succeeded, result.Output);
        Assert.Contains("Nothing to merge: the run branch has no new commits.", result.Output);
        Assert.Equal(head, repo.Git(repo.Root, "rev-parse", "HEAD").Trim());
        Assert.Equal(PlanTaskStatus.Done, repo.ReadPlan(workspace).Phases[0].Tasks[0].Status);
        Assert.False(Directory.Exists(workspace.WorktreePath));
        Assert.Equal("", repo.Git(repo.Root, "branch", "--list", workspace.Branch).Trim());
    }

    [Fact]
    public async Task Merge_RunBranchAncestorOfAdvancedOriginalIsNoOp()
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        File.WriteAllText(Path.Combine(repo.Root, "other.txt"), "advanced\n");
        repo.Git(repo.Root, "add", "other.txt");
        repo.Git(repo.Root, "commit", "-m", "Advance original");
        string head = repo.Git(repo.Root, "rev-parse", "HEAD").Trim();
        var result = await workspace.MergeAsync();
        Assert.True(result.Succeeded, result.Output);
        Assert.Contains("Nothing to merge", result.Output);
        Assert.Equal(head, repo.Git(repo.Root, "rev-parse", "HEAD").Trim());
        Assert.False(Directory.Exists(workspace.WorktreePath));
        Assert.Empty(repo.Git(repo.Root, "branch", "--list", workspace.Branch).Trim());
    }

    [Fact]
    public async Task Merge_NoCommitsKeepsDirtyRunWorktree()
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        File.WriteAllText(Path.Combine(workspace.WorktreePath, "notes.txt"), "preserve\n");
        var result = await workspace.MergeAsync();
        Assert.True(result.Succeeded, result.Output);
        Assert.Contains("Nothing to merge", result.Output);
        Assert.Contains("worktree kept", result.Output);
        Assert.True(Directory.Exists(workspace.WorktreePath));
        Assert.NotEmpty(repo.Git(repo.Root, "branch", "--list", workspace.Branch).Trim());
    }

    [Fact]
    public async Task Merge_LeavesRepositoryPlansUntouched()
    {
        using var repo = new ImplementationGitFixture();
        string plans = Path.Combine(repo.Root, "Plans");
        Directory.CreateDirectory(plans);
        string json = Path.Combine(plans, "feature.plan.json");
        string md = Path.Combine(plans, "feature.plan.md");
        File.WriteAllText(json, "repository json sentinel");
        File.WriteAllText(md, "repository markdown sentinel");
        string status = repo.Git(repo.Root, "status", "--porcelain", "--untracked-files=all", "--", "Plans");
        var workspace = await repo.OpenAsync();
        File.WriteAllText(Path.Combine(workspace.WorktreePath, "task.txt"), "branch change\n");
        await workspace.CommitTaskAsync(workspace.Plan.Phases[0].Tasks[0], ["task.txt"]);
        await workspace.SetStatusAsync("T1", PlanTaskStatus.Done);
        var result = await workspace.MergeAsync();
        Assert.True(result.Succeeded, result.Output);
        Assert.Equal("branch change\n", File.ReadAllText(Path.Combine(repo.Root, "task.txt")));
        Assert.Equal("repository json sentinel", File.ReadAllText(json));
        Assert.Equal("repository markdown sentinel", File.ReadAllText(md));
        Assert.Equal(status, repo.Git(repo.Root, "status", "--porcelain", "--untracked-files=all", "--", "Plans"));
    }

    [Fact]
    public async Task Merge_RemovesRemainingTaskWorktreesAndPlanDirectory()
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        var worktree = await workspace.GetOrCreateTaskWorktreeAsync(workspace.Plan.Phases[0].Tasks[0]);
        string planDirectory = Path.GetDirectoryName(workspace.WorktreePath)!;

        var result = await workspace.MergeAsync();

        Assert.True(result.Succeeded, result.Output);
        Assert.False(Directory.Exists(worktree.Path));
        Assert.False(Directory.Exists(planDirectory));
        Assert.Equal("", repo.Git(repo.Root, "branch", "--list", "codeassistant/*").Trim());
    }
}
