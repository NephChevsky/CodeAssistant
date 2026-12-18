using LLMLib;

namespace CodeAssistant.Lib.Implementation
{
    /// <summary>An MCP server given to implementation-run agent sessions.</summary>
    public class McpServerOptions
    {
        /// <summary>Unique name; letters, digits, '-' and '_' only.</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>Repository folder names the server applies to, or "*" for all.</summary>
        public List<string> Repositories { get; set; } = [];

        /// <summary>Agent roles that receive the server.</summary>
        public List<AgentRole> Roles { get; set; } = [];

        public LLMMcpServerType Type { get; set; } = LLMMcpServerType.Local;

        public string? Command { get; set; }

        public List<string> Args { get; set; } = [];

        public Dictionary<string, string> Env { get; set; } = [];

        public string? WorkingDirectory { get; set; }

        public string? Url { get; set; }

        public Dictionary<string, string> Headers { get; set; } = [];

        public TimeSpan? Timeout { get; set; }
    }
}
