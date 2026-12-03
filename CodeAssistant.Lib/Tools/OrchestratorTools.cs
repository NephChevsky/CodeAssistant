using System.ComponentModel;
using System.Text;
using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using Microsoft.Extensions.AI;

namespace CodeAssistant.Lib.Tools
{
    internal sealed record RunCompletion(RunState Outcome, string Summary);

    internal sealed class OrchestratorTools
    {
        public const string SpawnImplementerName = "spawn_implementer";
        public const string SpawnReviewerName = "spawn_reviewer";
        public const string SkipTaskName = "skip_task";
        public const string StopRunName = "stop_run";
        public const string CompleteRunName = "complete_run";

        private sealed class TaskState
        {
            public int Attempts;
            public string? LastReview;
            public TaskReport? PendingReport;
            public bool Running;
        }

        private readonly ImplementationWorkspace _workspace;
        private readonly ISubAgentRunner _runner;
        private readonly IImplementationInteraction _interaction;
        private readonly ImplementationOptions _options;
        private readonly Action<string, string>? _onInvoked;
        private readonly CancellationToken _runCancellationToken;
        private readonly object _lock = new();
        private readonly SemaphoreSlim _transition = new(1, 1);
        private readonly Dictionary<string, TaskState> _states = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _phaseIndex = new(StringComparer.Ordinal);
        private bool _feedbackRound;
        private RunCompletion? _completion;

        public OrchestratorTools(ImplementationWorkspace workspace, ISubAgentRunner runner, IImplementationInteraction interaction, ImplementationOptions options, Action<string, string>? onInvoked = null, CancellationToken runCancellationToken = default)
        {
            _workspace = workspace;
            _runner = runner;
            _interaction = interaction;
            _options = options;
            _onInvoked = onInvoked;
            _runCancellationToken = runCancellationToken;
            foreach (PlanTask task in Tasks) _states.Add(task.Id, new TaskState());
            for (int i = 0; i < _workspace.Plan.Phases.Count; i++)
                foreach (PlanTask task in _workspace.Plan.Phases[i].Tasks) _phaseIndex[task.Id] = i;
        }

        private IEnumerable<PlanTask> Tasks => _workspace.Plan.Phases.SelectMany(phase => phase.Tasks);

        public IReadOnlyList<AIFunction> CreateFunctions() =>
        [
            AIFunctionFactory.Create(SpawnImplementerAsync, SpawnImplementerName, "Run one implementer per task, concurrently when allowed.", FeaturePlanJson.Options),
            AIFunctionFactory.Create(SpawnReviewerAsync, SpawnReviewerName, "Review a completed implementer report.", FeaturePlanJson.Options),
            AIFunctionFactory.Create(SkipTaskAsync, SkipTaskName, "Skip a failed task and discard its task worktree.", FeaturePlanJson.Options),
            AIFunctionFactory.Create(AskUserAsync, PlannerInteractionTools.AskUserName, "Ask the user a question.", FeaturePlanJson.Options),
            AIFunctionFactory.Create(StopRun, StopRunName, "Stop the implementation run.", FeaturePlanJson.Options),
            AIFunctionFactory.Create(CompleteRunAsync, CompleteRunName, "Complete the run when every task is approved or skipped.", FeaturePlanJson.Options),
        ];

        public async Task<string> SpawnImplementerAsync(
            [Description("Task IDs to implement.")] string[] taskIds,
            [Description("Additional instructions.")] string? instructions = null,
            [Description("Complexity override: low, medium, or high.")] string? complexity = null,
            [Description("Model override.")] string? model = null,
            [Description("Reasoning effort override.")] string? reasoningEffort = null,
            CancellationToken cancellationToken = default)
        {
            Invoked(SpawnImplementerName, taskIds is null ? "" : string.Join(", ", taskIds));
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(_runCancellationToken, cancellationToken);
            cancellationToken = linked.Token;
            await _transition.WaitAsync(cancellationToken);
            List<PlanTask> selected = [];
            AgentModel selectedModel;
            IReadOnlyDictionary<string, TaskWorktree> taskWorktrees;
            try
            {
                List<string> errors = [];
                TaskComplexity? complexityOverride = null;
                if (complexity is not null)
                {
                    if (string.Equals(complexity, "low", StringComparison.OrdinalIgnoreCase)) complexityOverride = TaskComplexity.Low;
                    else if (string.Equals(complexity, "medium", StringComparison.OrdinalIgnoreCase)) complexityOverride = TaskComplexity.Medium;
                    else if (string.Equals(complexity, "high", StringComparison.OrdinalIgnoreCase)) complexityOverride = TaskComplexity.High;
                    else errors.Add("complexity must be low, medium, or high.");
                }
                if (taskIds is not { Length: > 0 }) errors.Add("at least one task ID is required.");
                else
                {
                    foreach (string id in taskIds)
                    {
                        PlanTask? task = Tasks.FirstOrDefault(t => t.Id == id);
                        if (task is null) { errors.Add($"task '{id}' does not exist."); continue; }
                        if (selected.Contains(task)) { errors.Add($"task '{id}' is duplicated."); continue; }
                        selected.Add(task);
                        TaskState state = _states[id];
                        lock (_lock)
                        {
                            if (state.Running) errors.Add($"task '{id}' is running.");
                            else if (state.PendingReport is not null) errors.Add($"task '{id}' is awaiting review.");
                            else if (task.Status == PlanTaskStatus.Done && !_feedbackRound) errors.Add($"task '{id}' is done and may only be reopened during feedback.");
                            else if (task.Status == PlanTaskStatus.Skipped) errors.Add($"task '{id}' cannot be started from {task.Status}.");
                        }
                        foreach (string dependency in task.DependsOn)
                        {
                            PlanTask? required = Tasks.FirstOrDefault(t => t.Id == dependency);
                            if (required is null || required.Status is not (PlanTaskStatus.Done or PlanTaskStatus.Skipped)) errors.Add($"task '{id}' dependency '{dependency}' is not Done or Skipped.");
                        }
                        int phaseIndex = _phaseIndex[id];
                        List<PlanTask> blocking = [];
                        for (int p = 0; p < phaseIndex; p++)
                            blocking.AddRange(_workspace.Plan.Phases[p].Tasks.Where(t => t.Status is not (PlanTaskStatus.Done or PlanTaskStatus.Skipped) || taskIds.Contains(t.Id, StringComparer.Ordinal)));
                        if (blocking.Count > 0)
                        {
                            string phaseName = _workspace.Plan.Phases[phaseIndex].Name;
                            string phaseLabel = string.IsNullOrWhiteSpace(phaseName) ? $"phase {phaseIndex + 1}" : $"phase '{phaseName}'";
                            errors.Add($"task '{id}' ({phaseLabel}) cannot start before earlier phases are finished: {string.Join(", ", blocking.Select(t => $"'{t.Id}' ({t.Status})"))}.");
                        }
                    }
                    for (int i = 0; i < selected.Count; i++)
                        for (int j = i + 1; j < selected.Count; j++)
                            if (!selected[i].ParallelWith.Contains(selected[j].Id) && !selected[j].ParallelWith.Contains(selected[i].Id)) errors.Add($"tasks '{selected[i].Id}' and '{selected[j].Id}' are not linked by parallelWith.");
                }
                selectedModel = ModelSelector.Select(_options, selected, complexityOverride, model, reasoningEffort, out string? modelError);
                if (modelError is not null) errors.Add(modelError);
                if (errors.Count > 0) return "Rejected:\n- " + string.Join("\n- ", errors);
                lock (_lock) foreach (PlanTask task in selected) _states[task.Id].Running = true;
                Dictionary<string, TaskWorktree> worktrees = [];
                try
                {
                    foreach (PlanTask task in selected)
                    {
                        // A reopened Done task starts over from the current run HEAD; any leftover of its integrated worktree is disposable.
                        if (task.Status == PlanTaskStatus.Done) await _workspace.DiscardTaskAsync(task, cancellationToken);
                        worktrees[task.Id] = await _workspace.GetOrCreateTaskWorktreeAsync(task, cancellationToken);
                    }
                }
                catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
                {
                    lock (_lock) foreach (PlanTask task in selected) _states[task.Id].Running = false;
                    return "Error: could not prepare the task worktree: " + ((ex as GitException)?.Output ?? ex.Message);
                }
                catch
                {
                    lock (_lock) foreach (PlanTask task in selected) _states[task.Id].Running = false;
                    throw;
                }
                try
                {
                    lock (_lock)
                        foreach (PlanTask task in selected)
                            if (task.Status is PlanTaskStatus.Failed or PlanTaskStatus.Done) _states[task.Id].Attempts = 0;
                    foreach (PlanTask task in selected) await SetStatusAsync(task, PlanTaskStatus.InProgress, cancellationToken);
                }
                catch
                {
                    lock (_lock) foreach (PlanTask task in selected) _states[task.Id].Running = false;
                    throw;
                }
                taskWorktrees = worktrees;
            }
            finally { _transition.Release(); }

            TaskReport[] reports = await Task.WhenAll(selected.Select(async task =>
            {
                try
                {
                    string? previous;
                    lock (_lock) previous = _states[task.Id].LastReview;
                    TaskReport report = await _runner.RunImplementerAsync([task], taskWorktrees[task.Id], instructions, previous, selectedModel, cancellationToken);
                    lock (_lock) _states[task.Id].PendingReport = report.Completed ? report : null;
                    return report;
                }
                finally { lock (_lock) _states[task.Id].Running = false; }
            }));
            return string.Join("\n\n", reports.Select(FormatReport));
        }

        public async Task<string> SpawnReviewerAsync(string taskId, string? model = null, string? reasoningEffort = null, CancellationToken cancellationToken = default)
        {
            Invoked(SpawnReviewerName, taskId);
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(_runCancellationToken, cancellationToken);
            cancellationToken = linked.Token;
            PlanTask? task;
            TaskReport report;
            TaskWorktree taskWorktree;
            AgentModel selectedModel;
            await _transition.WaitAsync(cancellationToken);
            try
            {
                task = Tasks.FirstOrDefault(t => t.Id == taskId);
                if (task is null) return $"Rejected: task '{taskId}' does not exist.";
                TaskState state = _states[taskId];
                lock (_lock)
                {
                    if (state.Running) return $"Rejected: task '{taskId}' is running.";
                    if (state.PendingReport is null) return $"Rejected: task '{taskId}' has no pending report.";
                    report = state.PendingReport;
                }
                selectedModel = ModelSelector.Select(_options, [task], null, model, reasoningEffort, out string? error);
                if (error is not null) return "Rejected: " + error;
                taskWorktree = await _workspace.GetOrCreateTaskWorktreeAsync(task, cancellationToken);
                lock (_lock) state.Running = true;
            }
            finally { _transition.Release(); }

            try
            {
                ReviewReport? review = await _runner.RunReviewerAsync(task, taskWorktree, report, selectedModel, cancellationToken);
                await _transition.WaitAsync(cancellationToken);
                try
                {
                    TaskState state = _states[taskId];
                    if (review?.Verdict == ReviewVerdict.Approve)
                    {
                        await SetStatusAsync(task, PlanTaskStatus.Done, cancellationToken);
                        TaskIntegrationResult integration;
                        try { integration = await _workspace.IntegrateTaskAsync(task, cancellationToken); }
                        catch { await SetStatusAsync(task, PlanTaskStatus.InProgress, CancellationToken.None); throw; }
                        if (integration.Succeeded)
                        {
                            lock (_lock) { state.PendingReport = null; state.LastReview = null; }
                            string approved = $"{taskId}: approved, committed {integration.Commit ?? "(no changes)"}";
                            return string.IsNullOrWhiteSpace(integration.Output) ? approved : approved + "\n" + integration.Output;
                        }
                        await SetStatusAsync(task, PlanTaskStatus.InProgress, CancellationToken.None);
                        string files = integration.ConflictedFiles.Count == 0 ? "(no file reported)" : string.Join(", ", integration.ConflictedFiles);
                        string conflict = $"Integration conflict with the run branch; the run branch was merged into your worktree with conflict markers in: {files}. Resolve them, keep both intents, rebuild and test.";
                        if (!string.IsNullOrWhiteSpace(integration.Output)) conflict += "\n" + Truncate(integration.Output.Trim(), _options.MaxCommandOutputChars);
                        return await RejectAsync(task, state, conflict, cancellationToken);
                    }
                    string findings = review is null ? "reviewer did not submit a review" : string.Join("\n", review.Findings);
                    return await RejectAsync(task, state, findings, cancellationToken);
                }
                finally { _transition.Release(); }
            }
            finally { lock (_lock) _states[taskId].Running = false; }
        }

        private async Task<string> RejectAsync(PlanTask task, TaskState state, string findings, CancellationToken cancellationToken)
        {
            int attempts;
            lock (_lock) { state.PendingReport = null; state.LastReview = findings; attempts = ++state.Attempts; }
            if (attempts >= _options.MaxAttemptsPerTask)
            {
                await SetStatusAsync(task, PlanTaskStatus.Failed, cancellationToken);
                await _workspace.CommitPlanAsync($"{task.Id}: failed after {attempts} attempts", cancellationToken);
                return $"{findings}\nTask failed after {attempts} attempts: ask the user with ask_user whether to Skip, Retry or Stop.";
            }
            return $"{findings}\nattempt {attempts}/{_options.MaxAttemptsPerTask}, re-spawn the implementer with these findings";
        }

        public async Task<string> SkipTaskAsync(string taskId, string reason, CancellationToken cancellationToken = default)
        {
            Invoked(SkipTaskName, taskId);
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(_runCancellationToken, cancellationToken);
            cancellationToken = linked.Token;
            await _transition.WaitAsync(cancellationToken);
            try
            {
                PlanTask? task = Tasks.FirstOrDefault(t => t.Id == taskId);
                if (task is null || task.Status != PlanTaskStatus.Failed) return "Rejected: only Failed tasks can be skipped.";
                lock (_lock) { if (_states[taskId].Running) return "Rejected: task is running."; _states[taskId].Running = true; }
                try
                {
                    await _workspace.DiscardTaskAsync(task, cancellationToken);
                    await SetStatusAsync(task, PlanTaskStatus.Skipped, cancellationToken);
                    await _workspace.CommitPlanAsync($"{task.Id}: skipped", cancellationToken);
                    return $"Skipped {taskId}: {reason}";
                }
                finally { lock (_lock) _states[taskId].Running = false; }
            }
            finally { _transition.Release(); }
        }

        public async Task<string> AskUserAsync(string question, string[]? choices = null, bool allowFreeform = true, CancellationToken cancellationToken = default)
        {
            Invoked(PlannerInteractionTools.AskUserName, question);
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(_runCancellationToken, cancellationToken);
            return await _interaction.AskUserAsync(new PlannerQuestion(question, choices ?? [], allowFreeform || choices is not { Length: > 0 }), linked.Token);
        }

        public string StopRun(string reason)
        {
            Invoked(StopRunName, reason);
            _runCancellationToken.ThrowIfCancellationRequested();
            lock (_lock) _completion = new(RunState.Stopped, reason);
            return "Run stopped: " + reason;
        }

        public async Task<string> CompleteRunAsync(string summary, CancellationToken cancellationToken = default)
        {
            Invoked(CompleteRunName, summary);
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(_runCancellationToken, cancellationToken);
            cancellationToken = linked.Token;
            await _transition.WaitAsync(cancellationToken);
            try
            {
                const string notReady = "Rejected: every task must be Done or Skipped and no agent may be running or awaiting review.";
                bool Unfinished() => Tasks.Any(t => t.Status is not (PlanTaskStatus.Done or PlanTaskStatus.Skipped)) || _states.Values.Any(s => s.Running || s.PendingReport is not null);
                lock (_lock)
                {
                    if (Unfinished()) return notReady;
                }

                IReadOnlyList<string> changes;
                try { changes = await _workspace.UnprotectedOutstandingChangesAsync(cancellationToken); }
                catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    return "Rejected: could not inspect the run worktree: " + Truncate(((ex as GitException)?.Output ?? ex.Message).Trim(), _options.MaxCommandOutputChars);
                }
                if (changes.Count > 0)
                    return $"Rejected: the run worktree has uncommitted changes: {Truncate(string.Join(", ", changes), _options.MaxCommandOutputChars)}. Resolve, commit or discard them before completing.";

                lock (_lock)
                {
                    if (Unfinished()) return notReady;
                    _completion = new(RunState.Completed, summary);
                    return "Run completed.";
                }
            }
            finally { _transition.Release(); }
        }

        public RunCompletion? TakeCompletion() { lock (_lock) { RunCompletion? result = _completion; _completion = null; return result; } }
        public void BeginFeedbackRound() { lock (_lock) { _feedbackRound = true; _completion = null; } }

        private void Invoked(string name, string? detail)
        {
            string summary = detail ?? string.Empty;
            _onInvoked?.Invoke(name, summary.Length > 160 ? summary[..160] + "…" : summary);
        }

        private async Task SetStatusAsync(PlanTask task, PlanTaskStatus status, CancellationToken cancellationToken)
        {
            if (task.Status == status) return;
            await _workspace.SetStatusAsync(task.Id, status, cancellationToken);
            _interaction.OnTaskStatusChanged(task.Id, status);
        }

        private static string Truncate(string text, int limit)
        {
            limit = Math.Max(0, limit);
            if (text.Length <= limit) return text;
            int length = limit;
            if (length > 0 && char.IsHighSurrogate(text[length - 1]) && char.IsLowSurrogate(text[length])) length--;
            return $"{text[..length]}\u2026 (truncated {text.Length - length} characters)";
        }

        internal static string FormatReport(TaskReport report)
        {
            StringBuilder result = new();
            result.AppendLine($"### {report.TaskId}: {(report.Completed ? "completed" : "not completed")}");
            result.AppendLine(report.Summary);
            result.AppendLine("Commands:");
            foreach (CommandReport command in report.Commands) result.AppendLine($"- {command.Command}: {command.Outcome}");
            result.AppendLine("Files: " + (report.FilesChanged.Count == 0 ? "None" : string.Join(", ", report.FilesChanged)));
            result.AppendLine("Open questions: " + (report.OpenQuestions.Count == 0 ? "None" : string.Join("; ", report.OpenQuestions)));
            if (!string.IsNullOrWhiteSpace(report.Notes)) result.AppendLine("Notes: " + report.Notes);
            if (!report.Completed) result.AppendLine("No report is awaiting review; this task remains InProgress and may be re-spawned without consuming an attempt.");
            return result.ToString().TrimEnd();
        }
    }
}
