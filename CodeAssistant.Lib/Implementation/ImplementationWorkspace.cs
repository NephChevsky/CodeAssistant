using System.Diagnostics;
using System.Text.Json;
using CodeAssistant.Lib.Models;
using CodeAssistant.Lib.Planning;

namespace CodeAssistant.Lib.Implementation
{
    internal sealed class ImplementationWorkspace
    {
        private readonly GitClient _git;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly string _planDirectory;

        private ImplementationWorkspace(string repositoryRoot, string worktreePath, string branch, string baseCommit,
            string planId, FeaturePlan plan, bool isResumed, GitClient git)
        {
            RepositoryRoot = repositoryRoot;
            WorktreePath = worktreePath;
            Branch = branch;
            BaseCommit = baseCommit;
            Plan = plan;
            IsResumed = isResumed;
            _git = git;
            _planDirectory = Path.GetDirectoryName(worktreePath)!;
            PlanJsonRelativePath = $"Plans/{planId}.plan.json";
            ProtectedPaths = Array.AsReadOnly(new[] { $"Plans/{planId}.plan.md", PlanJsonRelativePath });
        }

        public string RepositoryRoot { get; }
        public string WorktreePath { get; }
        public string Branch { get; }
        public string BaseCommit { get; }
        public FeaturePlan Plan { get; }
        public string PlanJsonRelativePath { get; }
        public IReadOnlyCollection<string> ProtectedPaths { get; }
        public bool IsResumed { get; }

        public static async Task<ImplementationWorkspace> OpenAsync(ImplementationRequest request, ImplementationOptions options,
            GitClient git, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(git);
            if (string.IsNullOrWhiteSpace(request.RepositoryRoot) || !Directory.Exists(request.RepositoryRoot) || !GitRepository.IsRoot(request.RepositoryRoot))
                throw new ArgumentException("RepositoryRoot must be the root of a Git repository.", nameof(request));
            if (string.IsNullOrWhiteSpace(request.PlanMarkdownPath) || !request.PlanMarkdownPath.EndsWith(".plan.md", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(request.PlanId) || request.PlanId is "." or "..")
                throw new ArgumentException("PlanMarkdownPath must identify a .plan.md file.", nameof(request));
            if (string.IsNullOrWhiteSpace(options.WorktreesRoot) || options.BranchPrefix is null)
                throw new ArgumentException("WorktreesRoot and BranchPrefix are required.", nameof(options));

            string repositoryRoot = Path.GetFullPath(request.RepositoryRoot);
            string markdownPath = Path.GetFullPath(request.PlanMarkdownPath);
            string jsonPath = markdownPath[..^".md".Length] + ".json";
            if (!File.Exists(markdownPath) || !File.Exists(jsonPath))
                throw new ArgumentException("The plan markdown and its sibling .plan.json must exist.", nameof(request));
            await ReadPlanAsync(jsonPath, cancellationToken);
            string branch = options.BranchPrefix + request.PlanId;
            string worktreePath = Path.GetFullPath(Path.Combine(options.WorktreesRoot, request.PlanId, request.RepositoryName));
            string originalHead = await git.GetHeadAsync(repositoryRoot);
            bool resumed = Directory.Exists(worktreePath);
            if (resumed)
            {
                try
                {
                    string repoCommon = (await GitOutputAsync(repositoryRoot, ["rev-parse", "--path-format=absolute", "--git-common-dir"])).TrimEnd('\r', '\n');
                    string treeCommon = (await GitOutputAsync(worktreePath, ["rev-parse", "--path-format=absolute", "--git-common-dir"])).TrimEnd('\r', '\n');
                    string treeRoot = (await GitOutputAsync(worktreePath, ["rev-parse", "--show-toplevel"])).TrimEnd('\r', '\n');
                    string worktrees = await GitOutputAsync(repositoryRoot, ["worktree", "list", "--porcelain", "-z"]);
                    bool registered = worktrees.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                        .Where(entry => entry.StartsWith("worktree ", StringComparison.Ordinal))
                        .Any(entry => SamePath(entry["worktree ".Length..], worktreePath));
                    if (!registered || !SamePath(repoCommon, treeCommon) || !SamePath(treeRoot, worktreePath) || await git.GetCurrentBranchAsync(worktreePath) != branch)
                        throw new InvalidOperationException($"Existing directory '{worktreePath}' is not the expected worktree and branch of the repository.");
                }
                catch (GitException ex)
                {
                    throw new InvalidOperationException($"Existing directory '{worktreePath}' is not a worktree of the repository: {ex.Output}", ex);
                }
            }
            else
            {
                if (Path.Exists(worktreePath))
                    throw new InvalidOperationException($"Worktree path '{worktreePath}' already exists and is not a directory.");
                Directory.CreateDirectory(Path.GetDirectoryName(worktreePath)!);
                await git.AddWorktreeAsync(repositoryRoot, worktreePath, branch, originalHead);
                string targetPlans = Path.Combine(worktreePath, "Plans");
                Directory.CreateDirectory(targetPlans);
                File.Copy(markdownPath, Path.Combine(targetPlans, $"{request.PlanId}.plan.md"), true);
                File.Copy(jsonPath, Path.Combine(targetPlans, $"{request.PlanId}.plan.json"), true);
                await git.CommitAsync(worktreePath, [$"Plans/{request.PlanId}.plan.md", $"Plans/{request.PlanId}.plan.json"], $"Add plan {request.PlanId}");
            }

            if (!File.Exists(Path.Combine(worktreePath, "Plans", $"{request.PlanId}.plan.md")) || !File.Exists(Path.Combine(worktreePath, "Plans", $"{request.PlanId}.plan.json")))
                throw new InvalidOperationException("The worktree must contain both plan files.");
            FeaturePlan plan = await ReadPlanAsync(Path.Combine(worktreePath, "Plans", $"{request.PlanId}.plan.json"), cancellationToken);
            bool reset = false;
            foreach (PlanTask task in plan.Phases.SelectMany(phase => phase.Tasks))
            {
                if (task.Status != PlanTaskStatus.InProgress) continue;
                task.Status = PlanTaskStatus.Todo;
                reset = true;
            }
            if (reset)
                await File.WriteAllTextAsync(Path.Combine(worktreePath, "Plans", $"{request.PlanId}.plan.json"), FeaturePlanJson.Serialize(plan), cancellationToken);
            string baseCommit = await git.MergeBaseAsync(repositoryRoot, branch, originalHead);
            return new ImplementationWorkspace(repositoryRoot, worktreePath, branch, baseCommit, request.PlanId, plan, resumed, git);
        }

        public async Task SetStatusAsync(string taskId, PlanTaskStatus status, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                PlanTask task = Plan.Phases.SelectMany(phase => phase.Tasks).SingleOrDefault(task => task.Id == taskId)
                    ?? throw new ArgumentException($"Task '{taskId}' does not exist in the plan.", nameof(taskId));
                PlanTaskStatus previous = task.Status;
                task.Status = status;
                try
                {
                    await WritePlanAsync(cancellationToken);
                }
                catch
                {
                    task.Status = previous;
                    throw;
                }
            }
            finally { _gate.Release(); }
        }

        public async Task<string?> CommitTaskAsync(PlanTask task, IReadOnlyCollection<string> files, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(task);
            ArgumentNullException.ThrowIfNull(files);
            await _gate.WaitAsync(cancellationToken);
            try
            {
                return await _git.CommitAsync(WorktreePath, files.Append(PlanJsonRelativePath).Distinct(StringComparer.Ordinal).ToArray(), $"{task.Id}: {task.Title}");
            }
            finally { _gate.Release(); }
        }

        public async Task CommitPlanAsync(string message, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try { await _git.CommitAsync(WorktreePath, [PlanJsonRelativePath], message); }
            finally { _gate.Release(); }
        }

        public async Task<string> DiffStatAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try { return await _git.DiffStatAsync(WorktreePath, BaseCommit, "HEAD"); }
            finally { _gate.Release(); }
        }

        public async Task<string> DiffAsync(IReadOnlyCollection<string>? paths, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try { return await _git.DiffAsync(WorktreePath, paths); }
            finally { _gate.Release(); }
        }

        public async Task RestoreAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try { await _git.RestoreAsync(WorktreePath, paths); }
            finally { _gate.Release(); }
        }

        public async Task<MergeResult> MergeAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                string? currentBranch = await _git.GetCurrentBranchAsync(RepositoryRoot);
                if (currentBranch is null || !await _git.BranchExistsAsync(RepositoryRoot, currentBranch))
                    return new MergeResult(false, "Cannot merge: the original repository does not have a current branch.");

                string originalHead = await _git.GetHeadAsync(RepositoryRoot);
                string mergeBase = await _git.MergeBaseAsync(RepositoryRoot, Branch, originalHead);
                string changed = await GitOutputAsync(RepositoryRoot, ["diff", "--name-only", "--no-renames", "-z", mergeBase, "refs/heads/" + Branch, "--"]);
                string[] paths = changed.Split('\0', StringSplitOptions.RemoveEmptyEntries);
                if (await _git.HasConflictingChangesAsync(RepositoryRoot, paths))
                {
                    string status = await GitOutputAsync(RepositoryRoot, new[] { "status", "--porcelain", "--" }.Concat(paths));
                    return new MergeResult(false, "Cannot merge: the original repository has overlapping uncommitted changes.\n" + status);
                }
                MergeResult result = await _git.MergeNoFfAsync(RepositoryRoot, Branch, $"Implement plan: {Plan.Title}");
                if (!result.Succeeded) return result;
                if (await _git.GetHeadAsync(RepositoryRoot) == originalHead)
                    return new MergeResult(false, "Merge did not create a merge commit.\n" + result.Output);

                await _git.RemoveWorktreeAsync(RepositoryRoot, WorktreePath);
                await _git.DeleteBranchAsync(RepositoryRoot, Branch);
                if (Directory.Exists(_planDirectory) && !Directory.EnumerateFileSystemEntries(_planDirectory).Any())
                    Directory.Delete(_planDirectory);
                return result;
            }
            finally { _gate.Release(); }
        }
        private async Task WritePlanAsync(CancellationToken cancellationToken)
        {
            string path = Path.Combine(WorktreePath, PlanJsonRelativePath);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temporary, FeaturePlanJson.Serialize(Plan), cancellationToken);
                File.Move(temporary, path, true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        private static async Task<FeaturePlan> ReadPlanAsync(string path, CancellationToken cancellationToken)
        {
            try
            {
                FeaturePlan plan = FeaturePlanJson.Deserialize(await File.ReadAllTextAsync(path, cancellationToken));
                if (plan.Phases is null || plan.Phases.Any(phase => phase is null || phase.Tasks is null || phase.Tasks.Any(task => task is null)) || !plan.Phases.Any(phase => phase.Tasks.Count > 0))
                    throw new InvalidOperationException($"Plan '{path}' must contain tasks.");
                return plan;
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"Plan JSON '{path}' is invalid.", ex);
            }
        }

        private static bool SamePath(string a, string b) => string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        private static async Task<string> GitOutputAsync(string dir, IEnumerable<string> arguments)
        {
            var info = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            info.ArgumentList.Add("--literal-pathspecs");
            foreach (string argument in arguments) info.ArgumentList.Add(argument);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Unable to start git.");
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            string output = await stdout, error = await stderr;
            if (process.ExitCode != 0) throw new GitException($"Git exited with code {process.ExitCode}.", output + error);
            return output;
        }
    }
}
