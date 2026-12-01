using System.Text;
using CodeAssistant.Lib.Agents;
using CodeAssistant.Lib.Models;
using CodeAssistant.Lib.Planning;
using CodeAssistant.Lib.Tools;
using LLMLib;
using Microsoft.Extensions.AI;

namespace CodeAssistant.Lib.Implementation
{
    /// <summary>Creates isolated role sessions in the shared worktree, using run-wide claims and cost tracking.</summary>
    internal sealed class SubAgentRunner : ISubAgentRunner
    {
        private readonly ILLMService _llm;
        private readonly ImplementationOptions _options;
        private readonly PlannerOptions _plannerOptions;
        private readonly ImplementationPrompts _prompts;
        private readonly ImplementationWorkspace _workspace;
        private readonly FileClaims _claims;
        private readonly GitClient _git;
        private readonly IImplementationInteraction _interaction;
        private readonly RunCostTracker _costs;
        private int _nextAgentId;

        public SubAgentRunner(ILLMService llm, ImplementationOptions options, PlannerOptions plannerOptions, ImplementationPrompts prompts,
            ImplementationWorkspace workspace, FileClaims claims, GitClient git, IImplementationInteraction interaction, RunCostTracker costs)
        {
            _llm = llm; _options = options; _plannerOptions = plannerOptions; _prompts = prompts;
            _workspace = workspace; _claims = claims; _git = git; _interaction = interaction; _costs = costs;
        }

        public async Task<TaskReport> RunImplementerAsync(IReadOnlyList<PlanTask> tasks, string? instructions, string? previousReview, AgentModel model, CancellationToken cancellationToken)
        {
            if (tasks.Count != 1) throw new ArgumentException("Each implementer must be bound to exactly one task.", nameof(tasks));
            PlanTask task = tasks[0];
            string id = $"impl-{Interlocked.Increment(ref _nextAgentId)}";
            string summary = "Implementer did not complete.";
            AgentInfo info = new(id, AgentRole.Implementer, [task.Id], model.Model, model.ReasoningEffort);
            _costs.Register(info);
            _interaction.OnAgentStarted(info);
            try
            {
                RepositorySandbox sandbox = new(_workspace.WorktreePath, _plannerOptions.ExcludedDirectories);
                AgentConversation? conversation = null;
                void Invoked(string name, string detail) { conversation?.Flush(); _interaction.OnToolInvoked(id, name, detail); }
                ImplementerTools completion = new(task.Id, _claims, Invoked);
                List<AIFunction> tools = [.. ReadOnlyRepositoryTools.Create(sandbox, _plannerOptions, Invoked),
                    .. WritableRepositoryTools.CreateImplementerTools(sandbox, _options, task.Id, _claims, _workspace.ProtectedPaths, _git, Invoked),
                    .. completion.CreateFunctions()];
                await using ILLMSession session = await _llm.CreateSessionAsync(new LLMSessionOptions
                {
                    SystemMessage = _prompts.ImplementerSystem(), Model = model.Model, ReasoningEffort = model.ReasoningEffort, Tools = tools,
                }, cancellationToken);
                _costs.AttachSession(id, session.SessionId);
                conversation = new AgentConversation(session, text => _interaction.OnAgentMessage(id, text), (_, cost) => _costs.Update(id, cost),
            text => _interaction.OnAgentReasoning(id, text), name => _interaction.OnAgentToolStarted(id, name));
                string prompt = _prompts.ImplementerTask(TaskDetails(task), Criteria(task), PlanContext(), previousReview ?? "None", instructions ?? "None");
                try
                {
                    TaskReport report = await conversation.AwaitCompletionAsync(prompt, completion.TakeReport, _prompts.ImplementerReminder(), _options.MaxCompletionReminders, cancellationToken);
                    summary = report.Summary;
                    return report;
                }
                catch (InvalidOperationException ex) when (IsReminderExhaustion(ex))
                {
                    return new TaskReport(task.Id, false, summary, [], _claims.GetFiles(task.Id).ToArray(), [], ex.Message);
                }
            }
            finally { _interaction.OnAgentFinished(id, summary); }
        }

        public async Task<ReviewReport?> RunReviewerAsync(PlanTask task, TaskReport report, AgentModel model, CancellationToken cancellationToken)
        {
            string id = $"review-{Interlocked.Increment(ref _nextAgentId)}";
            string summary = "Reviewer did not submit a review.";
            AgentInfo info = new(id, AgentRole.Reviewer, [task.Id], model.Model, model.ReasoningEffort);
            _costs.Register(info);
            _interaction.OnAgentStarted(info);
            try
            {
                string diff = await _workspace.DiffAsync(report.FilesChanged, cancellationToken);
                int limit = Math.Max(0, _options.MaxCommandOutputChars);
                if (diff.Length > limit) diff = diff[..limit] + "\n[Diff truncated.]";
                RepositorySandbox sandbox = new(_workspace.WorktreePath, _plannerOptions.ExcludedDirectories);
                AgentConversation? conversation = null;
                void Invoked(string name, string detail) { conversation?.Flush(); _interaction.OnToolInvoked(id, name, detail); }
                ReviewerTools completion = new(task.Id, Invoked);
                List<AIFunction> tools = [.. ReadOnlyRepositoryTools.Create(sandbox, _plannerOptions, Invoked),
                    .. WritableRepositoryTools.CreateReviewerTools(sandbox, _options, task.Id, _claims, _workspace.ProtectedPaths, _git, Invoked, _workspace.DiffAsync),
                    .. completion.CreateFunctions()];
                await using ILLMSession session = await _llm.CreateSessionAsync(new LLMSessionOptions
                {
                    SystemMessage = _prompts.ReviewerSystem(), Model = model.Model, ReasoningEffort = model.ReasoningEffort, Tools = tools,
                }, cancellationToken);
                _costs.AttachSession(id, session.SessionId);
                conversation = new AgentConversation(session, text => _interaction.OnAgentMessage(id, text), (_, cost) => _costs.Update(id, cost),
            text => _interaction.OnAgentReasoning(id, text), name => _interaction.OnAgentToolStarted(id, name));
                string prompt = _prompts.ReviewerTask(TaskDetails(task), Criteria(task), OrchestratorTools.FormatReport(report), diff);
                try
                {
                    ReviewReport review = await conversation.AwaitCompletionAsync(prompt, completion.TakeReview, _prompts.ReviewerReminder(), _options.MaxCompletionReminders, cancellationToken);
                    summary = review.Verdict.ToString();
                    return review;
                }
                catch (InvalidOperationException ex) when (IsReminderExhaustion(ex)) { return null; }
            }
            finally { _interaction.OnAgentFinished(id, summary); }
        }

        private bool IsReminderExhaustion(InvalidOperationException ex) =>
            ex.Message == $"The agent did not complete the phase after {_options.MaxCompletionReminders} reminder(s).";

        private static string TaskDetails(PlanTask task) =>
            $"## {task.Id}: {task.Title}\n{task.Description}\nFiles: {string.Join(", ", task.Files)}\nDepends on: {string.Join(", ", task.DependsOn)}";

        private string Criteria(PlanTask task)
        {
            StringBuilder result = new();
            foreach (AcceptanceCriterion criterion in _workspace.Plan.AcceptanceCriteria.Where(c => task.AcceptanceCriterionIds.Contains(c.Id)))
            {
                result.AppendLine($"- {criterion.Id}: {criterion.Description}");
                foreach (AcceptanceTest test in criterion.Tests)
                    result.AppendLine($"  - {test.Id} ({test.Kind}): {test.Description}; Run: {test.HowToRun}; Expected: {test.ExpectedResult}");
            }
            return result.Length == 0 ? "None" : result.ToString();
        }

        private string PlanContext() => $"{_workspace.Plan.Title}\n{_workspace.Plan.Summary}\nDecisions: {string.Join("; ", _workspace.Plan.Decisions)}";
    }
}
