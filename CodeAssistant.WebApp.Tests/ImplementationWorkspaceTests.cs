using System.Diagnostics;
using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using Xunit;

namespace CodeAssistant.WebApp.Tests;

[Collection("Isolated git environment")]
public sealed class ImplementationWorkspaceTests
{
    [Fact]
    public async Task Open_CreatesBranchWorktreeAndCommitsPlan()
    {
        using var repo = new ImplementationGitFixture();
        File.AppendAllText(repo.Request.PlanMarkdownPath, "updated plan\n");
        var savedPlan = FeaturePlanJson.Deserialize(File.ReadAllText(Path.ChangeExtension(repo.Request.PlanMarkdownPath, ".json")));
        savedPlan.Summary = "Updated saved plan";
        File.WriteAllText(Path.ChangeExtension(repo.Request.PlanMarkdownPath, ".json"), FeaturePlanJson.Serialize(savedPlan));
        var workspace = await repo.OpenAsync();
        Assert.False(workspace.IsResumed);
        Assert.Equal(Path.Combine(repo.Options.WorktreesRoot, repo.Request.PlanId, "Repo"), workspace.WorktreePath);
        Assert.True(Directory.Exists(workspace.WorktreePath));
        Assert.Equal("codeassistant/feature", repo.Git(workspace.WorktreePath, "branch", "--show-current").Trim());
        Assert.Contains("Plans/feature.plan.json", repo.Git(workspace.WorktreePath, "show", "--format=", "--name-only", "HEAD"));
        Assert.Contains("Plans/feature.plan.md", repo.Git(workspace.WorktreePath, "show", "--format=", "--name-only", "HEAD"));
        Assert.Equal(File.ReadAllText(repo.Request.PlanMarkdownPath), File.ReadAllText(Path.Combine(workspace.WorktreePath, "Plans/feature.plan.md")));
    }

    [Fact]
    public async Task Open_AgainResumesAndResetsOnlyInProgress()
    {
        using var repo = new ImplementationGitFixture();
        var first = await repo.OpenAsync();
        await first.SetStatusAsync("T1", PlanTaskStatus.Done);
        await first.SetStatusAsync("T2", PlanTaskStatus.InProgress);
        var branches = repo.Git(repo.Root, "branch", "--list");
        var worktrees = repo.Git(repo.Root, "worktree", "list", "--porcelain");
        var resumed = await repo.OpenAsync();
        Assert.True(resumed.IsResumed);
        Assert.Equal(first.WorktreePath, resumed.WorktreePath);
        Assert.Equal(branches, repo.Git(repo.Root, "branch", "--list"));
        Assert.Equal(worktrees, repo.Git(repo.Root, "worktree", "list", "--porcelain"));
        Assert.Equal(PlanTaskStatus.Done, resumed.Plan.Phases[0].Tasks[0].Status);
        Assert.Equal(PlanTaskStatus.Todo, resumed.Plan.Phases[0].Tasks[1].Status);
        Assert.Equal(PlanTaskStatus.Todo, repo.ReadPlan(resumed).Phases[0].Tasks[1].Status);
    }

    [Fact]
    public Task Open_RejectsLinkedPlansDirectory() => RejectLinkedPlansAsync(true);

    [FileLinkFact]
    public Task Open_RejectsLinkedJsonFile() => RejectLinkedPlansAsync(false);

    private static async Task RejectLinkedPlansAsync(bool directoryLink)
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        string plans = Path.Combine(workspace.WorktreePath, "Plans");
        string outside = Path.Combine(Path.GetDirectoryName(repo.Root)!, "outside");
        Directory.CreateDirectory(outside);
        var plan = repo.ReadPlan(workspace);
        plan.Phases[0].Tasks[0].Status = PlanTaskStatus.InProgress;
        string sentinel = Path.Combine(outside, "feature.plan.json");
        string original = FeaturePlanJson.Serialize(plan);
        File.WriteAllText(sentinel, original);
        File.WriteAllText(Path.Combine(outside, "feature.plan.md"), "sentinel");
        string link = directoryLink ? plans : Path.Combine(plans, "feature.plan.json");
        if (directoryLink) Directory.Delete(plans, true); else File.Delete(link);
        try
        {
            try
            {
                if (directoryLink) CreateDirectoryLink(link, outside);
                else File.CreateSymbolicLink(link, sentinel);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            { throw new InvalidOperationException("Link creation failed after capability check.", ex); }
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => repo.OpenAsync());
            Assert.Contains("link", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(original, File.ReadAllText(sentinel));
        }
        finally
        {
            if (directoryLink && Directory.Exists(link)) Directory.Delete(link);
            else if (!directoryLink && File.Exists(link)) File.Delete(link);
        }
    }

    [FileLinkFact]
    public Task Open_RejectsCheckedOutPlansLinkBeforeCopy() => RejectCheckedOutLinkAsync(true);

    [FileLinkFact]
    public Task Open_RejectsCheckedOutPlanFileLinkBeforeCopy() => RejectCheckedOutLinkAsync(false);

    private static async Task RejectCheckedOutLinkAsync(bool directoryLink)
    {
        using var repo = new ImplementationGitFixture();
        string outside = Path.Combine(Path.GetDirectoryName(repo.Root)!, "outside");
        Directory.CreateDirectory(outside);
        string sentinel = Path.Combine(outside, "feature.plan.json");
        File.WriteAllText(sentinel, "external sentinel");
        File.WriteAllText(Path.Combine(outside, "feature.plan.md"), "external markdown");
        string linkPath = directoryLink ? "Plans" : "Plans/feature.plan.json";
        repo.Git(repo.Root, "config", "core.symlinks", "true");
        if (directoryLink) repo.Git(repo.Root, "rm", "--cached", "-r", "--", "Plans");
        else repo.Git(repo.Root, "rm", "--cached", "--", linkPath);
        string blobFile = Path.Combine(Path.GetDirectoryName(repo.Root)!, "link-target");
        File.WriteAllText(blobFile, directoryLink ? outside : sentinel);
        string blob = repo.Git(repo.Root, "hash-object", "-w", "--", blobFile).Trim();
        repo.Git(repo.Root, "update-index", "--add", "--cacheinfo", $"120000,{blob},{linkPath}");
        repo.Git(repo.Root, "commit", "-m", "Add link to checkout");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => repo.OpenAsync());
        Assert.Contains("link", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("external sentinel", File.ReadAllText(sentinel));
        Assert.Equal("external markdown", File.ReadAllText(Path.Combine(outside, "feature.plan.md")));
    }

    [Fact]
    public async Task Open_RejectsWorktreeParentLinkBeforeCreation()
    {
        using var repo = new ImplementationGitFixture();
        string outside = Path.Combine(Path.GetDirectoryName(repo.Root)!, "outside");
        Directory.CreateDirectory(outside);
        string sentinel = Path.Combine(outside, "sentinel.txt");
        File.WriteAllText(sentinel, "do not change");
        Directory.CreateDirectory(repo.Options.WorktreesRoot);
        string parent = Path.Combine(repo.Options.WorktreesRoot, repo.Request.PlanId);
        try
        {
            CreateDirectoryLink(parent, outside);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => repo.OpenAsync());
            Assert.Contains("link", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("do not change", File.ReadAllText(sentinel));
            Assert.False(Directory.Exists(Path.Combine(outside, repo.Request.RepositoryName)));
        }
        finally { if (Directory.Exists(parent)) Directory.Delete(parent); }
    }

    private static void CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        var info = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.Arguments = $"/c mklink /J \"{link}\" \"{target}\"";
        using var process = Process.Start(info)!;
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException("Creating directory junction failed: " + output);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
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
    public async Task Open_ResumeAppendsRunCostsAndKeepsEarlierRuns()
    {
        using var repo = new ImplementationGitFixture();
        var first = await repo.OpenAsync();
        var firstRun = new ImplementationRunCost
        {
            StartedAt = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero), FinishedAt = new DateTimeOffset(2026, 1, 1, 11, 0, 0, TimeSpan.Zero),
            Outcome = ImplementationRunOutcome.Stopped, Total = 0.12m,
            Sessions = [new AgentSessionCost { AgentId = "orchestrator", Role = AgentRole.Orchestrator, Model = "m", ReasoningEffort = "high", Cost = 0.12m }],
        };
        first.AttachRunCosts(() => firstRun);
        await first.SaveCostsAsync();
        string savedFirstRun = FeaturePlanJson.Serialize(new FeaturePlan { Costs = repo.ReadPlan(first).Costs });

        var resumed = await repo.OpenAsync();
        Assert.True(resumed.IsResumed);
        resumed.AttachRunCosts(() => new ImplementationRunCost { StartedAt = new DateTimeOffset(2026, 1, 2, 10, 0, 0, TimeSpan.Zero), Total = 0.05m });
        await resumed.SaveCostsAsync();

        var runs = repo.ReadPlan(resumed).Costs!.Implementation;
        Assert.Equal(2, runs.Count);
        Assert.Equal(savedFirstRun, FeaturePlanJson.Serialize(new FeaturePlan { Costs = new PlanCostReport { Implementation = [runs[0]] } }));
        Assert.Equal(ImplementationRunOutcome.InProgress, runs[1].Outcome);
        Assert.Equal(0.05m, runs[1].Total);
    }

    [Fact]
    public async Task BranchDiff_IncludesAllBranchCommitsAndHonorsPathFilter()
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        File.WriteAllText(Path.Combine(workspace.WorktreePath, "task.txt"), "first change\n");
        await workspace.CommitTaskAsync(workspace.Plan.Phases[0].Tasks[0], ["task.txt"]);
        File.WriteAllText(Path.Combine(workspace.WorktreePath, "other.txt"), "second change\n");
        await workspace.CommitTaskAsync(workspace.Plan.Phases[0].Tasks[1], ["other.txt"]);

        string all = await workspace.BranchDiffAsync(null);
        Assert.Contains("+first change", all);
        Assert.Contains("+second change", all);

        string filtered = await workspace.BranchDiffAsync(["other.txt"]);
        Assert.Contains("+second change", filtered);
        Assert.DoesNotContain("first change", filtered);
        Assert.Equal("", await workspace.BranchDiffAsync([]));
    }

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

    [Theory]
    [InlineData(false)]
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
    public async Task IntegrateTask_CreatesSingleCommitWithFileAndPlanAndRemovesTaskWorktreeAndBranch()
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
        Assert.Contains("task.txt", names);
        Assert.Contains(workspace.PlanJsonRelativePath, names);
        Assert.Equal("task change\n", File.ReadAllText(Path.Combine(workspace.WorktreePath, "task.txt")));
        Assert.False(Directory.Exists(worktree.Path));
        Assert.Equal("", repo.Git(repo.Root, "branch", "--list", worktree.Branch).Trim());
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
        foreach (string line in repo.Git(workspace.WorktreePath, "status", "--porcelain").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            Assert.EndsWith(workspace.PlanJsonRelativePath, line.Trim());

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

internal sealed class FileLinkFactAttribute : FactAttribute
{
    public FileLinkFactAttribute()
    {
        string directory = Path.Combine(Path.GetTempPath(), "link-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string target = Path.Combine(directory, "target");
            File.WriteAllText(target, "probe");
            File.CreateSymbolicLink(Path.Combine(directory, "link"), target);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        { Skip = "OS refused file symbolic link creation: " + ex.Message; }
        finally { Directory.Delete(directory, true); }
    }
}

[CollectionDefinition("Isolated git environment", DisableParallelization = true)]
public sealed class IsolatedGitEnvironmentCollection;

internal sealed class ImplementationGitFixture : IDisposable
{
    private readonly string _parent = Path.Combine(Path.GetTempPath(), "ImplementationTests-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _environment = new();
    public string Root { get; }
    public ImplementationOptions Options { get; }
    public ImplementationRequest Request { get; }

    public ImplementationGitFixture(params PlanTask[] tasks) : this(true, tasks) { }

    public ImplementationGitFixture(bool commitPlan, params PlanTask[] tasks)
    {
        SetEnvironment("GIT_CONFIG_NOSYSTEM", "1");
        SetEnvironment("GIT_CONFIG_GLOBAL", Path.Combine(_parent, "no-global-config"));
        SetEnvironment("GIT_TERMINAL_PROMPT", "0");
        SetEnvironment("LC_ALL", "C");
        Root = Path.Combine(_parent, "Repo");
        try
        {
            Directory.CreateDirectory(Root);
            string empty = Path.Combine(_parent, "empty");
            Directory.CreateDirectory(empty);
            Git(Root, "init", "-b", "main", "--template=" + empty);
            Git(Root, "config", "--local", "user.name", "Test User");
            Git(Root, "config", "--local", "user.email", "test@example.com");
            Git(Root, "config", "--local", "commit.gpgsign", "false");
            Git(Root, "config", "--local", "core.hooksPath", empty);
            Git(Root, "config", "--local", "core.excludesFile", Path.Combine(empty, "ignore"));
            Git(Root, "config", "--local", "core.attributesFile", Path.Combine(empty, "attributes"));
            Git(Root, "config", "--local", "core.autocrlf", "false");
            Git(Root, "config", "--local", "rerere.enabled", "false");
            File.WriteAllText(Path.Combine(Root, "task.txt"), "initial\n");
            File.WriteAllText(Path.Combine(Root, "other.txt"), "initial\n");
            Git(Root, "add", ".");
            Git(Root, "commit", "-m", "initial");
            Directory.CreateDirectory(Path.Combine(Root, "Plans"));
            var plan = new FeaturePlan { Title = "Test plan", RepositoryRoot = Root, Phases = [new PlanPhase { Tasks = tasks.Length > 0 ? [.. tasks] : [new() { Id = "T1", Title = "One" }, new() { Id = "T2", Title = "Two" }] }] };
            File.WriteAllText(Path.Combine(Root, "Plans", "feature.plan.md"), "# Test plan\n");
            File.WriteAllText(Path.Combine(Root, "Plans", "feature.plan.json"), FeaturePlanJson.Serialize(plan));
            if (commitPlan)
            {
                Git(Root, "add", "Plans");
                Git(Root, "commit", "-m", "save plan");
            }
            Request = new ImplementationRequest { RepositoryRoot = Root, PlanMarkdownPath = Path.Combine(Root, "Plans", "feature.plan.md") };
            Options = new ImplementationOptions { WorktreesRoot = Path.Combine(_parent, "worktrees") };
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public Task<ImplementationWorkspace> OpenAsync() => ImplementationWorkspace.OpenAsync(Request, Options, new GitClient(), CancellationToken.None);
    public FeaturePlan ReadPlan(ImplementationWorkspace workspace) => FeaturePlanJson.Deserialize(File.ReadAllText(Path.Combine(workspace.WorktreePath, workspace.PlanJsonRelativePath)));

    public string Git(string directory, params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(_parent, "no-global-config");
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Unable to start git.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30000)) { process.Kill(entireProcessTree: true); throw new TimeoutException("git timed out: " + string.Join(" ", args)); }
        string output = stdout.GetAwaiter().GetResult(), error = stderr.GetAwaiter().GetResult();
        if (process.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {output}{error}");
        return output;
    }

    private void SetEnvironment(string name, string value)
    {
        _environment.Add(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    public void Dispose()
    {
        foreach (var pair in _environment) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        if (!Directory.Exists(_parent)) return;
        foreach (string file in Directory.EnumerateFiles(_parent, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_parent, recursive: true);
    }
}
