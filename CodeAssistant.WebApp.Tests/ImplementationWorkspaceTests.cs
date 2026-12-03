using System.Diagnostics;
using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using Xunit;

namespace CodeAssistant.WebApp.Tests;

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
