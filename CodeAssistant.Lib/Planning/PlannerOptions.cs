namespace CodeAssistant.Lib.Planning
{
    public class PlannerOptions
    {
        /// <summary>Root of the repository the planner may read. Nothing outside it is accessible. Null gives read access to the whole file system through absolute paths.</summary>
        public string? RepositoryRoot { get; set; } = Environment.CurrentDirectory;

        /// <summary>Model requested from the LLM provider. Provider default when null.</summary>
        public string? Model { get; set; }

        /// <summary>Reasoning effort requested from the model (e.g. "low", "medium", "high"). Provider default when null.</summary>
        public string? ReasoningEffort { get; set; }

        /// <summary>Root for approved plans, grouped by repository name. Not bound from configuration.</summary>
        public string PlansRoot { get; set; } = Path.Combine(AppContext.BaseDirectory, "Plans");

        /// <summary>Directory names hidden from the planner's tools, at any depth.</summary>
        public IList<string> ExcludedDirectories { get; set; } = ["bin", "obj", ".git", ".vs", "node_modules"];

        public int MaxReadLines { get; set; } = 500;

        public int MaxFileBytes { get; set; } = 1024 * 1024;

        public int MaxSearchResults { get; set; } = 100;

        /// <summary>Number of reminders sent when the agent ends a turn without declaring the current phase complete (or submitting the plan).</summary>
        public int MaxCompletionReminders { get; set; } = 2;

        public TimeSpan RegexTimeout { get; set; } = TimeSpan.FromSeconds(2);

        internal string GetPlansDirectory(string planRepositoryRoot)
        {
            string root = GitRepository.FindRoot(planRepositoryRoot) ?? Path.GetFullPath(planRepositoryRoot);
            string repoName = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
            if (string.IsNullOrWhiteSpace(repoName) || repoName is "." or ".."
                || repoName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || repoName.Contains(Path.DirectorySeparatorChar) || repoName.Contains(Path.AltDirectorySeparatorChar))
            {
                throw new InvalidOperationException($"Repository root '{root}' has an empty or unsafe name.");
            }

            return Path.Combine(Path.GetFullPath(PlansRoot), repoName);
        }
    }
}
