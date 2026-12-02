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

namespace CodeAssistant.WebApp.Tests;

[Collection("Isolated git environment")]
public sealed class ImplementationRunnerTests
{
    private const string Finding = "Add the missing coverage";
    private const string Content = "implemented and reviewed\n";
    private const string ReportBody = "## Verdict and summary\nacceptable: the plan is implemented.";

    [Fact]
    public Task Run_RejectsThenApprovesAndMergesOnlyReviewedTask() => RunReviewedTask(assertExactEvents: false);

    [Fact]
    public Task Run_EmitsExactlyOneEventPerStatusTransition() => RunReviewedTask(assertExactEvents: true);

    private static async Task RunReviewedTask(bool assertExactEvents)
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
        if (assertExactEvents)
            Assert.Equal(new[] { "status:Todo", "status:InProgress", "status:Done" }, statuses);
        else
            Assert.Equal(new[] { "status:Todo", "status:InProgress", "status:Done" }, statuses.Where((status, index) => index == 0 || status != statuses[index - 1]).ToArray());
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

    [Fact]
    public async Task Run_ReportsNonCompletingImplementerAfterReminders()
    {
        using var repo = CreateRepo();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var events = new List<string>();
        var interaction = new RecordingInteraction(events);
        await using var llm = new ScriptedLLMService(events, nonCompleting: true);
        var runner = CreateRunner(repo, llm);

        ImplementationResult result = await runner.RunAsync(repo.Request, interaction, timeout.Token);

        Assert.Equal(RunState.Stopped, result.Outcome);
        Assert.Equal(0, interaction.FinalReviews);
        Assert.Equal(new[] { "status:Todo", "status:InProgress" }, events.Where(e => e.StartsWith("status:")).ToArray());
        Assert.Equal(3, llm.ImplementerPrompts.Count);
        string reminder = new PromptLibrary(Path.Combine(repo.Root, "missing-prompts")).Render(PromptNames.ImplementationImplementerReminder);
        Assert.All(llm.ImplementerPrompts.Skip(1), prompt => Assert.Equal(reminder, prompt));
        Assert.Contains("T1.1: not completed", llm.SpawnReports.Single());
        Assert.Contains("2 reminder(s)", llm.SpawnReports.Single());
        Assert.StartsWith("Rejected:", llm.EarlyCompleteResult);
        Assert.DoesNotContain("status:Done", events);
        Assert.Equal(2, llm.Sessions.Count);
        AssertModel(llm.Sessions[0], "orchestrator", "claude-opus-5.5", "high");
        AssertModel(llm.Sessions[1], "implementer", "claude-opus-5.5", "medium");
        FeaturePlan plan = FeaturePlanJson.Deserialize(File.ReadAllText(Path.Combine(result.WorktreePath, "Plans", "feature.plan.json")));
        ImplementationRunCost run = Assert.Single(plan.Costs!.Implementation);
        Assert.Equal(ImplementationRunOutcome.Stopped, run.Outcome);
        Assert.NotNull(run.FinishedAt);
        Assert.Equal(0.12m, run.Total);
        Assert.Collection(run.Sessions,
            s => AssertSessionCost(s, "orchestrator", AgentRole.Orchestrator, [], "high", 0.10m),
            s => AssertSessionCost(s, "impl-1", AgentRole.Implementer, ["T1.1"], "medium", 0.02m));
    }

    [Fact]
    public async Task Run_ForwardsAgentReasoningWithAgentId()
    {
        using var repo = CreateRepo();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var events = new List<string>();
        await using var llm = new ScriptedLLMService(events, nonCompleting: false);

        await CreateRunner(repo, llm).RunAsync(repo.Request, new RecordingInteraction(events), timeout.Token);

        Assert.Contains("reasoning:orchestrator", events);
        Assert.Contains("reasoning:impl-1", events);
        Assert.Contains("reasoning:review-2", events);
    }

    [Fact]
    public async Task Run_GeneratesReportWithSessionRootsBeforeApproval()
    {
        using var repo = CreateRepo();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string parent = Path.GetDirectoryName(repo.Root)!;
        string logs = Path.Combine(parent, "logs");
        string planPath = Path.Combine(repo.Root, "Plans", "feature.plan.json");
        FeaturePlan source = FeaturePlanJson.Deserialize(File.ReadAllText(planPath));
        source.Costs = new PlanCostReport { Planning = new PlanningCost { SessionId = "planning-session" } };
        File.WriteAllText(planPath, FeaturePlanJson.Serialize(source));
        repo.Git(repo.Root, "commit", "-am", "planning costs");
        Directory.CreateDirectory(Path.Combine(parent, "CodeAssistant"));
        repo.Options.CodeAssistantRepositoryPath = Path.Combine(parent, "CodeAssistant");
        repo.Options.ReportsDirectory = Path.Combine(parent, "Reports");
        var events = new List<string>();
        var interaction = new RecordingInteraction(events, generateReport: true);
        await using var llm = new ScriptedLLMService(events, nonCompleting: false, sessionId =>
        {
            string directory = Path.Combine(logs, sessionId);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "events.jsonl"), $"{{\"type\":\"session.start\",\"id\":\"{sessionId}\"}}\n");
            return directory;
        });

        ImplementationResult result = await CreateRunner(repo, llm).RunAsync(repo.Request, interaction, timeout.Token);

        Assert.Equal(RunState.Completed, result.Outcome);
        RunReport report = Assert.IsType<RunReport>(interaction.LastReport);
        Assert.Equal("acceptable", report.Verdict);
        Assert.Equal(ReportBody, report.Markdown);
        Assert.Equal(Path.GetFullPath(repo.Options.ReportsDirectory), Path.GetDirectoryName(report.FilePath));
        Assert.Matches(@"^\d{8}-\d{6}-feature-Repo\.report\.md$", Path.GetFileName(report.FilePath));
        string content = File.ReadAllText(report.FilePath);
        Assert.Contains("- Plan: Test plan (feature)", content);
        Assert.Contains("- Repository: Repo", content);
        Assert.Contains("- Branch: " + result.Branch, content);
        Assert.Matches(@"- Commits: [0-9a-f]{40}\.\.[0-9a-f]{40}", content);
        Assert.Contains("- Verdict: acceptable", content);
        Assert.Contains("- Model: claude-opus-5.5 (reasoning effort high)", content);
        Assert.Matches(@"- Generated: \d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} UTC", content);
        Assert.EndsWith(ReportBody + Environment.NewLine, content);

        var reporter = Assert.Single(llm.Sessions, s => s.Role == "reporter");
        AssertModel(reporter, "reporter", "claude-opus-5.5", "high");
        AIFunction[] tools = reporter.Options.Tools!.OfType<AIFunction>().ToArray();
        string[] names = tools.Select(t => t.Name).ToArray();
        string[] readTools = [ReadOnlyRepositoryTools.ListDirName, ReadOnlyRepositoryTools.ReadFileName, ReadOnlyRepositoryTools.GrepSearchName, ReadOnlyRepositoryTools.FileSearchName];
        Assert.Equal([.. readTools, WritableRepositoryTools.RunCommandName, WritableRepositoryTools.GitDiffName, ReporterTools.SubmitReportName], names);
        Assert.All(tools.Where(t => readTools.Contains(t.Name)), t => Assert.True(t.JsonSchema.GetProperty("properties").TryGetProperty("root", out _)));
        Assert.DoesNotContain(WritableRepositoryTools.WriteFileName, names);
        Assert.DoesNotContain(WritableRepositoryTools.EditFileName, names);
        Assert.DoesNotContain(WritableRepositoryTools.DeleteFileName, names);

        Assert.Equal(new[] { "orchestrator-1", "implementer-1", "reviewer-1", "implementer-2", "reviewer-2", "planning-session" }, llm.SessionLogRequests);
        string prompt = Assert.Single(llm.ReporterPrompts);
        foreach (string root in new[] { "session:orchestrator", "session:impl-1", "session:review-2", "session:impl-3", "session:review-4", "session:planning", "`codeassistant`: the CodeAssistant repository" })
            Assert.Contains(root, prompt);
        Assert.DoesNotContain(": logs unavailable", prompt);
        Assert.Contains("\"id\":\"planning-session\"", Assert.Single(llm.ReporterReads));

        FeaturePlan plan = FeaturePlanJson.Deserialize(repo.Git(repo.Root, "show", "HEAD:Plans/feature.plan.json"));
        AgentSessionCost reporterCost = Assert.Single(Assert.Single(plan.Costs!.Implementation).Sessions, s => s.Role == AgentRole.Reporter);
        Assert.Equal("report-5", reporterCost.AgentId);
        Assert.Equal("reporter-1", reporterCost.SessionId);
        Assert.Equal(0.05m, reporterCost.Cost);
        Assert.Equal("high", reporterCost.ReasoningEffort);
    }

    [Fact]
    public async Task Run_GeneratesReportWhenSessionLogsAreUnavailable()
    {
        using var repo = CreateRepo();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        repo.Options.ReportsDirectory = Path.Combine(Path.GetDirectoryName(repo.Root)!, "Reports");
        var events = new List<string>();
        var interaction = new RecordingInteraction(events, generateReport: true);
        await using var llm = new ScriptedLLMService(events, nonCompleting: false, _ => null);

        ImplementationResult result = await CreateRunner(repo, llm).RunAsync(repo.Request, interaction, timeout.Token);

        Assert.Equal(RunState.Completed, result.Outcome);
        RunReport report = Assert.IsType<RunReport>(interaction.LastReport);
        Assert.True(File.Exists(report.FilePath));
        string prompt = Assert.Single(llm.ReporterPrompts);
        Assert.Contains("orchestrator (Orchestrator, claude-opus-5.5/high): logs unavailable", prompt);
        Assert.Contains("planning session: logs unavailable", prompt);
        Assert.DoesNotContain("session:planning`", prompt);
        Assert.Contains("unknown root 'session:planning'", Assert.Single(llm.ReporterReads));
    }

    private static ImplementationGitFixture CreateRepo() => new(new PlanTask
    {
        Id = "T1.1", Title = "Create source", Description = "Write source", Complexity = TaskComplexity.Low, Files = ["src.txt"]
    });

    private static ImplementationRunner CreateRunner(ImplementationGitFixture repo, ILLMService llm)
    {
        repo.Options.ComplexityModels[TaskComplexity.Low] = new AgentModel { Model = "claude-opus-5.5", ReasoningEffort = "medium" };
        return new(llm, repo.Options, new PlannerOptions(), new PromptLibrary(Path.Combine(repo.Root, "missing-prompts")));
    }

    private static void AssertModel((string Role, LLMSessionOptions Options) session, string role, string model, string effort)
    {
        Assert.Equal(role, session.Role);
        Assert.Equal(model, session.Options.Model);
        Assert.Equal(effort, session.Options.ReasoningEffort);
    }

    private static void AssertSessionCost(AgentSessionCost session, string agentId, AgentRole role, string[] taskIds, string effort, decimal cost)
    {
        Assert.Equal(agentId, session.AgentId);
        Assert.Equal(role, session.Role);
        Assert.Equal(taskIds, session.TaskIds);
        Assert.Equal("claude-opus-5.5", session.Model);
        Assert.Equal(effort, session.ReasoningEffort);
        Assert.Equal(cost, session.Cost);
    }

    private sealed class RecordingInteraction(List<string> events, Action? beforeReview = null, bool generateReport = false) : IImplementationInteraction
    {
        public int FinalReviews { get; private set; }
        public RunReview? LastReview { get; private set; }
        public List<AgentInfo> Agents { get; } = [];
        public RunReport? LastReport { get; private set; }
        public void OnStateChanged(RunState state) { if (state == RunState.AwaitingFinalReview) beforeReview?.Invoke(); }
        public void OnAgentStarted(AgentInfo agent) => Agents.Add(agent);
        public void OnAgentFinished(string agentId, string summary) { }
        public void OnAgentMessage(string agentId, string markdown) { }
        public void OnToolInvoked(string agentId, string toolName, string summary) => events.Add($"tool:{agentId}:{toolName}:{summary}");
        public void OnAgentReasoning(string agentId, string text) => events.Add($"reasoning:{agentId}");
        public void OnAgentToolStarted(string agentId, string toolName) => events.Add($"toolStarted:{agentId}:{toolName}");
        public void OnUsage(decimal runCost) { }
        public void OnTaskStatusChanged(string taskId, PlanTaskStatus status)
        {
            Assert.Equal("T1.1", taskId);
            events.Add($"status:{status}");
        }
        public Task<string> AskUserAsync(PlannerQuestion question, CancellationToken cancellationToken) => throw new InvalidOperationException("Unexpected user question.");
        public async Task<PlanReview> ReviewRunAsync(RunReview review, CancellationToken cancellationToken)
        {
            FinalReviews++;
            LastReview = review;
            if (generateReport)
                LastReport = await review.GenerateReportAsync!(cancellationToken);
            return new PlanReview(true);
        }
    }

    private sealed class ScriptedLLMService(List<string> events, bool nonCompleting, Func<string, string?>? sessionLogDirectory = null) : ILLMService
    {
        private readonly List<string> _events = events;
        private readonly bool _nonCompleting = nonCompleting;
        private int _implementers;
        private int _reviewers;
        public List<(string Role, LLMSessionOptions Options)> Sessions { get; } = [];
        public List<string> ImplementerPrompts { get; } = [];
        public List<string> OrchestratorPrompts { get; } = [];
        public List<string> ReporterPrompts { get; } = [];
        public List<string> ReporterReads { get; } = [];
        public List<string> SessionLogRequests { get; } = [];
        public List<string> SpawnReports { get; } = [];
        public string EarlyCompleteResult { get; private set; } = "";
        public Action<int>? AfterImplementerWrite { get; set; }

        public Task<ILLMSession> CreateSessionAsync(LLMSessionOptions? options = null, CancellationToken cancellationToken = default)
        {
            Assert.NotNull(options);
            string system = options.SystemMessage ?? "";
            string role = system.Contains("You orchestrate implementation") ? "orchestrator"
                : system.Contains("You are an implementer") ? "implementer"
                : system.Contains("Review correctness") ? "reviewer"
                : system.Contains("You write the post-implementation report") ? "reporter"
                : throw new InvalidOperationException("Unexpected system prompt: " + system);
            int number = role == "implementer" ? ++_implementers : role == "reviewer" ? ++_reviewers : 1;
            Sessions.Add((role, options));
            return Task.FromResult<ILLMSession>(new ScriptedSession(this, options, role, number));
        }
        public string? GetSessionLogDirectory(string sessionId)
        {
            SessionLogRequests.Add(sessionId);
            return sessionLogDirectory?.Invoke(sessionId);
        }
        public Task<ILLMSession?> OpenSessionAsync(string sessionId, LLMSessionOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatSessionInfo>> GetSessionsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class ScriptedSession(ScriptedLLMService owner, LLMSessionOptions options, string role, int number) : ILLMSession
        {
            private int _turn;
            public string SessionId => $"{role}-{number}";
            public decimal SessionCost => (role, number) switch
            {
                ("orchestrator", _) => 0.10m,
                ("implementer", 1) => 0.02m,
                ("implementer", _) => 0.03m,
                ("reviewer", 1) => 0.01m,
                ("reporter", _) => 0.05m,
                _ => 0.015m,
            };

            public async IAsyncEnumerable<LLMStreamItem> AskStreamingAsync(string prompt, IReadOnlyList<ChatAttachment>? attachments = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _turn++;
                if (role == "orchestrator")
                {
                    Assert.Equal(1, _turn);
                    owner.OrchestratorPrompts.Add(prompt);
                    owner.SpawnReports.Add(await Invoke(OrchestratorTools.SpawnImplementerName, cancellationToken, ("taskIds", new[] { "T1.1" })));
                    if (owner._nonCompleting)
                    {
                        owner.EarlyCompleteResult = await Invoke(OrchestratorTools.CompleteRunName, cancellationToken, ("summary", "premature"));
                        await Invoke(OrchestratorTools.StopRunName, cancellationToken, ("reason", "Incomplete implementer"));
                    }
                    else
                    {
                        Assert.Contains("T1.1: completed", owner.SpawnReports[0]);
                        Assert.StartsWith("Rejected:", await Invoke(OrchestratorTools.CompleteRunName, cancellationToken, ("summary", "premature")));
                        Assert.DoesNotContain("status:Done", owner._events);
                        string rejected = await Invoke(OrchestratorTools.SpawnReviewerName, cancellationToken, ("taskId", "T1.1"));
                        Assert.Contains(Finding, rejected);
                        Assert.DoesNotContain("status:Done", owner._events);
                        owner.SpawnReports.Add(await Invoke(OrchestratorTools.SpawnImplementerName, cancellationToken, ("taskIds", new[] { "T1.1" })));
                        Assert.Contains("T1.1: completed", owner.SpawnReports[1]);
                        Assert.DoesNotContain("status:Done", owner._events);
                        string approved = await Invoke(OrchestratorTools.SpawnReviewerName, cancellationToken, ("taskId", "T1.1"));
                        Assert.Contains("approved", approved);
                        Assert.Equal("Run completed.", await Invoke(OrchestratorTools.CompleteRunName, cancellationToken, ("summary", "All reviewed")));
                    }
                }
                else if (role == "implementer")
                {
                    owner.ImplementerPrompts.Add(prompt);
                    if (!owner._nonCompleting)
                    {
                        Assert.Equal(1, _turn);
                        Assert.StartsWith("Wrote ", await Invoke(WritableRepositoryTools.WriteFileName, cancellationToken, ("path", "src.txt"), ("content", Content)));
                        owner.AfterImplementerWrite?.Invoke(number);
                        Assert.StartsWith("Recorded.", await Invoke(ImplementerTools.CompleteTaskName, cancellationToken,
                            ("summary", "Source implemented"), ("commands", new[] { new CommandReport("none", "No build needed for text fixture") }), ("openQuestions", Array.Empty<string>())));
                    }
                }
                else if (role == "reporter")
                {
                    Assert.Equal(1, _turn);
                    owner.ReporterPrompts.Add(prompt);
                    Assert.Contains("src.txt", await Invoke(WritableRepositoryTools.GitDiffName, cancellationToken));
                    owner.ReporterReads.Add(await Invoke(ReadOnlyRepositoryTools.ReadFileName, cancellationToken, ("root", "session:planning"), ("path", "events.jsonl")));
                    Assert.StartsWith("Recorded.", await Invoke(ReporterTools.SubmitReportName, cancellationToken, ("verdict", "acceptable"), ("report", ReportBody)));
                }
                else
                {
                    Assert.Equal(1, _turn);
                    string verdict = number == 1 ? "reject" : "approve";
                    Assert.StartsWith("Recorded.", await Invoke(ReviewerTools.SubmitReviewName, cancellationToken,
                        ("verdict", verdict), ("findings", number == 1 ? new[] { Finding } : Array.Empty<string>()), ("verification", "Inspected the diff")));
                    owner._events.Add("review:" + verdict);
                }
                yield return new LLMReasoningChunk($"thinking as {role}");
                yield return new LLMTextChunk("script turn complete");
                yield return new LLMUsageUpdate(_turn == 1 ? SessionCost : 0m, SessionCost);
            }

            private async Task<string> Invoke(string name, CancellationToken cancellationToken, params (string Name, object Value)[] values)
            {
                AIFunction function = Assert.Single(options.Tools!.OfType<AIFunction>(), tool => tool.Name == name);
                var arguments = new AIFunctionArguments();
                foreach (var (key, value) in values) arguments[key] = JsonSerializer.SerializeToElement(value, FeaturePlanJson.Options);
                object? result = await function.InvokeAsync(arguments, cancellationToken);
                return result is JsonElement json ? Assert.IsType<string>(json.GetString()) : Assert.IsType<string>(result);
            }
            public Task<IReadOnlyList<ChatMessageInfo>> GetMessagesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}