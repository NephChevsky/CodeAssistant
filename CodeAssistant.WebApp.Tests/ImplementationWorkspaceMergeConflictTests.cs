using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using Xunit;

namespace CodeAssistant.WebApp.Tests;

public sealed class ImplementationWorkspaceMergeConflictTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Merge_DeletedTrackedJsonIsRestoredOnFailureAndReplacedOnSuccess(bool conflict)
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        await workspace.SetStatusAsync("T1", PlanTaskStatus.Done);
        await workspace.CommitPlanAsync("Save completed task");
        if (conflict)
        {
            File.WriteAllText(Path.Combine(workspace.WorktreePath, "task.txt"), "branch\n");
            await workspace.CommitTaskAsync(workspace.Plan.Phases[0].Tasks[0], ["task.txt"]);
            File.WriteAllText(Path.Combine(repo.Root, "task.txt"), "original\n");
            repo.Git(repo.Root, "add", "task.txt");
            repo.Git(repo.Root, "commit", "-m", "original change");
        }
        string json = Path.ChangeExtension(repo.Request.PlanMarkdownPath, ".json");
        File.Delete(json);
        string beforeStatus = repo.Git(repo.Root, "status", "--porcelain", "--", "Plans");
        var result = await workspace.MergeAsync();
        Assert.Equal(!conflict, result.Succeeded);
        if (conflict)
        {
            Assert.False(File.Exists(json));
            Assert.Equal(beforeStatus, repo.Git(repo.Root, "status", "--porcelain", "--", "Plans"));
            Assert.True(Directory.Exists(workspace.WorktreePath));
        }
        else
        {
            Assert.Equal(PlanTaskStatus.Done, FeaturePlanJson.Deserialize(File.ReadAllText(json)).Phases[0].Tasks[0].Status);
        }
    }

    [Fact]
    public async Task Merge_UnrelatedOverlapStillBlocksWithoutTouchingPlan()
    {
        using var repo = new ImplementationGitFixture(false);
        var workspace = await repo.OpenAsync();
        File.WriteAllText(Path.Combine(workspace.WorktreePath, "task.txt"), "branch\n");
        await workspace.CommitTaskAsync(workspace.Plan.Phases[0].Tasks[0], ["task.txt"]);
        File.WriteAllText(Path.Combine(repo.Root, "task.txt"), "local\n");
        byte[] md = File.ReadAllBytes(repo.Request.PlanMarkdownPath);
        byte[] json = File.ReadAllBytes(Path.ChangeExtension(repo.Request.PlanMarkdownPath, ".json"));
        string head = repo.Git(repo.Root, "rev-parse", "HEAD");
        var result = await workspace.MergeAsync();
        Assert.False(result.Succeeded);
        Assert.Contains("task.txt", result.Output);
        Assert.Equal(md, File.ReadAllBytes(repo.Request.PlanMarkdownPath));
        Assert.Equal(json, File.ReadAllBytes(Path.ChangeExtension(repo.Request.PlanMarkdownPath, ".json")));
        Assert.Equal("local\n", File.ReadAllText(Path.Combine(repo.Root, "task.txt")));
        Assert.Equal(head, repo.Git(repo.Root, "rev-parse", "HEAD"));
        Assert.True(Directory.Exists(workspace.WorktreePath));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Merge_ConflictRestoresPlanFilesAndIndex(bool commitPlan, bool stagePlan)
    {
        using var repo = new ImplementationGitFixture(commitPlan);
        var workspace = await repo.OpenAsync();
        File.WriteAllText(Path.Combine(workspace.WorktreePath, "task.txt"), "branch\n");
        await workspace.CommitTaskAsync(workspace.Plan.Phases[0].Tasks[0], ["task.txt"]);
        File.WriteAllText(Path.Combine(repo.Root, "task.txt"), "original\n");
        repo.Git(repo.Root, "add", "task.txt");
        repo.Git(repo.Root, "commit", "-m", "original change");
        string md = repo.Request.PlanMarkdownPath;
        string json = Path.ChangeExtension(md, ".json");
        File.AppendAllText(json, "  \n");
        if (stagePlan) repo.Git(repo.Root, "add", "Plans/feature.plan.md", "Plans/feature.plan.json");
        File.AppendAllText(json, "\n");
        byte[] beforeMd = File.ReadAllBytes(md), beforeJson = File.ReadAllBytes(json);
        string beforeStatus = repo.Git(repo.Root, "status", "--porcelain", "--untracked-files=all", "--", "Plans");
        string beforeIndex = repo.Git(repo.Root, "ls-files", "--stage", "--", "Plans");
        string beforeHead = repo.Git(repo.Root, "rev-parse", "HEAD");

        var result = await workspace.MergeAsync();

        Assert.False(result.Succeeded);
        Assert.Contains("CONFLICT", result.Output);
        Assert.Equal(beforeMd, File.ReadAllBytes(md));
        Assert.Equal(beforeJson, File.ReadAllBytes(json));
        Assert.Equal(beforeStatus, repo.Git(repo.Root, "status", "--porcelain", "--untracked-files=all", "--", "Plans"));
        Assert.Equal(beforeIndex, repo.Git(repo.Root, "ls-files", "--stage", "--", "Plans"));
        Assert.Equal(beforeHead, repo.Git(repo.Root, "rev-parse", "HEAD"));
        Assert.False(File.Exists(Path.Combine(repo.Root, ".git", "MERGE_HEAD")));
        Assert.True(Directory.Exists(workspace.WorktreePath));
        Assert.Empty(Directory.GetDirectories(Path.Combine(repo.Root, "Plans"), ".codeassistant-backup-*"));
    }


    [Fact]
    public async Task Merge_ConflictAbortsAndKeepsWorktree()
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        File.WriteAllText(Path.Combine(workspace.WorktreePath, "task.txt"), "worktree\n");
        await workspace.CommitTaskAsync(workspace.Plan.Phases[0].Tasks[0], ["task.txt"]);
        File.WriteAllText(Path.Combine(repo.Root, "task.txt"), "original\n");
        repo.Git(repo.Root, "add", "task.txt");
        repo.Git(repo.Root, "commit", "-m", "original change");
        File.WriteAllText(Path.Combine(workspace.WorktreePath, "task.txt"), "merged change\n");
        await workspace.CommitTaskAsync(workspace.Plan.Phases[0].Tasks[0], ["task.txt"]);
        string original = repo.Git(repo.Root, "rev-parse", "HEAD").Trim();
        var result = await workspace.MergeAsync();
        Assert.False(result.Succeeded);
        Assert.Contains("CONFLICT", result.Output);
        Assert.True(Directory.Exists(workspace.WorktreePath));
        Assert.Equal(original, repo.Git(repo.Root, "rev-parse", "HEAD").Trim());
        Assert.False(File.Exists(Path.Combine(repo.Root, ".git", "MERGE_HEAD")));
        Assert.Equal("", repo.Git(repo.Root, "status", "--porcelain", "--untracked-files=no").Trim());
        Assert.Equal("original\n", File.ReadAllText(Path.Combine(repo.Root, "task.txt")));
    }

}
