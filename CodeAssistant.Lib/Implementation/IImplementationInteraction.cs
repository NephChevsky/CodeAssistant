using CodeAssistant.Lib.Models;

namespace CodeAssistant.Lib.Implementation
{
    /// <summary>Host-side callbacks for implementation progress and user interaction.</summary>
    public interface IImplementationInteraction
    {
        void OnStateChanged(RunState state);

        void OnAgentStarted(AgentInfo agent);

        void OnAgentFinished(string agentId, string summary);

        void OnAgentMessage(string agentId, string markdown);

        void OnToolInvoked(string agentId, string toolName, string summary);

        /// <summary>Called with a batch of model reasoning text produced by an agent; display-only.</summary>
        /// <param name="agentId">The agent that produced the reasoning ("orchestrator" or a sub-agent id).</param>
        /// <param name="text">The reasoning text since the previous delivery.</param>
        void OnAgentReasoning(string agentId, string text);

        /// <summary>Called when an agent starts a tool call, before the tool finishes; transient status only.</summary>
        /// <param name="agentId">The agent that started the tool.</param>
        /// <param name="toolName">The name of the tool being started.</param>
        void OnAgentToolStarted(string agentId, string toolName);

        void OnUsage(decimal runCost);

        void OnTaskStatusChanged(string taskId, PlanTaskStatus status);

        Task<string> AskUserAsync(PlannerQuestion question, CancellationToken cancellationToken);

        Task<PlanReview> ReviewRunAsync(RunReview review, CancellationToken cancellationToken);
    }
}
