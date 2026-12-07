using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using Xunit;

namespace CodeAssistant.WebApp.Tests;

public sealed class ImplementationWorkspaceTaskWorktreeTests
{
    [Fact]
    public async Task GetOrCreateTaskWorktree_CreatesPathAndBranchFromRunHeadAndIsIdempotent()
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        var task = workspace.Plan.Phases[0].Tasks[0];
        string runHead = repo.Git(workspace.WorktreePath, "rev-parse", "HEAD").Trim();

        var first = await workspace.GetOrCreateTaskWorktreeAsync(task);

        string expectedPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(workspace.WorktreePath)!, ".tasks", "Repo", "T1"));
        Assert.Equal(expectedPath, Path.GetFullPath(first.Path));
        Assert.Equal("codeassistant/feature--T1", first.Branch);
        Assert.True(Directory.Exists(first.Path));
        Assert.Equal(runHead, repo.Git(first.Path, "rev-parse", "HEAD").Trim());
        Assert.Equal(runHead, first.BaseCommit);
        Assert.Equal(first.Branch, repo.Git(first.Path, "rev-parse", "--abbrev-ref", "HEAD").Trim());

        File.WriteAllText(Path.Combine(first.Path, "new.txt"), "kept\n");
        var second = await workspace.GetOrCreateTaskWorktreeAsync(task);
        Assert.Equal(first, second);
        Assert.Equal("kept\n", File.ReadAllText(Path.Combine(second.Path, "new.txt")));
        Assert.False(File.Exists(Path.Combine(workspace.WorktreePath, "new.txt")));
    }

    [Fact]
    public async Task IntegrateTask_CreatesSingleCommitWithOnlyTaskFileAndRemovesTaskWorktreeAndBranch()
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        var task = workspace.Plan.Phases[0].Tasks[0];
        int before = int.Parse(repo.Git(workspace.WorktreePath, "rev-list", "--count", "HEAD").Trim());
        var worktree = await workspace.GetOrCreateTaskWorktreeAsync(task);
        File.WriteAllText(Path.Combine(worktree.Path, "task.txt"), "task change\n");
        await workspace.SetStatusAsync("T1", PlanTaskStatus.Done);

        var result = await workspace.IntegrateTaskAsync(task);

        Assert.True(result.Succeeded, result.Output);
        Assert.Equal(before + 1, int.Parse(repo.Git(workspace.WorktreePath, "rev-list", "--count", "HEAD").Trim()));
        Assert.Equal("T1: One", repo.Git(workspace.WorktreePath, "log", "-1", "--format=%s").Trim());
        Assert.StartsWith(result.Commit!, repo.Git(workspace.WorktreePath, "rev-parse", "HEAD").Trim());
        string names = repo.Git(workspace.WorktreePath, "show", "--format=", "--name-only", "HEAD");
        Assert.Equal("task.txt", names.Trim());
        Assert.Equal("task change\n", File.ReadAllText(Path.Combine(workspace.WorktreePath, "task.txt")));
        Assert.False(Directory.Exists(worktree.Path));
        Assert.Equal("", repo.Git(repo.Root, "branch", "--list", worktree.Branch).Trim());
    }

    [Fact]
    public async Task TaskDiffAndIntegration_DoNotExcludeRepositoryPlanPaths()
    {
        using var repo = new ImplementationGitFixture();
        Directory.CreateDirectory(Path.Combine(repo.Root, "Plans"));
        File.WriteAllText(Path.Combine(repo.Root, "Plans", "feature.plan.json"), "repository version\n");
        repo.Git(repo.Root, "add", "Plans/feature.plan.json");
        repo.Git(repo.Root, "commit", "-m", "Add existing repository file");
        var workspace = await repo.OpenAsync();
        var task = workspace.Plan.Phases[0].Tasks[0];
        var tree = await workspace.GetOrCreateTaskWorktreeAsync(task);
        File.WriteAllText(Path.Combine(tree.Path, "Plans", "feature.plan.json"), "task version\n");
        repo.Git(tree.Path, "add", "Plans/feature.plan.json");
        Assert.Contains("Plans/feature.plan.json", await workspace.TaskChangedFilesAsync(task));
        Assert.Contains("+task version", await workspace.TaskDiffAsync(task, null));
        Assert.Contains("+task version", await workspace.TaskDiffAsync(task, ["Plans/feature.plan.json"]));
        var result = await workspace.IntegrateTaskAsync(task);
        Assert.True(result.Succeeded, result.Output);
        Assert.Equal("Plans/feature.plan.json", repo.Git(workspace.WorktreePath, "show", "--format=", "--name-only", "HEAD").Trim());
        Assert.Equal("task version\n", File.ReadAllText(Path.Combine(workspace.WorktreePath, "Plans", "feature.plan.json")));
        Assert.Equal(PlanTaskStatus.Todo, repo.ReadPlan(workspace).Phases[0].Tasks[0].Status);
    }

    [Fact]
    public async Task IntegrateTask_ConflictLeavesMarkersInTaskWorktreeAndSucceedsAfterResolution()
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        var t1 = workspace.Plan.Phases[0].Tasks[0];
        var t2 = workspace.Plan.Phases[0].Tasks[1];
        var wt1 = await workspace.GetOrCreateTaskWorktreeAsync(t1);
        var wt2 = await workspace.GetOrCreateTaskWorktreeAsync(t2);
        File.WriteAllText(Path.Combine(wt1.Path, "task.txt"), "from one\n");
        File.WriteAllText(Path.Combine(wt2.Path, "task.txt"), "from two\n");

        await workspace.SetStatusAsync("T1", PlanTaskStatus.Done);
        Assert.True((await workspace.IntegrateTaskAsync(t1)).Succeeded);
        string head = repo.Git(workspace.WorktreePath, "rev-parse", "HEAD").Trim();

        await workspace.SetStatusAsync("T2", PlanTaskStatus.Done);
        var conflict = await workspace.IntegrateTaskAsync(t2);

        Assert.False(conflict.Succeeded);
        Assert.Contains("task.txt", conflict.ConflictedFiles);
        Assert.Contains("<<<<<<<", File.ReadAllText(Path.Combine(wt2.Path, "task.txt")));
        Assert.True(Directory.Exists(wt2.Path));
        Assert.Equal(head, repo.Git(workspace.WorktreePath, "rev-parse", "HEAD").Trim());
        Assert.Equal("from one\n", File.ReadAllText(Path.Combine(workspace.WorktreePath, "task.txt")));
        Assert.Equal("", repo.Git(workspace.WorktreePath, "status", "--porcelain").Trim());

        File.WriteAllText(Path.Combine(wt2.Path, "task.txt"), "resolved\n");
        repo.Git(wt2.Path, "add", "task.txt");
        var resolved = await workspace.IntegrateTaskAsync(t2);

        Assert.True(resolved.Succeeded, resolved.Output);
        Assert.Equal("T2: Two", repo.Git(workspace.WorktreePath, "log", "-1", "--format=%s").Trim());
        Assert.Equal("resolved\n", File.ReadAllText(Path.Combine(workspace.WorktreePath, "task.txt")));
        Assert.False(Directory.Exists(wt2.Path));
        Assert.Equal("", repo.Git(repo.Root, "branch", "--list", wt2.Branch).Trim());
    }

    [Fact]
    public async Task DiscardTask_RemovesWorktreeAndBranch()
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        var task = workspace.Plan.Phases[0].Tasks[0];
        var worktree = await workspace.GetOrCreateTaskWorktreeAsync(task);
        File.WriteAllText(Path.Combine(worktree.Path, "task.txt"), "discarded\n");

        await workspace.DiscardTaskAsync(task);

        Assert.False(Directory.Exists(worktree.Path));
        Assert.Equal("", repo.Git(repo.Root, "branch", "--list", worktree.Branch).Trim());
        Assert.Equal("initial\n", File.ReadAllText(Path.Combine(workspace.WorktreePath, "task.txt")));
    }

    [Fact]
    public async Task Open_ResumeKeepsTodoTaskWorktreeAndRemovesDoneTaskLeftovers()
    {
        using var repo = new ImplementationGitFixture();
        var first = await repo.OpenAsync();
        var t1 = first.Plan.Phases[0].Tasks[0];
        var t2 = first.Plan.Phases[0].Tasks[1];
        var wt1 = await first.GetOrCreateTaskWorktreeAsync(t1);
        var wt2 = await first.GetOrCreateTaskWorktreeAsync(t2);
        File.WriteAllText(Path.Combine(wt1.Path, "wip.txt"), "uncommitted\n");
        await first.SetStatusAsync("T2", PlanTaskStatus.Done);

        var resumed = await repo.OpenAsync();

        Assert.True(resumed.IsResumed);
        var reused = await resumed.GetOrCreateTaskWorktreeAsync(resumed.Plan.Phases[0].Tasks[0]);
        Assert.Equal(wt1, reused);
        Assert.Equal("uncommitted\n", File.ReadAllText(Path.Combine(reused.Path, "wip.txt")));
        Assert.False(Directory.Exists(wt2.Path));
        Assert.Equal("", repo.Git(repo.Root, "branch", "--list", wt2.Branch).Trim());
        Assert.NotEqual("", repo.Git(repo.Root, "branch", "--list", wt1.Branch).Trim());
    }

}
