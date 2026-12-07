using System.Globalization;
using System.Text.Json;
using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using CodeAssistant.WebApp.Models;

namespace CodeAssistant.WebApp.Services
{
    /// <summary>Lists and reads the plans saved in Plans/*.plan.md (with their sibling .plan.json) by the git repositories under DevFolder.</summary>
    public sealed class PlanLibrary
    {
        private const string PlansFolder = "Plans";
        private const string MarkdownExtension = ".plan.md";
        private const string MarkdownTitlePrefix = "# Plan: ";

        private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        private readonly Func<string?> _devFolder;
        private readonly string? _worktreesRoot;

        public PlanLibrary(IConfiguration configuration, ImplementationOptions options)
        {
            _devFolder = () => configuration["DevFolder"];
            _worktreesRoot = options.WorktreesRoot;
        }

        internal PlanLibrary(string? devFolder, string? worktreesRoot = null)
        {
            _devFolder = () => devFolder;
            _worktreesRoot = worktreesRoot;
        }

        /// <summary>Git repositories directly under the configured DevFolder (empty when it is not set or does not exist).</summary>
        public IReadOnlyList<RepositoryInfo> GetRepositories()
        {
            string? devFolder = _devFolder();
            if (string.IsNullOrWhiteSpace(devFolder) || !Directory.Exists(devFolder))
            {
                return [];
            }

            return new DirectoryInfo(devFolder).EnumerateDirectories()
                .Where(d => Path.Exists(Path.Combine(d.FullName, ".git")))
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .Select(d => new RepositoryInfo(d.Name, d.FullName))
                .ToList();
        }

        /// <summary>Saved plans of every repository that has some, newest first; a plan whose .plan.json is missing or invalid is listed without tasks.</summary>
        public IReadOnlyList<RepositoryPlans> ListPlans()
        {
            List<RepositoryPlans> result = [];
            foreach (RepositoryInfo repository in GetRepositories())
            {
                string plansDir = Path.Combine(repository.Path, PlansFolder);
                List<PlanSummary> plans;
                try
                {
                    if (!Directory.Exists(plansDir))
                    {
                        continue;
                    }

                    plans = Directory.EnumerateFiles(plansDir, "*" + MarkdownExtension, SearchOption.TopDirectoryOnly)
                        .Where(f => f.EndsWith(MarkdownExtension, StringComparison.OrdinalIgnoreCase))
                        .Select(f => Summarize(f, repository.Name))
                        .OrderByDescending(p => p.FileName, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                if (plans.Count > 0)
                {
                    result.Add(new RepositoryPlans(repository.Name, repository.Path, plans));
                }
            }

            return result;
        }

        /// <summary>Reads a saved plan. Only a repository listed by <see cref="GetRepositories"/> and a bare .plan.md file name of its Plans folder are accepted.</summary>
        /// <exception cref="ArgumentException">The repository is unknown or the file name is not a bare .plan.md file name.</exception>
        /// <exception cref="FileNotFoundException">The plan does not exist.</exception>
        public PlanDocument GetPlan(string repository, string fileName)
        {
            RepositoryInfo repo = GetRepositories().FirstOrDefault(r => string.Equals(r.Name, repository, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException("Unknown repository.");

            if (string.IsNullOrWhiteSpace(fileName)
                || fileName != Path.GetFileName(fileName)
                || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || !fileName.EndsWith(MarkdownExtension, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Invalid plan file name.");
            }

            string plansDir = Path.GetFullPath(Path.Combine(repo.Path, PlansFolder));
            string path = Path.GetFullPath(Path.Combine(plansDir, fileName));
            if (!string.Equals(Path.GetDirectoryName(path), plansDir, PathComparison))
            {
                throw new ArgumentException("Invalid plan file name.");
            }

            if (!File.Exists(path))
            {
                throw new FileNotFoundException("Plan not found.", fileName);
            }

            string markdown = File.ReadAllText(path);
            FeaturePlan? plan = LoadPlan(path, repo.Name, out string? error, out string? worktreePath);
            return new PlanDocument(repo.Name, Path.GetFileName(path), markdown, plan, error, worktreePath);
        }

        private PlanSummary Summarize(string markdownPath, string repositoryName)
        {
            string fileName = Path.GetFileName(markdownPath);
            FeaturePlan? plan = LoadPlan(markdownPath, repositoryName, out _, out string? worktreePath);
            string title = !string.IsNullOrWhiteSpace(plan?.Title) ? plan.Title : ReadMarkdownTitle(markdownPath) ?? fileName[..^MarkdownExtension.Length];
            List<PlanTask> tasks = plan?.Phases.SelectMany(p => p.Tasks).ToList() ?? [];
            return new PlanSummary(fileName, title, ParseDate(fileName), tasks.Count, tasks.Count(t => t.Status == PlanTaskStatus.Done), plan is not null, worktreePath is not null, PlanCosts.Total(plan?.Costs), IsFinished(plan, worktreePath));
        }

        /// <summary>A plan is finished when it has no worktree and every task is Done or Skipped.</summary>
        public static bool IsFinished(FeaturePlan? plan, string? worktreePath)
        {
            if (worktreePath is not null || plan is null)
            {
                return false;
            }

            List<PlanTask> tasks = plan.Phases.SelectMany(p => p.Tasks).ToList();
            return tasks.Count > 0 && tasks.All(t => t.Status is PlanTaskStatus.Done or PlanTaskStatus.Skipped);
        }

        private FeaturePlan? LoadPlan(string markdownPath, string repositoryName, out string? error, out string? worktreePath)
        {
            FeaturePlan? plan = TryLoadWorktreePlan(markdownPath, repositoryName, out worktreePath);
            if (plan is not null)
            {
                error = null;
                return plan;
            }

            worktreePath = null;
            return TryLoadPlan(markdownPath, out error);
        }

        private FeaturePlan? TryLoadWorktreePlan(string markdownPath, string repositoryName, out string? worktreePath)
        {
            worktreePath = null;
            if (string.IsNullOrWhiteSpace(_worktreesRoot))
            {
                return null;
            }

            string fileName = Path.GetFileName(markdownPath);
            string planId = fileName[..^MarkdownExtension.Length];
            string candidatePath = Path.Combine(_worktreesRoot, planId, repositoryName);
            string jsonPath = Path.Combine(candidatePath, PlansFolder, planId + ".plan.json");
            FeaturePlan? plan = TryLoadPlanJson(jsonPath, out _);
            if (plan is not null)
            {
                worktreePath = candidatePath;
            }

            return plan;
        }

        private static FeaturePlan? TryLoadPlan(string markdownPath, out string? error)
        {
            string jsonPath = markdownPath[..^".md".Length] + ".json";
            return TryLoadPlanJson(jsonPath, out error);
        }

        private static FeaturePlan? TryLoadPlanJson(string jsonPath, out string? error)
        {
            if (!File.Exists(jsonPath))
            {
                error = "No task data (missing .plan.json).";
                return null;
            }

            try
            {
                FeaturePlan plan = FeaturePlanJson.Deserialize(File.ReadAllText(jsonPath));
                if (!HasValidTasks(plan))
                {
                    error = "Could not read the .plan.json: its phases or tasks are incomplete.";
                    return null;
                }

                error = null;
                return plan;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                error = $"Could not read the .plan.json: {ex.Message}";
                return null;
            }
        }

        // JSON can set non-nullable lists to null; the client relies on them.
        private static bool HasValidTasks(FeaturePlan plan)
        {
            return plan.Phases is not null && plan.Phases.All(phase => phase?.Tasks is not null && phase.Tasks.All(task =>
                task is not null && task.Files is not null && task.DependsOn is not null && task.ParallelWith is not null && task.AcceptanceCriterionIds is not null));
        }

        private static string? ReadMarkdownTitle(string markdownPath)
        {
            try
            {
                string? firstLine = File.ReadLines(markdownPath).FirstOrDefault();
                if (firstLine is not null && firstLine.StartsWith(MarkdownTitlePrefix, StringComparison.Ordinal))
                {
                    string title = firstLine[MarkdownTitlePrefix.Length..].Trim();
                    return title.Length > 0 ? title : null;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            return null;
        }

        private static string? ParseDate(string fileName)
        {
            return fileName.Length > 9 && fileName[8] == '-'
                && DateTime.TryParseExact(fileName[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date)
                ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : null;
        }
    }
}
