using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using Xunit;

namespace CodeAssistant.WebApp.Tests;

public sealed class ImplementationWorkspaceMergeGuardTests
{
    [Theory]
    // Both edit kinds and the staged state are caught by the same working-tree check; the staged-only path is covered by Merge_IndexOnlySubstantiveEditIsNotOverwritten.
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Merge_SubstantiveJsonEditBlocksAndPreservesWorkingTreeAndIndex(bool staged, bool criterion)
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        await workspace.SetStatusAsync("T1", PlanTaskStatus.Done);
        await workspace.CommitPlanAsync("Save completed task");
        string path = Path.ChangeExtension(repo.Request.PlanMarkdownPath, ".json");
        var plan = FeaturePlanJson.Deserialize(File.ReadAllText(path));
        if (criterion) plan.AcceptanceCriteria.Add(new AcceptanceCriterion { Id = "AC-1", Description = "User criterion" });
        else plan.Phases[0].Tasks[0].DependsOn.Add("T2");
        File.WriteAllText(path, FeaturePlanJson.Serialize(plan));
        if (staged) repo.Git(repo.Root, "add", "--", "Plans/feature.plan.json");
        byte[] before = File.ReadAllBytes(path);
        string index = repo.Git(repo.Root, "ls-files", "--stage", "--", "Plans/feature.plan.json");
        var result = await workspace.MergeAsync();
        Assert.False(result.Succeeded);
        Assert.Contains("feature.plan.json", result.Output);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(index, repo.Git(repo.Root, "ls-files", "--stage", "--", "Plans/feature.plan.json"));
        Assert.True(Directory.Exists(workspace.WorktreePath));
    }


    [Fact]
    public async Task Merge_UnstagedEditCapturedBeforeRunSucceeds()
    {
        using var repo = new ImplementationGitFixture();
        string path = Path.ChangeExtension(repo.Request.PlanMarkdownPath, ".json");
        var plan = FeaturePlanJson.Deserialize(File.ReadAllText(path));
        plan.Phases[0].Tasks[0].Description = "Edit made before the run";
        File.WriteAllText(path, FeaturePlanJson.Serialize(plan));
        var workspace = await repo.OpenAsync();
        await workspace.SetStatusAsync("T1", PlanTaskStatus.Done);
        await workspace.CommitPlanAsync("Save completed task");
        var result = await workspace.MergeAsync();
        Assert.True(result.Succeeded, result.Output);
        var merged = FeaturePlanJson.Deserialize(File.ReadAllText(path));
        Assert.Equal("Edit made before the run", merged.Phases[0].Tasks[0].Description);
        Assert.Equal(PlanTaskStatus.Done, merged.Phases[0].Tasks[0].Status);
        Assert.Equal(FeaturePlanJson.Serialize(merged), repo.Git(repo.Root, "show", "HEAD:Plans/feature.plan.json"));
        Assert.False(Directory.Exists(workspace.WorktreePath));
    }


    [Fact]
    public async Task Merge_IndexOnlySubstantiveEditIsNotOverwritten()
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        string path = Path.ChangeExtension(repo.Request.PlanMarkdownPath, ".json");
        string original = File.ReadAllText(path);
        var plan = FeaturePlanJson.Deserialize(original);
        plan.Phases[0].Tasks[0].Description = "Staged user edit";
        File.WriteAllText(path, FeaturePlanJson.Serialize(plan));
        repo.Git(repo.Root, "add", "--", "Plans/feature.plan.json");
        string index = repo.Git(repo.Root, "ls-files", "--stage", "--", "Plans/feature.plan.json");
        File.WriteAllText(path, original);
        var result = await workspace.MergeAsync();
        Assert.False(result.Succeeded);
        Assert.Contains("feature.plan.json", result.Output);
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Equal(index, repo.Git(repo.Root, "ls-files", "--stage", "--", "Plans/feature.plan.json"));
        Assert.True(Directory.Exists(workspace.WorktreePath));
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Merge_StatusOnlyOriginalJsonEditIsAllowed(bool staged)
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        string path = Path.ChangeExtension(repo.Request.PlanMarkdownPath, ".json");
        var plan = FeaturePlanJson.Deserialize(File.ReadAllText(path));
        plan.Phases[0].Tasks[0].Status = PlanTaskStatus.InProgress;
        File.WriteAllText(path, FeaturePlanJson.Serialize(plan));
        if (staged) repo.Git(repo.Root, "add", "--", "Plans/feature.plan.json");
        await workspace.SetStatusAsync("T1", PlanTaskStatus.Done);
        await workspace.CommitPlanAsync("Save completed task");
        var result = await workspace.MergeAsync();
        Assert.True(result.Succeeded, result.Output);
        Assert.Equal(PlanTaskStatus.Done, FeaturePlanJson.Deserialize(File.ReadAllText(path)).Phases[0].Tasks[0].Status);
    }


    [Fact]
    public async Task Merge_CostOnlyOriginalJsonEditIsAllowed()
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        string path = Path.ChangeExtension(repo.Request.PlanMarkdownPath, ".json");
        var plan = FeaturePlanJson.Deserialize(File.ReadAllText(path));
        plan.Costs = new PlanCostReport { Planning = new PlanningCost { Total = 1.5m, Phases = [new PlanningPhaseCost { Phase = PlanningPhase.Design, Cost = 1.5m }] } };
        File.WriteAllText(path, FeaturePlanJson.Serialize(plan));
        await workspace.SetStatusAsync("T1", PlanTaskStatus.Done);
        await workspace.CommitPlanAsync("Save completed task");
        var result = await workspace.MergeAsync();
        Assert.True(result.Succeeded, result.Output);
        Assert.False(Directory.Exists(workspace.WorktreePath));
    }


    [Fact]
    public async Task Merge_StagedMarkdownEditBlocksEvenIfWorkingFileMatches()
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        string original = File.ReadAllText(repo.Request.PlanMarkdownPath);
        File.AppendAllText(repo.Request.PlanMarkdownPath, "Staged edit\n");
        repo.Git(repo.Root, "add", "Plans/feature.plan.md");
        File.WriteAllText(repo.Request.PlanMarkdownPath, original);
        string beforeIndex = repo.Git(repo.Root, "ls-files", "--stage", "--", "Plans/feature.plan.md");
        var result = await workspace.MergeAsync();
        Assert.False(result.Succeeded);
        Assert.Contains("markdown", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(beforeIndex, repo.Git(repo.Root, "ls-files", "--stage", "--", "Plans/feature.plan.md"));
        Assert.Equal(original, File.ReadAllText(repo.Request.PlanMarkdownPath));
        Assert.True(Directory.Exists(workspace.WorktreePath));
    }


    [Fact]
    public async Task Merge_StagedMarkdownDeletionBlocksAndPreservesIndex()
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        await workspace.SetStatusAsync("T1", PlanTaskStatus.Done);
        await workspace.CommitPlanAsync("Save completed task");
        repo.Git(repo.Root, "rm", "--cached", "--", "Plans/feature.plan.md");
        string beforeStatus = repo.Git(repo.Root, "status", "--porcelain", "--", "Plans/feature.plan.md");
        byte[] before = File.ReadAllBytes(repo.Request.PlanMarkdownPath);
        var result = await workspace.MergeAsync();
        Assert.False(result.Succeeded);
        Assert.Contains("markdown", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(beforeStatus, repo.Git(repo.Root, "status", "--porcelain", "--", "Plans/feature.plan.md"));
        Assert.Equal(before, File.ReadAllBytes(repo.Request.PlanMarkdownPath));
        Assert.True(Directory.Exists(workspace.WorktreePath));
    }

    [Fact]
    public async Task Merge_StagedMarkdownModeChangeBlocksAndPreservesIndex()
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        await workspace.SetStatusAsync("T1", PlanTaskStatus.Done);
        await workspace.CommitPlanAsync("Save completed task");
        repo.Git(repo.Root, "update-index", "--chmod=+x", "--", "Plans/feature.plan.md");
        string beforeIndex = repo.Git(repo.Root, "ls-files", "--stage", "--", "Plans/feature.plan.md");
        var result = await workspace.MergeAsync();
        Assert.False(result.Succeeded);
        Assert.Contains("markdown", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(beforeIndex, repo.Git(repo.Root, "ls-files", "--stage", "--", "Plans/feature.plan.md"));
        Assert.True(Directory.Exists(workspace.WorktreePath));
    }

    [Theory]
    // Tracked and untracked plans take the same hash-object path.
    [InlineData(true)]
    public async Task Merge_EditedOriginalMarkdownBlocksAndIsPreserved(bool commitPlan)
    {
        using var repo = new ImplementationGitFixture(commitPlan);
        var workspace = await repo.OpenAsync();
        File.AppendAllText(repo.Request.PlanMarkdownPath, "User edit\n");
        byte[] markdown = File.ReadAllBytes(repo.Request.PlanMarkdownPath);
        byte[] json = File.ReadAllBytes(Path.ChangeExtension(repo.Request.PlanMarkdownPath, ".json"));
        string beforeHead = repo.Git(repo.Root, "rev-parse", "HEAD");

        var result = await workspace.MergeAsync();

        Assert.False(result.Succeeded);
        Assert.Contains("markdown", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(markdown, File.ReadAllBytes(repo.Request.PlanMarkdownPath));
        Assert.Equal(json, File.ReadAllBytes(Path.ChangeExtension(repo.Request.PlanMarkdownPath, ".json")));
        Assert.Equal(beforeHead, repo.Git(repo.Root, "rev-parse", "HEAD"));
        Assert.True(Directory.Exists(workspace.WorktreePath));
        Assert.False(File.Exists(Path.Combine(repo.Root, ".git", "MERGE_HEAD")));
    }
}
