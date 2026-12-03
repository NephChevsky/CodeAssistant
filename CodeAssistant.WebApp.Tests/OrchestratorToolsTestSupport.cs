using System.Collections.Concurrent;
using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using CodeAssistant.Lib.Tools;
using Xunit;

namespace CodeAssistant.WebApp.Tests;

internal static class OrchestratorToolsTestSupport
{
    internal static PlanTask Task1() => new() { Id = "T1", Title = "One" };
    internal static PlanTask Task2() => new() { Id = "T2", Title = "Two" };

    internal static TaskReport Report(string id) => new(id, true, "implemented", [], [], [], null);

    internal static async Task<(ImplementationWorkspace, OrchestratorTools, FakeRunner)> CreateAsync(ImplementationGitFixture repo)
    {
        var workspace = await repo.OpenAsync();
        var interaction = new RecordingInteraction();
        var runner = new FakeRunner(interaction);
        return (workspace, new OrchestratorTools(workspace, runner, interaction, repo.Options), runner);
    }

    internal sealed class FakeRunner(RecordingInteraction interaction) : ISubAgentRunner
    {
        public RecordingInteraction Interaction { get; } = interaction;
        public ConcurrentQueue<string?> PreviousReviews { get; } = new();
        public ReviewVerdict Verdict { get; set; } = ReviewVerdict.Reject;
        public Func<PlanTask, string?, Task<TaskReport>>? Implement { get; set; }

        public async Task<TaskReport> RunImplementerAsync(IReadOnlyList<PlanTask> tasks, TaskWorktree taskWorktree, string? instructions, string? previousReview, AgentModel model, CancellationToken cancellationToken)
        {
            PlanTask task = Assert.Single(tasks);
            PreviousReviews.Enqueue(previousReview);
            if (Implement is not null) return await Implement(task, previousReview);
            string path = task.Id == "T1" ? "task.txt" : "other.txt";
            await File.WriteAllTextAsync(Path.Combine(taskWorktree.Path, path), task.Id + " change\n", cancellationToken);
            return Report(task.Id) with { FilesChanged = [path] };
        }

        public Task<ReviewReport?> RunReviewerAsync(PlanTask task, TaskWorktree taskWorktree, TaskReport report, AgentModel model, CancellationToken cancellationToken) =>
            Task.FromResult<ReviewReport?>(new(task.Id, Verdict, ["fix the test"], "verified"));

        public Task<RunReport> RunReporterAsync(string summary, string diffStat, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    internal sealed class RecordingInteraction : IImplementationInteraction
    {
        public ConcurrentQueue<(string, PlanTaskStatus)> Statuses { get; } = new();
        public ConcurrentQueue<PlannerQuestion> Questions { get; } = new();
        public void OnStateChanged(RunState state) { }
        public void OnAgentStarted(AgentInfo agent) { }
        public void OnAgentFinished(string agentId, string summary) { }
        public void OnAgentMessage(string agentId, string markdown) { }
        public void OnToolInvoked(string agentId, string toolName, string summary) { }
        public void OnAgentReasoning(string agentId, string text) { }
        public void OnAgentToolStarted(string agentId, string toolName) { }
        public void OnUsage(decimal runCost) { }
        public void OnTaskStatusChanged(string taskId, PlanTaskStatus status) => Statuses.Enqueue((taskId, status));
        public Task<string> AskUserAsync(PlannerQuestion question, CancellationToken cancellationToken) { Questions.Enqueue(question); return Task.FromResult("answer"); }
        public Task<PlanReview> ReviewRunAsync(RunReview review, CancellationToken cancellationToken) => Task.FromResult(new PlanReview(true));
    }
}
