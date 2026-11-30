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
            GitClient git = new();
            ImplementationWorkspace workspace = await ImplementationWorkspace.OpenAsync(request, options, git, cancellationToken);
            foreach (PlanTask task in workspace.Plan.Phases.SelectMany(phase => phase.Tasks))
                interaction.OnTaskStatusChanged(task.Id, task.Status);

            ImplementationPrompts prompts = new(promptLibrary);
            FileClaims claims = new();
            RunCostTracker costs = new(interaction.OnUsage, DateTimeOffset.Now);
            SubAgentRunner runner = new(llm, options, plannerOptions, prompts, workspace, claims, git, interaction, costs);
            AgentConversation? conversation = null;
            void Invoked(string name, string detail)
            {
                conversation!.Flush();
                interaction.OnToolInvoked("orchestrator", name, detail);
            }
            OrchestratorTools orchestratorTools = new(workspace, claims, runner, interaction, options, Invoked, cancellationToken);
            RepositorySandbox sandbox = new(workspace.WorktreePath, plannerOptions.ExcludedDirectories);
            List<AIFunction> tools = [.. ReadOnlyRepositoryTools.Create(sandbox, plannerOptions, Invoked), .. orchestratorTools.CreateFunctions()];
            await using ILLMSession session = await llm.CreateSessionAsync(new LLMSessionOptions
            {
                SystemMessage = prompts.OrchestratorSystem(), Model = options.OrchestratorModel,
                ReasoningEffort = options.OrchestratorReasoningEffort, Tools = tools,
            }, cancellationToken);
            conversation = new AgentConversation(session, text => interaction.OnAgentMessage("orchestrator", text), (_, cost) => costs.Update("orchestrator", cost));
            string summary = "Orchestrator did not complete.";
            AgentInfo orchestratorInfo = new("orchestrator", AgentRole.Orchestrator, [], options.OrchestratorModel, options.OrchestratorReasoningEffort);
            costs.Register(orchestratorInfo);
            interaction.OnAgentStarted(orchestratorInfo);
            try
            {
                interaction.OnStateChanged(RunState.Running);
                string resumeNote = workspace.IsResumed
                    ? "This run resumes an existing worktree. Remaining tasks: " + string.Join(", ", workspace.Plan.Phases.SelectMany(p => p.Tasks).Where(t => t.Status is not (PlanTaskStatus.Done or PlanTaskStatus.Skipped)).Select(t => t.Id)) + ". Done and Skipped tasks are kept."
                    : string.Empty;
                string prompt = prompts.OrchestratorStart(workspace.Plan.Title, request.RepositoryName, workspace.WorktreePath, FeaturePlanJson.Serialize(workspace.Plan), resumeNote);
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
                    PlanReview review = await interaction.ReviewRunAsync(new RunReview(completion.Summary, diffStat, workspace.Plan, workspace.Branch, workspace.WorktreePath), cancellationToken);
                    if (!review.Approved)
                    {
                        orchestratorTools.BeginFeedbackRound();
                        interaction.OnStateChanged(RunState.Running);
                        prompt = prompts.OrchestratorFinalFeedback(string.IsNullOrWhiteSpace(review.Feedback) ? "Improve it." : review.Feedback);
                        continue;
                    }

                    interaction.OnStateChanged(RunState.Merging);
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
