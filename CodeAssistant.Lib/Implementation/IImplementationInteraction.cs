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

        void OnUsage(decimal runCost);

        void OnTaskStatusChanged(string taskId, PlanTaskStatus status);

        Task<string> AskUserAsync(PlannerQuestion question, CancellationToken cancellationToken);

        Task<PlanReview> ReviewRunAsync(RunReview review, CancellationToken cancellationToken);
    }
}
