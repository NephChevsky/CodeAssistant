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

internal static class ImplementationRunnerTestSupport
{
    internal const string Finding = "Add the missing coverage";
    internal const string Content = "implemented and reviewed\n";
    internal const string ReportBody = "## Verdict and summary\nacceptable: the plan is implemented.";

    internal static ImplementationGitFixture CreateRepo() => new(new PlanTask
    {
        Id = "T1.1", Title = "Create source", Description = "Write source", Complexity = TaskComplexity.Low, Files = ["src.txt"]
    });

    internal static ImplementationRunner CreateRunner(ImplementationGitFixture repo, ILLMService llm)
    {
        repo.Options.ComplexityModels[TaskComplexity.Low] = new AgentModel { Model = "claude-opus-5.5", ReasoningEffort = "medium" };
        return new(llm, repo.Options, new PlannerOptions(), new PromptLibrary(Path.Combine(repo.Root, "missing-prompts")));
    }

    internal static void AssertModel((string Role, LLMSessionOptions Options) session, string role, string model, string effort)
    {
        Assert.Equal(role, session.Role);
        Assert.Equal(model, session.Options.Model);
        Assert.Equal(effort, session.Options.ReasoningEffort);
    }

    internal static void AssertSessionCost(AgentSessionCost session, string agentId, AgentRole role, string[] taskIds, string effort, decimal cost)
    {
        Assert.Equal(agentId, session.AgentId);
        Assert.Equal(role, session.Role);
        Assert.Equal(taskIds, session.TaskIds);
        Assert.Equal("claude-opus-5.5", session.Model);
        Assert.Equal(effort, session.ReasoningEffort);
        Assert.Equal(cost, session.Cost);
    }

    internal sealed class RecordingInteraction(List<string> events, Action? beforeReview = null, bool generateReport = false) : IImplementationInteraction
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

    internal sealed class ScriptedLLMService(List<string> events, bool nonCompleting, Func<string, string?>? sessionLogDirectory = null) : ILLMService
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
