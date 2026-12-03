using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using CodeAssistant.Lib.Planning;
using CodeAssistant.Lib.Prompts;
using CodeAssistant.Lib.Tools;
using LLMLib;
using LLMLib.DTO;
using Microsoft.Extensions.AI;
using Xunit;
using static CodeAssistant.WebApp.Tests.ImplementationRunnerTestSupport;

namespace CodeAssistant.WebApp.Tests;

public sealed class ImplementationRunnerTests
{
    [Fact]
    public async Task Run_RejectsThenApprovesAndMergesOnlyReviewedTask()
    {
        using var repo = CreateRepo();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var events = new List<string>();
        var interaction = new RecordingInteraction(events);
        await using var llm = new ScriptedLLMService(events, nonCompleting: false);
        string initialHead = repo.Git(repo.Root, "rev-parse", "HEAD").Trim();
        var runner = CreateRunner(repo, llm);

        ImplementationResult result = await runner.RunAsync(repo.Request, interaction, timeout.Token);

        Assert.Equal(RunState.Completed, result.Outcome);
        Assert.Equal(1, interaction.FinalReviews);
        string[] statuses = events.Where(e => e.StartsWith("status:")).ToArray();
        Assert.Equal(new[] { "status:Todo", "status:InProgress", "status:Done" }, statuses);
        Assert.True(events.IndexOf("review:reject") < events.IndexOf("review:approve"));
        Assert.True(events.IndexOf("review:approve") < events.IndexOf("status:Done"));
        Assert.Equal(2, llm.ImplementerPrompts.Count);
        Assert.Contains(Finding, llm.ImplementerPrompts[1]);
        Assert.Equal(5, llm.Sessions.Count);
        Assert.Collection(llm.Sessions,
            s => AssertModel(s, "orchestrator", "claude-opus-5.5", "high"),
            s => AssertModel(s, "implementer", "claude-opus-5.5", "medium"),
            s => AssertModel(s, "reviewer", "claude-opus-5.5", "medium"),
            s => AssertModel(s, "implementer", "claude-opus-5.5", "medium"),
            s => AssertModel(s, "reviewer", "claude-opus-5.5", "medium"));
        Assert.DoesNotContain("costs", Assert.Single(llm.OrchestratorPrompts));
        string[] parents = repo.Git(repo.Root, "rev-list", "--parents", "-n", "1", "HEAD").Trim().Split(" ");
        Assert.Equal(3, parents.Length);
        Assert.Equal(initialHead, parents[1]);
        Assert.Equal(Content, repo.Git(repo.Root, "show", "HEAD:src.txt"));
        FeaturePlan plan = FeaturePlanJson.Deserialize(repo.Git(repo.Root, "show", "HEAD:Plans/feature.plan.json"));
        Assert.Equal(PlanTaskStatus.Done, Assert.Single(Assert.Single(plan.Phases).Tasks).Status);
        ImplementationRunCost run = Assert.Single(plan.Costs!.Implementation);
        Assert.Equal(ImplementationRunOutcome.Completed, run.Outcome);
        Assert.NotNull(run.FinishedAt);
        Assert.Equal(0.175m, run.Total);
        Assert.Equal(run.Sessions.Sum(s => s.Cost), run.Total);
        Assert.Collection(run.Sessions,
            s => AssertSessionCost(s, "orchestrator", AgentRole.Orchestrator, [], "high", 0.10m),
            s => AssertSessionCost(s, "impl-1", AgentRole.Implementer, ["T1.1"], "medium", 0.02m),
            s => AssertSessionCost(s, "review-2", AgentRole.Reviewer, ["T1.1"], "medium", 0.01m),
            s => AssertSessionCost(s, "impl-3", AgentRole.Implementer, ["T1.1"], "medium", 0.03m),
            s => AssertSessionCost(s, "review-4", AgentRole.Reviewer, ["T1.1"], "medium", 0.015m));
        Assert.Equal(new[] { "orchestrator-1", "implementer-1", "reviewer-1", "implementer-2", "reviewer-2" }, run.Sessions.Select(s => s.SessionId));
        Assert.False(Directory.Exists(result.WorktreePath));
        Assert.Equal("", repo.Git(repo.Root, "status", "--porcelain").Trim());
    }

    [Fact]
    public async Task Run_ImplementerWorksInTaskWorktreeAndMergeCleansUp()
    {
        using var repo = CreateRepo();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var events = new List<string>();
        var interaction = new RecordingInteraction(events);
        string runWorktree = Path.Combine(repo.Options.WorktreesRoot, repo.Request.PlanId, repo.Request.RepositoryName);
        string taskWorktree = Path.Combine(repo.Options.WorktreesRoot, repo.Request.PlanId, ".tasks", repo.Request.RepositoryName, "T1.1");
        var checkedWrites = new List<int>();
        await using var llm = new ScriptedLLMService(events, nonCompleting: false)
        {
            AfterImplementerWrite = number =>
            {
                Assert.Equal(Content, File.ReadAllText(Path.Combine(taskWorktree, "src.txt")));
                Assert.False(File.Exists(Path.Combine(runWorktree, "src.txt")));
                Assert.DoesNotContain("src.txt", repo.Git(runWorktree, "status", "--porcelain"));
                checkedWrites.Add(number);
            },
        };

        ImplementationResult result = await CreateRunner(repo, llm).RunAsync(repo.Request, interaction, timeout.Token);

        Assert.Equal(RunState.Completed, result.Outcome);
        Assert.Equal(new[] { 1, 2 }, checkedWrites);
        Assert.Null(Assert.Single(interaction.Agents, a => a.Role == AgentRole.Orchestrator).WorktreePath);
        AgentInfo[] taskAgents = interaction.Agents.Where(a => a.Role is AgentRole.Implementer or AgentRole.Reviewer).ToArray();
        Assert.Equal(4, taskAgents.Length);
        Assert.All(taskAgents, a => Assert.Equal(taskWorktree, a.WorktreePath));
        Assert.Equal(Content, repo.Git(repo.Root, "show", "HEAD:src.txt"));
        Assert.False(Directory.Exists(taskWorktree));
        Assert.Equal("", repo.Git(repo.Root, "branch", "--list", repo.Options.BranchPrefix + repo.Request.PlanId + "--*").Trim());
    }

    [Fact]
    public async Task Run_ReviewsAndKeepsUncommittedWorkAfterMerge()
    {
        using var repo = CreateRepo();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var events = new List<string>();
        string worktree = Path.Combine(repo.Options.WorktreesRoot, repo.Request.PlanId, repo.Request.RepositoryName);
        var interaction = new RecordingInteraction(events, () =>
        {
            File.WriteAllText(Path.Combine(worktree, "task.txt"), "uncommitted tracked edit");
            File.WriteAllText(Path.Combine(worktree, "user-notes.txt"), "uncommitted user file");
        });
        await using var llm = new ScriptedLLMService(events, nonCompleting: false);
        ImplementationResult result = await CreateRunner(repo, llm).RunAsync(repo.Request, interaction, timeout.Token);
        Assert.Equal(RunState.Completed, result.Outcome);
        Assert.Contains("Uncommitted changes in the worktree (not included in the merge):", interaction.LastReview!.DiffStat);
        Assert.Contains("task.txt", interaction.LastReview.DiffStat);
        Assert.Contains("user-notes.txt", interaction.LastReview.DiffStat);
        Assert.Contains(worktree, result.Message);
        Assert.Contains("uncommitted", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("uncommitted tracked edit", File.ReadAllText(Path.Combine(worktree, "task.txt")));
        Assert.Equal("uncommitted user file", File.ReadAllText(Path.Combine(worktree, "user-notes.txt")));
        Assert.NotEmpty(repo.Git(repo.Root, "branch", "--list", result.Branch).Trim());
        Assert.Equal(Content, repo.Git(repo.Root, "show", "HEAD:src.txt"));
    }
}
