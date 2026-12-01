using CodeAssistant.Lib.Models;

namespace CodeAssistant.Lib.Implementation
{
    internal interface ISubAgentRunner
    {
        Task<TaskReport> RunImplementerAsync(IReadOnlyList<PlanTask> tasks, string? instructions, string? previousReview, AgentModel model, CancellationToken cancellationToken);
        Task<ReviewReport?> RunReviewerAsync(PlanTask task, TaskReport report, AgentModel model, CancellationToken cancellationToken);
        Task<RunReport> RunReporterAsync(string summary, string diffStat, CancellationToken cancellationToken);
    }
}
