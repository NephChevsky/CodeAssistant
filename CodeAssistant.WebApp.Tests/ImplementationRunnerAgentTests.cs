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

public sealed class ImplementationRunnerAgentTests
{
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
        FeaturePlan plan = FeaturePlanJson.Deserialize(File.ReadAllText(repo.PlanJsonPath));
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
        Assert.All(llm.Sessions, s => Assert.Null(s.Options.McpServers));
    }

    [Fact]
    public async Task Run_PassesMcpServersByRepositoryAndRole()
    {
        using var repo = CreateRepo();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string reports = Path.Combine(Path.GetDirectoryName(repo.Root)!, "Reports");
        repo.Options.ReportsDirectory = reports;
        repo.Options.McpServers =
        [
            new McpServerOptions { Name = "repo-tools", Type = LLMMcpServerType.Local, Command = "node", Repositories = ["repo"], Roles = [AgentRole.Implementer, AgentRole.Reviewer] },
            new McpServerOptions { Name = "shared", Type = LLMMcpServerType.Http, Url = "http://localhost:9/mcp", Repositories = ["*"], Roles = [AgentRole.Orchestrator] },
            new McpServerOptions { Name = "other", Type = LLMMcpServerType.Local, Command = "node", Repositories = ["OtherRepo"], Roles = [AgentRole.Implementer, AgentRole.Reviewer, AgentRole.Orchestrator, AgentRole.Reporter] },
        ];
        var events = new List<string>();
        var interaction = new RecordingInteraction(events, generateReport: true);
        await using var llm = new ScriptedLLMService(events, nonCompleting: false);

        try
        {
            await CreateRunner(repo, llm).RunAsync(repo.Request, interaction, timeout.Token);

            string[] Names(LLMSessionOptions o) => o.McpServers!.Select(m => m.Name).ToArray();
            Assert.Equal(["shared"], Names(Assert.Single(llm.Sessions, s => s.Role == "orchestrator").Options));
            var workers = llm.Sessions.Where(s => s.Role is "implementer" or "reviewer").ToList();
            Assert.NotEmpty(workers);
            Assert.All(workers, s => Assert.Equal(["repo-tools"], Names(s.Options)));
            Assert.Null(Assert.Single(llm.Sessions, s => s.Role == "reporter").Options.McpServers);
        }
        finally
        {
            if (Directory.Exists(reports))
                Directory.Delete(reports, recursive: true);
        }
    }

    [Fact]
    public async Task Run_GeneratesReportWithSessionRootsBeforeApproval()
    {
        using var repo = CreateRepo();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string parent = Path.GetDirectoryName(repo.Root)!;
        string logs = Path.Combine(parent, "logs");
        string planPath = repo.PlanJsonPath;
        FeaturePlan source = FeaturePlanJson.Deserialize(File.ReadAllText(planPath));
        source.Costs = new PlanCostReport { Planning = new PlanningCost { SessionId = "planning-session" } };
        File.WriteAllText(planPath, FeaturePlanJson.Serialize(source));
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

        FeaturePlan plan = FeaturePlanJson.Deserialize(File.ReadAllText(repo.PlanJsonPath));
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
}
