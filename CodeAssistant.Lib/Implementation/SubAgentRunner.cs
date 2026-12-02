using System.Text;
using CodeAssistant.Lib.Agents;
using CodeAssistant.Lib.Models;
using CodeAssistant.Lib.Planning;
using CodeAssistant.Lib.Tools;
using LLMLib;
using Microsoft.Extensions.AI;

namespace CodeAssistant.Lib.Implementation
{
    /// <summary>Creates isolated role sessions in the shared worktree, using run-wide cost tracking.</summary>
    internal sealed class SubAgentRunner : ISubAgentRunner
    {
        private readonly ILLMService _llm;
        private readonly ImplementationOptions _options;
        private readonly PlannerOptions _plannerOptions;
        private readonly ImplementationPrompts _prompts;
        private readonly ImplementationWorkspace _workspace;
            private readonly GitClient _git;
        private readonly IImplementationInteraction _interaction;
        private readonly RunCostTracker _costs;
        private int _nextAgentId;

        public SubAgentRunner(ILLMService llm, ImplementationOptions options, PlannerOptions plannerOptions, ImplementationPrompts prompts,
            ImplementationWorkspace workspace, GitClient git, IImplementationInteraction interaction, RunCostTracker costs)
        {
            _llm = llm; _options = options; _plannerOptions = plannerOptions; _prompts = prompts;
            _workspace = workspace; _git = git; _interaction = interaction; _costs = costs;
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
                ImplementerTools completion = new(task.Id, Invoked);
                List<AIFunction> tools = [.. ReadOnlyRepositoryTools.Create(sandbox, _plannerOptions, Invoked),
                    .. WritableRepositoryTools.CreateImplementerTools(sandbox, _options, task.Id, _workspace.ProtectedPaths, _git, Invoked),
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
                    return report with { FilesChanged = await ChangedFilesAsync(cancellationToken) };
                }
                catch (InvalidOperationException ex) when (IsReminderExhaustion(ex))
                {
                    return new TaskReport(task.Id, false, summary, [], await ChangedFilesAsync(cancellationToken), [], ex.Message);
                }
            }
            finally { _interaction.OnAgentFinished(id, summary); }
        }

        // Temporary: lists all outstanding worktree changes until per-task worktrees give an exact per-task diff.
        private async Task<string[]> ChangedFilesAsync(CancellationToken cancellationToken)
        {
            string status = await _workspace.OutstandingChangesAsync(cancellationToken);
            return status.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.TrimEnd('\r'))
                .Where(line => line.Length > 3)
                .Select(line => line[3..].Split(" -> ")[^1].Trim('"'))
                .Except(_workspace.ProtectedPaths, StringComparer.Ordinal)
                .ToArray();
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
                    .. WritableRepositoryTools.CreateReviewerTools(sandbox, _options, task.Id, _workspace.ProtectedPaths, _git, Invoked, _workspace.DiffAsync),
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

        public async Task<RunReport> RunReporterAsync(string summary, string diffStat, CancellationToken cancellationToken)
        {
            (Dictionary<string, RepositorySandbox> roots, string rootsText, string sessionsText) = BuildReporterRoots();
            string id = $"report-{Interlocked.Increment(ref _nextAgentId)}";
            string finished = "Reporter did not submit a report.";
            AgentInfo info = new(id, AgentRole.Reporter, [], _options.ReportModel, _options.ReportReasoningEffort);
            _costs.Register(info);
            _interaction.OnAgentStarted(info);
            try
            {
                string head;
                try { head = await _git.GetHeadAsync(_workspace.WorktreePath); }
                catch (GitException) { head = "HEAD"; }
                RepositorySandbox sandbox = new(_workspace.WorktreePath, _plannerOptions.ExcludedDirectories);
                AgentConversation? conversation = null;
                void Invoked(string name, string detail) { conversation?.Flush(); _interaction.OnToolInvoked(id, name, detail); }
                ReporterTools completion = new(Invoked);
                int maxLogBytes = (int)Math.Clamp(_options.MaxSessionLogFileBytes, 0, int.MaxValue);
                List<AIFunction> tools = [.. MultiRootReadOnlyTools.Create(roots, _plannerOptions, maxLogBytes, Invoked),
                    .. WritableRepositoryTools.CreateReporterTools(sandbox, _options, _git, _workspace.BranchDiffAsync, Invoked),
                    .. completion.CreateFunctions()];
                await using ILLMSession session = await _llm.CreateSessionAsync(new LLMSessionOptions
                {
                    SystemMessage = _prompts.ReporterSystem(), Model = _options.ReportModel, ReasoningEffort = _options.ReportReasoningEffort, Tools = tools,
                }, cancellationToken);
                _costs.AttachSession(id, session.SessionId);
                conversation = new AgentConversation(session, text => _interaction.OnAgentMessage(id, text), (_, cost) => _costs.Update(id, cost),
            text => _interaction.OnAgentReasoning(id, text), name => _interaction.OnAgentToolStarted(id, name));
                string repositoryName = RepositoryName();
                string prompt = _prompts.ReporterTask(_workspace.Plan.Title, repositoryName, FeaturePlanJson.SerializeForAgent(_workspace.Plan),
                    summary, diffStat, rootsText, sessionsText);
                ReporterSubmission submitted;
                try
                {
                    submitted = await conversation.AwaitCompletionAsync(prompt, () => completion.TakeReport() is { } r ? new ReporterSubmission(r.Verdict, r.Report) : null,
                        _prompts.ReporterReminder(), _options.MaxCompletionReminders, cancellationToken);
                }
                catch (InvalidOperationException ex) when (IsReminderExhaustion(ex))
                {
                    throw new InvalidOperationException($"The reporter did not submit a report after {_options.MaxCompletionReminders} reminder(s).", ex);
                }

                string path = await WriteReportAsync(submitted.Verdict, submitted.Report, repositoryName, head, cancellationToken);
                finished = $"Report {submitted.Verdict}: {path}";
                return new RunReport(submitted.Verdict, submitted.Report, path);
            }
            finally { _interaction.OnAgentFinished(id, finished); }
        }

        private (Dictionary<string, RepositorySandbox> Roots, string RootsText, string SessionsText) BuildReporterRoots()
        {
            List<KeyValuePair<string, string>> sessionDirectories = [];
            StringBuilder sessions = new();
            foreach (AgentSessionCost agent in _costs.Snapshot().Sessions)
            {
                string description = $"{agent.AgentId} ({agent.Role}{(agent.TaskIds.Count > 0 ? ", " + string.Join(", ", agent.TaskIds) : string.Empty)}, {agent.Model}/{agent.ReasoningEffort})";
                AppendSession(sessions, sessionDirectories, agent.AgentId, description, agent.SessionId);
            }
            AppendSession(sessions, sessionDirectories, "planning", "planning session", _workspace.Plan.Costs?.Planning?.SessionId);

            Dictionary<string, RepositorySandbox> roots = MultiRootReadOnlyTools.CreateRoots(_workspace.WorktreePath, _options.CodeAssistantRepositoryPath, sessionDirectories, _plannerOptions);
            StringBuilder rootsText = new();
            rootsText.AppendLine($"- `{MultiRootReadOnlyTools.WorktreeRoot}`: the implemented branch ({_workspace.WorktreePath}).");
            rootsText.AppendLine(roots.TryGetValue(MultiRootReadOnlyTools.CodeAssistantRoot, out RepositorySandbox? codeAssistant)
                ? $"- `{MultiRootReadOnlyTools.CodeAssistantRoot}`: the CodeAssistant repository ({codeAssistant.Root})."
                : $"- `{MultiRootReadOnlyTools.CodeAssistantRoot}`: unavailable (the CodeAssistant repository was not found); base improvement proposals on the session logs only.");
            foreach (KeyValuePair<string, string> session in sessionDirectories)
                rootsText.AppendLine($"- `{MultiRootReadOnlyTools.SessionRootPrefix}{session.Key}`: session logs ({roots[MultiRootReadOnlyTools.SessionRootPrefix + session.Key].Root}).");
            return (roots, rootsText.ToString().TrimEnd(), sessions.Length == 0 ? "None" : sessions.ToString().TrimEnd());
        }

        private void AppendSession(StringBuilder sessions, List<KeyValuePair<string, string>> directories, string name, string description, string? sessionId)
        {
            string? directory = string.IsNullOrWhiteSpace(sessionId) ? null : _llm.GetSessionLogDirectory(sessionId);
            if (directory is not null && Directory.Exists(directory))
            {
                directories.Add(new(name, directory));
                sessions.AppendLine($"- {description}: root `{MultiRootReadOnlyTools.SessionRootPrefix}{name}`");
            }
            else
            {
                sessions.AppendLine($"- {description}: logs unavailable");
            }
        }

        private async Task<string> WriteReportAsync(string verdict, string markdown, string repositoryName, string head, CancellationToken cancellationToken)
        {
            DateTime now = DateTime.UtcNow;
            string planFile = Path.GetFileName(_workspace.PlanJsonRelativePath);
            string planId = planFile.EndsWith(".plan.json", StringComparison.OrdinalIgnoreCase) ? planFile[..^".plan.json".Length] : planFile;
            Directory.CreateDirectory(_options.ReportsDirectory);
            string baseName = SanitizeFileName($"{now:yyyyMMdd-HHmmss}-{planId}-{repositoryName}");
            string path = Path.Combine(_options.ReportsDirectory, baseName + ".report.md");
            for (int i = 2; File.Exists(path); i++)
                path = Path.Combine(_options.ReportsDirectory, $"{baseName}-{i}.report.md");

            StringBuilder content = new();
            content.AppendLine($"# Run report: {_workspace.Plan.Title}");
            content.AppendLine();
            content.AppendLine($"- Plan: {_workspace.Plan.Title} ({planId})");
            content.AppendLine($"- Repository: {repositoryName}");
            content.AppendLine($"- Branch: {_workspace.Branch}");
            content.AppendLine($"- Commits: {_workspace.BaseCommit}..{head}");
            content.AppendLine($"- Verdict: {verdict}");
            content.AppendLine($"- Model: {_options.ReportModel} (reasoning effort {_options.ReportReasoningEffort})");
            content.AppendLine($"- Generated: {now:yyyy-MM-dd HH:mm:ss} UTC");
            content.AppendLine();
            content.AppendLine("---");
            content.AppendLine();
            content.AppendLine(markdown.Trim());
            await File.WriteAllTextAsync(path, content.ToString(), cancellationToken);
            return Path.GetFullPath(path);
        }

        private static string SanitizeFileName(string name)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        }

        private string RepositoryName() => Path.GetFileName(Path.TrimEndingDirectorySeparator(_workspace.RepositoryRoot));

        private sealed record ReporterSubmission(string Verdict, string Report);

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
