using System.IO;
using CodeAssistant.Lib.Models;

namespace CodeAssistant.Lib.Implementation
{
    /// <summary>Identifies the repository and plan to implement.</summary>
    public sealed record ImplementationRequest
    {
        private const string PlanFileSuffix = ".plan.md";

        /// <summary>Absolute path to the root of the git repository.</summary>
        public required string RepositoryRoot { get; init; }

        /// <summary>Absolute path to the plan markdown file in the central Plans folder.</summary>
        public required string PlanMarkdownPath { get; init; }

        /// <summary>The plan identifier, derived from the markdown file name.</summary>
        public string PlanId
        {
            get
            {
                var fileName = Path.GetFileName(PlanMarkdownPath);
                return fileName.EndsWith(PlanFileSuffix, StringComparison.OrdinalIgnoreCase)
                    ? fileName[..^PlanFileSuffix.Length]
                    : fileName;
            }
        }

        /// <summary>The name of the repository root folder.</summary>
        public string RepositoryName => Path.GetFileName(Path.TrimEndingDirectorySeparator(RepositoryRoot));
    }

    public enum AgentRole
    {
        Orchestrator,
        Implementer,
        Reviewer,
        Reporter,
    }

    public sealed record AgentInfo(string Id, AgentRole Role, IReadOnlyList<string> TaskIds, string Model, string ReasoningEffort, string? WorktreePath = null);

    public sealed record CommandReport(string Command, string Outcome);

    public sealed record TaskReport(
        string TaskId,
        bool Completed,
        string Summary,
        IReadOnlyList<CommandReport> Commands,
        IReadOnlyList<string> FilesChanged,
        IReadOnlyList<string> OpenQuestions,
        string? Notes);

    public enum ReviewVerdict
    {
        Approve,
        Reject,
    }

    public sealed record ReviewReport(string TaskId, ReviewVerdict Verdict, IReadOnlyList<string> Findings, string Verification);

    public enum RunState
    {
        Preparing,
        Running,
        AwaitingFinalReview,
        Merging,
        Completed,
        Stopped,
        MergeFailed,
    }

    /// <summary>A reporter's code review. <paramref name="Verdict"/> is <c>acceptable</c> or <c>needs_changes</c>.</summary>
    public sealed record RunReport(string Verdict, string Markdown, string FilePath);

    public sealed record RunReview(
        string Summary,
        string DiffStat,
        FeaturePlan Plan,
        string Branch,
        string WorktreePath,
        Func<CancellationToken, Task<RunReport>>? GenerateReportAsync = null);

    public sealed record ImplementationResult(RunState Outcome, string Message, string Branch, string WorktreePath);

    /// <summary>A task's own git worktree. <paramref name="BaseCommit"/> is where the task branch meets the run branch.</summary>
    public sealed record TaskWorktree(string TaskId, string Path, string Branch, string BaseCommit);

    /// <summary>Outcome of integrating a task into the run branch. On a conflict, <paramref name="Commit"/> is null and the run branch is merged into the task worktree.</summary>
    public sealed record TaskIntegrationResult(bool Succeeded, string? Commit, IReadOnlyList<string> ConflictedFiles, string Output = "");
}

