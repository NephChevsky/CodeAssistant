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
    public async Task Merge_FreshUntrackedSavedPlanSucceeds()
    {
        using var repo = new ImplementationGitFixture(false);
        var workspace = await repo.OpenAsync();
        await workspace.SetStatusAsync("T1", PlanTaskStatus.Done);
        await workspace.CommitPlanAsync("Save completed task");
        var result = await workspace.MergeAsync();
        Assert.True(result.Succeeded, result.Output);
        Assert.Equal(PlanTaskStatus.Done, FeaturePlanJson.Deserialize(File.ReadAllText(Path.ChangeExtension(repo.Request.PlanMarkdownPath, ".json"))).Phases[0].Tasks[0].Status);
        Assert.False(Directory.Exists(workspace.WorktreePath));
        Assert.Equal(3, repo.Git(repo.Root, "rev-list", "--parents", "-n", "1", "HEAD").Trim().Split(' ').Length);
        Assert.Equal("", repo.Git(repo.Root, "branch", "--list", workspace.Branch).Trim());
    }


    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Merge_UncommittedPlanVersionsAreReplacedOnSuccess(bool commitPlan, bool stagePlan)
    {
        using var repo = new ImplementationGitFixture(commitPlan);
        var workspace = await repo.OpenAsync();
        await workspace.SetStatusAsync("T1", PlanTaskStatus.Done);
        await workspace.CommitPlanAsync("Save completed task");
        string json = Path.ChangeExtension(repo.Request.PlanMarkdownPath, ".json");
        File.AppendAllText(json, "  \n");
        if (stagePlan) repo.Git(repo.Root, "add", "Plans/feature.plan.md", "Plans/feature.plan.json");
        File.AppendAllText(json, "\n");

        var result = await workspace.MergeAsync();

        Assert.True(result.Succeeded, result.Output);
        Assert.Equal(PlanTaskStatus.Done, FeaturePlanJson.Deserialize(File.ReadAllText(json)).Phases[0].Tasks[0].Status);
        Assert.Equal("", repo.Git(repo.Root, "status", "--porcelain", "--", "Plans").Trim());
        Assert.False(Directory.Exists(workspace.WorktreePath));
        Assert.Empty(Directory.GetDirectories(Path.Combine(repo.Root, "Plans"), ".codeassistant-backup-*"));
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
