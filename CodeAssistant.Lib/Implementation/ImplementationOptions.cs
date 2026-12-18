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

        /// <summary>Maximum simultaneously active server-owned runs. Defaults to 4.</summary>
        public int MaxActiveRuns { get; set; } = 4;

        /// <summary>Maximum retained finished runs. Defaults to 20.</summary>
        public int MaxFinishedRuns { get; set; } = 20;

        /// <summary>Replay event limit and live send queue capacity. Defaults to 10,000.
        /// At least two events are required; room is reserved for failure state and termination.
        /// If critical events exhaust the budget the run is cancelled safely.
        /// When the send queue is full, live events are dropped without blocking and can be recovered from replay if retained.</summary>
        public int MaxRunEvents { get; set; } = 10_000;

        /// <summary>Maximum retained free-text prefix per event field. Defaults to 16,000 characters; a truncation marker is appended.</summary>
        public int MaxEventTextChars { get; set; } = 16_000;

        /// <summary>Maximum total retained event payload string characters. Defaults to 8,000,000.
        /// Must be large enough for the reserved failure state and termination message.</summary>
        public int MaxRunEventTextChars { get; set; } = 8_000_000;

        /// <summary>Maximum characters of a branch comparison patch. Defaults to 5,000,000; longer patches are cut at a file boundary.</summary>
        public int MaxComparePatchChars { get; set; } = 5_000_000;

        /// <summary>MCP servers given to implementation-run agent sessions by repository and role. Validated at startup. Empty by default.</summary>
        public IList<McpServerOptions> McpServers { get; set; } = [];

        public string BranchPrefix { get; set; } = "codeassistant/";

        public string ReportModel { get; set; } = "claude-opus-5.5";

        public string ReportReasoningEffort { get; set; } = "high";

        public string ReportsDirectory { get; set; } = Path.Combine(AppContext.BaseDirectory, "Reports");

        /// <summary>Path of the CodeAssistant repository the reporter may read; null when unavailable.</summary>
        public string? CodeAssistantRepositoryPath { get; set; }

        /// <summary>Maximum size of a session log file the reporter may read. Defaults to 64 MB.</summary>
        public long MaxSessionLogFileBytes { get; set; } = 64L * 1024 * 1024;

        /// <summary>Extra environment variables for every git process the library starts.
        /// Null in production; set by tests; not bound from configuration.</summary>
        internal IReadOnlyDictionary<string, string>? GitEnvironment { get; set; }

        /// <summary>Executable used by run_command. Always pwsh in production; tests override it; not bound from configuration.</summary>
        internal string CommandShell { get; set; } = Tools.CommandRunner.DefaultShell;
    }
}
