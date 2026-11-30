using CodeAssistant.Lib.Models;

namespace CodeAssistant.Lib.Implementation
{
    public class AgentModel
    {
        public string Model { get; set; } = string.Empty;

        public string ReasoningEffort { get; set; } = string.Empty;
    }

    public class ImplementationOptions
    {
        public string WorktreesRoot { get; set; } = Path.Combine(AppContext.BaseDirectory, "worktrees");

        public string OrchestratorModel { get; set; } = "claude-opus-5.5";

        public string OrchestratorReasoningEffort { get; set; } = "high";

        public Dictionary<TaskComplexity, AgentModel> ComplexityModels { get; set; } = new()
        {
            [TaskComplexity.Low] = new() { Model = "claude-sonnet-5.5", ReasoningEffort = "medium" },
            [TaskComplexity.Medium] = new() { Model = "claude-sonnet-5.5", ReasoningEffort = "medium" },
            [TaskComplexity.High] = new() { Model = "claude-opus-5.5", ReasoningEffort = "high" },
        };

        public IList<string> AllowedModels { get; set; } = ["claude-sonnet-5.5", "claude-opus-5.5"];

        public IList<string> AllowedReasoningEfforts { get; set; } = ["low", "medium", "high"];

        public int MaxAttemptsPerTask { get; set; } = 3;

        public TimeSpan MaxCommandTimeout { get; set; } = TimeSpan.FromMinutes(10);

        public TimeSpan DefaultCommandTimeout { get; set; } = TimeSpan.FromMinutes(10);

        public int MaxCommandOutputChars { get; set; } = 30_000;

        public int MaxCompletionReminders { get; set; } = 2;

        public string BranchPrefix { get; set; } = "codeassistant/";
    }
}
