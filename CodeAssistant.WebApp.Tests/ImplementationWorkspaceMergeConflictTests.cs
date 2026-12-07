using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using Xunit;

namespace CodeAssistant.WebApp.Tests;

public sealed class ImplementationWorkspaceMergeConflictTests
{
    [Fact]
    public async Task Merge_UnrelatedOverlapStillBlocksWithoutTouchingPlan()
    {
        using var repo = new ImplementationGitFixture();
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
