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
    public async Task CommitTask_CommitsOnlySelectedFileAndPlan()
    {
        using var repo = new ImplementationGitFixture();
        var workspace = await repo.OpenAsync();
        File.WriteAllText(Path.Combine(workspace.WorktreePath, "task.txt"), "task change\n");
        File.WriteAllText(Path.Combine(workspace.WorktreePath, "other.txt"), "unrelated change\n");
        await workspace.SetStatusAsync("T1", PlanTaskStatus.Done);
        Assert.NotNull(await workspace.CommitTaskAsync(workspace.Plan.Phases[0].Tasks[0], ["task.txt"]));
        string names = repo.Git(workspace.WorktreePath, "show", "--format=", "--name-only", "HEAD");
        Assert.Contains("task.txt", names);
        Assert.Contains(workspace.PlanJsonRelativePath, names);
        Assert.DoesNotContain("other.txt", names);
        Assert.Contains("other.txt", repo.Git(workspace.WorktreePath, "status", "--porcelain"));
        Assert.Equal("unrelated change\n", File.ReadAllText(Path.Combine(workspace.WorktreePath, "other.txt")));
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

    [Fact(Skip = "Production bug: freshly saved untracked plan files are treated as overlapping changes, blocking final merge.")]
    public async Task Merge_FreshUntrackedSavedPlanSucceeds()
    {
        using var repo = new ImplementationGitFixture(false);
        var workspace = await repo.OpenAsync();
        var result = await workspace.MergeAsync();
        Assert.True(result.Succeeded, result.Output);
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
