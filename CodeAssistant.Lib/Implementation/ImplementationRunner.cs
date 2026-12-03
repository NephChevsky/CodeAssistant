using System.Text.Json;
using CodeAssistant.Lib.Agents;
using CodeAssistant.Lib.Models;
using CodeAssistant.Lib.Planning;
using CodeAssistant.Lib.Prompts;
using CodeAssistant.Lib.Tools;
using LLMLib;
using Microsoft.Extensions.AI;

namespace CodeAssistant.Lib.Implementation
{
    public sealed class ImplementationRunner(ILLMService llm, ImplementationOptions options, PlannerOptions plannerOptions, PromptLibrary promptLibrary) : IImplementationRunner
    {
        public async Task<ImplementationResult> RunAsync(ImplementationRequest request, IImplementationInteraction interaction, CancellationToken cancellationToken)
        {
            interaction.OnStateChanged(RunState.Preparing);
            GitClient git = new(options.GitEnvironment);
            ImplementationWorkspace workspace = await ImplementationWorkspace.OpenAsync(request, options, git, cancellationToken);
            RunCostTracker costs = new(interaction.OnUsage, DateTimeOffset.UtcNow);
            workspace.AttachRunCosts(costs.Snapshot);
            ImplementationRunOutcome outcome = ImplementationRunOutcome.Failed;
            bool merged = false;
            try
            {
                ImplementationResult result = await OrchestrateAsync(request, interaction, git, workspace, costs, cancellationToken);
                (outcome, merged) = result.Outcome switch
                {
                    RunState.Completed => (ImplementationRunOutcome.Completed, true),
                    RunState.Stopped => (ImplementationRunOutcome.Stopped, false),
                    RunState.MergeFailed => (ImplementationRunOutcome.MergeFailed, false),
                    _ => (ImplementationRunOutcome.Failed, false),
                };
                return result;
            }
            catch (OperationCanceledException)
            {
                outcome = ImplementationRunOutcome.Cancelled;
                throw;
            }
            finally
            {
                // After a merge the worktree may be gone; every other exit keeps its costs uncommitted in the worktree.
                if (!merged)
                    await SaveCostsBestEffortAsync(workspace, costs, outcome);
            }
        }

        private static async Task SaveCostsBestEffortAsync(ImplementationWorkspace workspace, RunCostTracker costs, ImplementationRunOutcome outcome)
        {
            costs.SetOutcome(outcome);
            try { await workspace.SaveCostsAsync(CancellationToken.None); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        }

        private async Task<ImplementationResult> OrchestrateAsync(ImplementationRequest request, IImplementationInteraction interaction, GitClient git,
            ImplementationWorkspace workspace, RunCostTracker costs, CancellationToken cancellationToken)
        {
            foreach (PlanTask task in workspace.Plan.Phases.SelectMany(phase => phase.Tasks))
                interaction.OnTaskStatusChanged(task.Id, task.Status);

            ImplementationPrompts prompts = new(promptLibrary);
            SubAgentRunner runner = new(llm, options, plannerOptions, prompts, workspace, git, interaction, costs);
            AgentConversation? conversation = null;
            void Invoked(string name, string detail)
            {
                conversation!.Flush();
                interaction.OnToolInvoked("orchestrator", name, detail);
            }
            OrchestratorTools orchestratorTools = new(workspace, runner, interaction, options, Invoked, cancellationToken);
            RepositorySandbox sandbox = new(workspace.WorktreePath, plannerOptions.ExcludedDirectories);
            List<AIFunction> tools = [.. ReadOnlyRepositoryTools.Create(sandbox, plannerOptions, Invoked), .. orchestratorTools.CreateFunctions()];
            await using ILLMSession session = await llm.CreateSessionAsync(new LLMSessionOptions
            {
                SystemMessage = prompts.OrchestratorSystem(), Model = options.OrchestratorModel,
                ReasoningEffort = options.OrchestratorReasoningEffort, Tools = tools,
            }, cancellationToken);
            conversation = new AgentConversation(session, text => interaction.OnAgentMessage("orchestrator", text), (_, cost) => costs.Update("orchestrator", cost),
            text => interaction.OnAgentReasoning("orchestrator", text), name => interaction.OnAgentToolStarted("orchestrator", name));
            string summary = "Orchestrator did not complete.";
            AgentInfo orchestratorInfo = new("orchestrator", AgentRole.Orchestrator, [], options.OrchestratorModel, options.OrchestratorReasoningEffort);
            costs.Register(orchestratorInfo);
            costs.AttachSession("orchestrator", session.SessionId);
            interaction.OnAgentStarted(orchestratorInfo);
            try
            {
                interaction.OnStateChanged(RunState.Running);
                string resumeNote = string.Empty;
                if (workspace.IsResumed)
                {
                    PlanTask[] remaining = workspace.Plan.Phases.SelectMany(p => p.Tasks).Where(t => t.Status is not (PlanTaskStatus.Done or PlanTaskStatus.Skipped)).ToArray();
                    string[] kept = remaining.Where(t => workspace.HasTaskWorktree(t.Id)).Select(t => t.Id).ToArray();
                    resumeNote = "This run resumes an existing worktree. Remaining tasks: " + string.Join(", ", remaining.Select(t => t.Id)) + ". Done and Skipped tasks are kept.";
                    if (kept.Length > 0)
                        resumeNote += " The task worktrees of " + string.Join(", ", kept) + " are kept with their partial work; re-spawned implementers continue from it.";
                }
                string prompt = prompts.OrchestratorStart(workspace.Plan.Title, request.RepositoryName, workspace.WorktreePath, FeaturePlanJson.SerializeForAgent(workspace.Plan), resumeNote);
                while (true)
                {
                    RunCompletion completion = await conversation.AwaitCompletionAsync(prompt, orchestratorTools.TakeCompletion, prompts.OrchestratorReminder(), options.MaxCompletionReminders, cancellationToken);
                    summary = completion.Summary;
                    if (completion.Outcome == RunState.Stopped)
                        return new ImplementationResult(RunState.Stopped, completion.Summary, workspace.Branch, workspace.WorktreePath);

                    interaction.OnStateChanged(RunState.AwaitingFinalReview);
                    string diffStat = await workspace.DiffStatAsync(cancellationToken);
                    string outstanding = await workspace.OutstandingChangesAsync(cancellationToken);
                    if (outstanding.Length > 0)
                        diffStat += "\nUncommitted changes in the worktree (not included in the merge):\n" + outstanding;
                    string runSummary = completion.Summary;
                    async Task<RunReport> GenerateReportAsync(CancellationToken reportToken)
                    {
                        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, reportToken);
                        return await runner.RunReporterAsync(runSummary, diffStat, linked.Token);
                    }
                    PlanReview review = await interaction.ReviewRunAsync(new RunReview(completion.Summary, diffStat, workspace.Plan, workspace.Branch, workspace.WorktreePath, GenerateReportAsync), cancellationToken);
                    if (!review.Approved)
                    {
                        orchestratorTools.BeginFeedbackRound();
                        interaction.OnStateChanged(RunState.Running);
                        prompt = prompts.OrchestratorFinalFeedback(string.IsNullOrWhiteSpace(review.Feedback) ? "Improve it." : review.Feedback);
                        continue;
                    }

                    interaction.OnStateChanged(RunState.Merging);
                    costs.SetOutcome(ImplementationRunOutcome.Completed);
                    await workspace.SaveCostsAsync(cancellationToken);
                    await workspace.CommitPlanAsync("Finalize plan statuses", cancellationToken);
                    string? targetBranch = await git.GetCurrentBranchAsync(workspace.RepositoryRoot);
                    MergeResult merge = await workspace.MergeAsync(cancellationToken);
                    return merge.Succeeded
                        ? new ImplementationResult(RunState.Completed, $"Merged into {targetBranch}\n{merge.Output}", workspace.Branch, workspace.WorktreePath)
                        : new ImplementationResult(RunState.MergeFailed, merge.Output, workspace.Branch, workspace.WorktreePath);
                }
            }
            finally { interaction.OnAgentFinished("orchestrator", summary); }
        }
    }
}
