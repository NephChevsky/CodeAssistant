using System.Text.Json;
using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using CodeAssistant.Lib.Planning;
using CodeAssistant.WebApp.Hubs;
using CodeAssistant.WebApp.Models;
using Microsoft.AspNetCore.SignalR;

namespace CodeAssistant.WebApp.Services
{
    /// <summary>Owns implementation runs independently of client connections.</summary>
    public sealed class ImplementationRegistry : IAsyncDisposable
    {
        private const string MarkdownSuffix = ".plan.md";
        private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        private readonly object _gate = new();
        private readonly Dictionary<string, (ImplementationRun Run, string RepositoryPath)> _runs = [];
        private readonly IHubContext<AssistantHub> _hub;
        private readonly IImplementationRunner _runner;
        private readonly ImplementationOptions _options;
        private readonly PlannerOptions _plannerOptions;
        private readonly ILoggerFactory _loggerFactory;
        private Task? _disposeTask;
        private readonly List<Task> _evictedDisposals = [];

        public ImplementationRegistry(IHubContext<AssistantHub> hub, IImplementationRunner runner, ImplementationOptions options, PlannerOptions plannerOptions, ILoggerFactory loggerFactory)
        {
            _hub = hub;
            _runner = runner;
            _options = options;
            _plannerOptions = plannerOptions;
            _loggerFactory = loggerFactory;
        }

        public ImplementationRun Start(RepositoryInfo repo, string planFileName, string? sourceBranch = null)
        {
            if (string.IsNullOrWhiteSpace(planFileName) || planFileName.IndexOfAny(['/', '\\']) >= 0
                || planFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || !planFileName.EndsWith(MarkdownSuffix, StringComparison.OrdinalIgnoreCase)
                || planFileName.Length == MarkdownSuffix.Length
                || planFileName[..^MarkdownSuffix.Length] is "." or "..")
                throw new ArgumentException("Invalid plan file name.", nameof(planFileName));

            if (string.IsNullOrWhiteSpace(repo.Name) || repo.Name is "." or ".." || repo.Name.IndexOfAny(['/', '\\']) >= 0
                || repo.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Path.IsPathRooted(repo.Name))
                throw new ArgumentException("Invalid repository name.", nameof(repo));

            ImplementationRequest request = new() { RepositoryRoot = repo.Path, PlanMarkdownPath = Path.Combine(Path.GetFullPath(_plannerOptions.PlansRoot), repo.Name, planFileName) };
            string repositoryPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo.Path));
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposeTask is not null, this);
                EvictFinishedLocked();
                if (_runs.Values.Any(entry => PathComparer.Equals(entry.Run.PlanId, request.PlanId)
                    && PathComparer.Equals(entry.Run.Repository, repo.Name)
                    && PathComparer.Equals(entry.RepositoryPath, repositoryPath)
                    && entry.Run.Summary().Active))
                    throw new InvalidOperationException("A run is already active for this plan");
                int maxActive = Math.Max(0, _options.MaxActiveRuns);
                if (_runs.Values.Count(entry => entry.Run.Summary().Active) >= maxActive)
                    throw new InvalidOperationException($"Too many active runs (max {maxActive})");

                string jsonPath = Path.Combine(Path.GetFullPath(_plannerOptions.PlansRoot), repo.Name, request.PlanId + ".plan.json");
                FeaturePlan plan = FeaturePlanJson.Deserialize(File.ReadAllText(jsonPath));
                List<PlanTask> tasks = plan.Phases.SelectMany(phase => phase.Tasks).ToList();
                ImplementationRun run = new(_hub, _loggerFactory.CreateLogger<ImplementationRun>(), request.PlanId, repo.Name, planFileName, plan.Title, tasks, _options, OnRunFinished, sourceBranch, _options.BranchPrefix + request.PlanId);
                _runs.Add(run.RunId, (run, repositoryPath));
                run.Start(_runner, request);
                return run;
            }
        }

        /// <summary>Lists active runs first, then finished runs, newest first. Disk-only worktrees use central plan data and the stopped state.</summary>
        public IReadOnlyList<RunSummary> List()
        {
            lock (_gate)
            {
                List<RunSummary> summaries = _runs.Values.Select(entry => entry.Run.Summary())
                    .OrderByDescending(summary => summary.Active)
                    .ThenByDescending(summary => summary.StartedAt)
                    .ToList();

                foreach (string planDirectory in Directories(_options.WorktreesRoot))
                {
                    string planId = Path.GetFileName(planDirectory);
                    foreach (string repositoryDirectory in Directories(planDirectory))
                    {
                        string repository = Path.GetFileName(repositoryDirectory);
                        if (repository.StartsWith('.')) continue;
                        List<int> matching = Enumerable.Range(0, summaries.Count).Where(index =>
                            PathComparer.Equals(summaries[index].PlanId, planId)
                            && PathComparer.Equals(summaries[index].Repository, repository)).ToList();
                        if (matching.Any(index => summaries[index].Active)) continue;
                        if (matching.Count > 0)
                        {
                            int index = matching[0];
                            summaries[index] = summaries[index] with { Resumable = true };
                            continue;
                        }

                        string jsonPath = Path.Combine(Path.GetFullPath(_plannerOptions.PlansRoot), repository, planId + ".plan.json");
                        FeaturePlan? plan = TryLoadPlan(jsonPath);
                        if (plan is null) continue;
                        List<PlanTask> tasks = plan.Phases.SelectMany(phase => phase.Tasks).ToList();
                        summaries.Add(new RunSummary(null, planId, repository, planId + MarkdownSuffix, plan.Title,
                            "stopped", null, 0, tasks.Count, tasks.Count(task => task.Status == PlanTaskStatus.Done), false, true));
                    }
                }
                return summaries;
            }
        }

        private void OnRunFinished(ImplementationRun run)
        {
            lock (_gate) EvictFinishedLocked();
        }

        private void EvictFinishedLocked()
        {
            foreach (Task task in _evictedDisposals.Where(task => task.IsCompleted))
                if (task.IsFaulted) _loggerFactory.CreateLogger<ImplementationRegistry>().LogError(task.Exception, "Failed to dispose an evicted run.");
            _evictedDisposals.RemoveAll(task => task.IsCompleted);
            var finished = _runs.Values.Where(entry => entry.Run.FinishedAt is not null)
                .OrderBy(entry => entry.Run.FinishedAt).ThenBy(entry => entry.Run.StartedAt).ToArray();
            int excess = finished.Length - Math.Max(0, _options.MaxFinishedRuns);
            foreach (var entry in finished.Take(Math.Max(0, excess)))
            {
                _runs.Remove(entry.Run.RunId);
                _evictedDisposals.Add(entry.Run.DisposeAsync().AsTask());
            }
        }

        private static string[] Directories(string path)
        {
            try { return Directory.GetDirectories(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        }

        private static FeaturePlan? TryLoadPlan(string path)
        {
            try
            {
                FeaturePlan plan = FeaturePlanJson.Deserialize(File.ReadAllText(path));
                if (plan.Phases is null || plan.Title is null || plan.Phases.Any(phase => phase?.Tasks is null
                    || phase.Tasks.Any(task => task is null || string.IsNullOrEmpty(task.Id)))) return null;
                List<PlanTask> tasks = plan.Phases.SelectMany(phase => phase.Tasks).ToList();
                return tasks.Select(task => task.Id).Distinct(StringComparer.Ordinal).Count() == tasks.Count ? plan : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                return null;
            }
        }

        public ImplementationRun? Get(string runId)
        {
            lock (_gate) return _runs.TryGetValue(runId, out var entry) ? entry.Run : null;
        }

        /// <summary>Cancels a run; an unknown ID is a no-op.</summary>
        public async Task CancelAsync(string runId)
        {
            ImplementationRun? run = Get(runId);
            if (run is not null) await run.DisposeAsync();
        }

        public ValueTask DisposeAsync()
        {
            lock (_gate)
            {
                _disposeTask ??= Task.WhenAll(_evictedDisposals.Concat(_runs.Values.Select(entry => entry.Run.DisposeAsync().AsTask())));
                return new ValueTask(_disposeTask);
            }
        }
    }
}
