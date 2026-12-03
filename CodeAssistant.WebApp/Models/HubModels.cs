using CodeAssistant.Lib.Models;

namespace CodeAssistant.WebApp.Models
{
    public sealed record ChatSettings(bool ProductionMode, string? Model, string? ReasoningEffort);

    public sealed record PlanSettings(string Description, string RepositoryRoot, string? Model, string? ReasoningEffort);

    public sealed record ImplementationSettings(string Repository, string FileName);

    public sealed record BranchListResult(string Repository, IReadOnlyList<string> Branches, string? CurrentBranch);

    public sealed record RunBranches(string Repository, string? SourceBranch, string Branch, bool BranchExists);

    public enum ChatChunkKind
    {
        Text,
        Tool,
        Usage,
        Reasoning,
        ToolStarted,
    }

    /// <summary>A piece of a streamed chat reply: assistant text, a tool call summary (<see cref="ToolName"/> set), a usage update with empty text and costs in US dollars, model reasoning text, or a tool start (empty text, <see cref="ToolName"/> set).</summary>
    public sealed record ChatChunk(ChatChunkKind Kind, string Text, string? ToolName = null, decimal? ResponseCost = null, decimal? SessionCost = null);

    public sealed record PendingQuestion(string Id, string Question, IReadOnlyList<string> Choices, bool AllowFreeform);

    public sealed record SavedPlan(string MarkdownPath, string JsonPath, string? CommitHash = null, string? CommitError = null);

    public sealed record RepositoryInfo(string Name, string Path);

    /// <summary>A saved plan: <see cref="FileName"/> is the .plan.md file name, <see cref="Date"/> is yyyy-MM-dd from its yyyyMMdd- prefix, and <see cref="HasTasks"/> is false when the .plan.json is missing or invalid. <see cref="Finished"/> is true when the plan has at least one task, every task is Done or Skipped, and it is not in a worktree.</summary>
    public sealed record PlanSummary(string FileName, string Title, string? Date, int TaskCount, int DoneCount, bool HasTasks, bool InWorktree = false, decimal? TotalCost = null, bool Finished = false);

    public sealed record RunSummary(string? RunId, string PlanId, string Repository, string PlanFileName, string Title, string State, DateTimeOffset? StartedAt, decimal Cost, int TaskCount, int DoneCount, bool Active, bool Resumable);

    public sealed record RunEvent(long Seq, string Type, object? Data);

    /// <summary><see cref="ReportGenerating"/> is true while a run report is being generated (final review actions are blocked).</summary>
    public sealed record RunSnapshot(RunSummary Summary, IReadOnlyList<RunEvent> Events, bool ReportGenerating = false);

    public sealed record RepositoryPlans(string Name, string Path, IReadOnlyList<PlanSummary> Plans);

    /// <summary>A saved plan's markdown and tasks; <see cref="Plan"/> is null when the .plan.json is missing or unreadable, and <see cref="PlanError"/> then says why.</summary>
    public sealed record PlanDocument(string Repository, string FileName, string Markdown, FeaturePlan? Plan, string? PlanError, string? WorktreePath = null);
}
