namespace CodeAssistant.Lib.Models
{
    public class FeatureRequest
    {
        public string Description { get; set; } = string.Empty;

        /// <summary>Repository the planner may read for this request. Falls back to <c>PlannerOptions.RepositoryRoot</c> when null.</summary>
        public string? RepositoryRoot { get; set; }

        /// <summary>
        /// When true, <see cref="RepositoryRoot"/> is a folder containing several git repositories: the agent produces one plan per affected repository,
        /// each saved in its own repository.
        /// </summary>
        public bool MultiRepository { get; set; }

        /// <summary>Falls back to <c>PlannerOptions.Model</c> when null.</summary>
        public string? Model { get; set; }

        /// <summary>Falls back to <c>PlannerOptions.ReasoningEffort</c> when null.</summary>
        public string? ReasoningEffort { get; set; }
    }

    public sealed record PlannerQuestion(string Question, IReadOnlyList<string> Choices, bool AllowFreeform);

    /// <summary>User verdict on a phase summary or a submitted plan. <see cref="Feedback"/> is required when not approved.</summary>
    public sealed record PlanReview(bool Approved, string? Feedback = null);

    /// <summary>A saved plan. <see cref="CommitHash"/> is the short hash of the commit that added the plan files;
    /// <see cref="CommitError"/> explains why they were not committed. After planning exactly one of them is set.</summary>
    public sealed record PlanFile(FeaturePlan Plan, string MarkdownPath, string JsonPath, string? CommitHash = null, string? CommitError = null);

    public sealed record FeaturePlanResult(IReadOnlyList<PlanFile> Plans, string SessionId);

    public enum PlanningPhase
    {
        Discovery,
        Alignment,
        Design,
        Refinement,
        Completed,
    }
}
