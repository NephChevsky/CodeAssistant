using System.Text.Json;
using CodeAssistant.Lib.Models;
using CodeAssistant.Lib.Planning;

namespace CodeAssistant.Lib.Implementation
{
    internal sealed class ImplementationWorkspace
    {
        private const string TasksFolder = ".tasks";
        private readonly GitClient _git;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly string _planDirectory;
        private Func<ImplementationRunCost>? _runCosts;
        private int _runCostIndex = -1;

        private ImplementationWorkspace(string repositoryRoot, string worktreePath, string branch, string baseCommit,
            string planId, string planJsonPath, FeaturePlan plan, bool isResumed, GitClient git)
        {
            RepositoryRoot = repositoryRoot;
            WorktreePath = worktreePath;
            Branch = branch;
            BaseCommit = baseCommit;
            Plan = plan;
            IsResumed = isResumed;
            _git = git;
            _planDirectory = Path.GetDirectoryName(worktreePath)!;
            RepositoryName = Path.GetFileName(worktreePath);
            PlanId = planId;
            PlanJsonPath = planJsonPath;
        }

        public string RepositoryRoot { get; }
        public string RepositoryName { get; }
        public string WorktreePath { get; }
        public string Branch { get; }
        public string BaseCommit { get; }
        public FeaturePlan Plan { get; }
        public string PlanId { get; }
        public string PlanJsonPath { get; }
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
            RejectLinks(jsonPath);
            await ReadPlanAsync(jsonPath, cancellationToken);
            ValidatePathComponent(request.PlanId, "PlanId");
            ValidatePathComponent(request.RepositoryName, "RepositoryName");
            if (string.Equals(request.RepositoryName, TasksFolder, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"RepositoryName must not be '{TasksFolder}'.");
            string branch = options.BranchPrefix + request.PlanId;
            string worktreesRoot = Path.GetFullPath(options.WorktreesRoot);
            string worktreePath = Path.GetFullPath(Path.Combine(worktreesRoot, request.PlanId, request.RepositoryName));
            RejectLinks(worktreePath);
            Directory.CreateDirectory(worktreesRoot);
            RejectLinks(worktreePath);
            string originalHead = await git.GetHeadAsync(repositoryRoot);
            bool resumed = Directory.Exists(worktreePath);
            if (resumed)
            {
                await ValidateExistingWorktreeAsync(git, repositoryRoot, worktreePath, branch);
            }
            else
            {
                if (Path.Exists(worktreePath))
                    throw new InvalidOperationException($"Worktree path '{worktreePath}' already exists and is not a directory.");
                Directory.CreateDirectory(Path.GetDirectoryName(worktreePath)!);
                await git.AddWorktreeAsync(repositoryRoot, worktreePath, branch, originalHead);
            }

            RejectLinks(jsonPath);
            FeaturePlan plan = await ReadPlanAsync(jsonPath, cancellationToken);
            bool reset = false;
            foreach (PlanTask task in plan.Phases.SelectMany(phase => phase.Tasks))
            {
                if (task.Status != PlanTaskStatus.InProgress) continue;
                task.Status = PlanTaskStatus.Todo;
                reset = true;
            }
            string baseCommit = await git.MergeBaseAsync(repositoryRoot, branch, originalHead);
            var workspace = new ImplementationWorkspace(repositoryRoot, worktreePath, branch, baseCommit, request.PlanId, jsonPath, plan, resumed, git);
            if (reset)
                await workspace.WritePlanAsync(cancellationToken);
            foreach (PlanTask task in plan.Phases.SelectMany(phase => phase.Tasks))
            {
                if (task.Status is not (PlanTaskStatus.Done or PlanTaskStatus.Skipped) || !IsSafeTaskId(task.Id)) continue;
                // Leftovers of finished tasks are disposable; a failed cleanup must not block the resume.
                try { await workspace.DiscardTaskCoreAsync(workspace.TaskWorktreePath(task.Id), workspace.TaskBranch(task.Id)); }
                catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException or InvalidOperationException) { }
            }
            return workspace;
        }

        /// <summary>Appends a run entry to the plan costs; every later plan write replaces it with a fresh snapshot.</summary>
        public void AttachRunCosts(Func<ImplementationRunCost> snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            _gate.Wait();
            try
            {
                PlanCostReport? existing = Plan.Costs;
                List<ImplementationRunCost> runs = [.. existing?.Implementation ?? []];
                runs.Add(snapshot());
                Plan.Costs = new PlanCostReport { Planning = existing?.Planning, Implementation = runs };
                _runCostIndex = runs.Count - 1;
                _runCosts = snapshot;
            }
            finally { _gate.Release(); }
        }

        public async Task SaveCostsAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try { await WritePlanAsync(cancellationToken); }
            finally { _gate.Release(); }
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
                return await _git.CommitAsync(WorktreePath, files, $"{task.Id}: {task.Title}");
            }
            finally { _gate.Release(); }
        }

        public async Task<string> DiffStatAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try { return await _git.DiffStatAsync(WorktreePath, BaseCommit, "HEAD"); }
            finally { _gate.Release(); }
        }

        public async Task<string> OutstandingChangesAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try { return await _git.OutstandingChangesAsync(WorktreePath); }
            finally { _gate.Release(); }
        }

        public async Task<IReadOnlyList<string>> OutstandingChangeListAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try { return await _git.OutstandingChangesAsync(WorktreePath, []); }
            finally { _gate.Release(); }
        }

        public async Task<string> BranchDiffAsync(IReadOnlyCollection<string>? paths, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try { return await _git.BranchDiffAsync(WorktreePath, BaseCommit, "HEAD", paths); }
            finally { _gate.Release(); }
        }

        public string TaskBranch(string taskId)
        {
            ValidateTaskId(taskId);
            return $"{Branch}--{taskId}";
        }

        public string TaskWorktreePath(string taskId)
        {
            ValidateTaskId(taskId);
            return Path.GetFullPath(Path.Combine(_planDirectory, TasksFolder, RepositoryName, taskId));
        }

        public bool HasTaskWorktree(string taskId) => IsSafeTaskId(taskId) && Directory.Exists(TaskWorktreePath(taskId));

        public async Task<TaskWorktree> GetOrCreateTaskWorktreeAsync(PlanTask task, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(task);
            (string path, string branch) = await ResolveTaskAsync(task.Id);
            await _gate.WaitAsync(cancellationToken);
            try
            {
                RejectLinks(path);
                if (Directory.Exists(path))
                {
                    await ValidateExistingWorktreeAsync(_git, RepositoryRoot, path, branch);
                }
                else
                {
                    if (Path.Exists(path))
                        throw new InvalidOperationException($"Task worktree path '{path}' already exists and is not a directory.");
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    RejectLinks(path);
                    // A worktree whose directory was deleted stays registered and blocks a new 'worktree add'.
                    if ((await ListWorktreePathsAsync(_git, RepositoryRoot)).Any(registered => SamePath(registered, path)))
                        await _git.OutputAsync(RepositoryRoot, ["worktree", "prune"]);
                    string runHead = await _git.GetHeadAsync(WorktreePath);
                    await _git.AddWorktreeAsync(RepositoryRoot, path, branch, runHead);
                    RejectLinks(path);
                }
                return new TaskWorktree(task.Id, path, branch, await TaskBaseCommitAsync(path, branch));
            }
            finally { _gate.Release(); }
        }

        public async Task<IReadOnlyList<string>> TaskChangedFilesAsync(PlanTask task, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(task);
            (string path, string branch) = await ResolveTaskAsync(task.Id);
            await _gate.WaitAsync(cancellationToken);
            try
            {
                EnsureTaskWorktreeExists(path);
                return await _git.ChangedFilesAsync(path, await TaskBaseCommitAsync(path, branch), []);
            }
            finally { _gate.Release(); }
        }

        public async Task<string> TaskDiffAsync(PlanTask task, IReadOnlyCollection<string>? paths, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(task);
            (string path, string branch) = await ResolveTaskAsync(task.Id);
            await _gate.WaitAsync(cancellationToken);
            try
            {
                EnsureTaskWorktreeExists(path);
                string baseCommit = await TaskBaseCommitAsync(path, branch);
                IReadOnlyCollection<string> selection = paths is null
                    ? await _git.ChangedFilesAsync(path, baseCommit, [])
                    : paths;
                return await _git.DiffFromAsync(path, baseCommit, selection);
            }
            finally { _gate.Release(); }
        }

        public async Task<TaskIntegrationResult> IntegrateTaskAsync(PlanTask task, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(task);
            (string path, string branch) = await ResolveTaskAsync(task.Id);
            await _gate.WaitAsync(cancellationToken);
            try
            {
                EnsureTaskWorktreeExists(path);
                RejectLinks(path);
                await ValidateExistingWorktreeAsync(_git, RepositoryRoot, path, branch);
                string message = $"{task.Id}: {task.Title}";
                await _git.CommitAllAsync(path, [], message);

                MergeResult squash = await _git.MergeSquashAsync(WorktreePath, branch);
                if (!squash.Succeeded)
                {
                    IReadOnlyList<string> taskConflicts = await _git.MergeNoCommitAsync(path, Branch);
                    string output = squash.Output;
                    if (taskConflicts.Count == 0)
                        output += await HasMergeHeadAsync(path)
                            ? $"\nThe run branch '{Branch}' merged into the task worktree without conflicts; the merge is left uncommitted at {path}."
                            : $"\nThe run branch '{Branch}' could not be merged into the task worktree at {path}.";
                    IReadOnlyList<string> conflicts = taskConflicts.Count > 0 ? taskConflicts : squash.ConflictedFiles ?? [];
                    return new TaskIntegrationResult(false, null, conflicts, output);
                }

                string staged = await _git.OutputAsync(WorktreePath, ["diff", "--cached", "--name-only", "--no-renames", "-z"]);
                string[] files = staged.Split('\0', StringSplitOptions.RemoveEmptyEntries);
                string? sha = await _git.CommitAsync(WorktreePath, files, message);
                string cleanup = string.Empty;
                try { await DiscardTaskCoreAsync(path, branch); }
                catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    cleanup = $"Integrated, but the task worktree '{path}' or branch '{branch}' could not be removed: {(ex as GitException)?.Output ?? ex.Message}";
                }
                return new TaskIntegrationResult(true, sha, [], cleanup);
            }
            finally { _gate.Release(); }
        }

        public async Task DiscardTaskAsync(PlanTask task, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(task);
            (string path, string branch) = await ResolveTaskAsync(task.Id);
            await _gate.WaitAsync(cancellationToken);
            try { await DiscardTaskCoreAsync(path, branch); }
            finally { _gate.Release(); }
        }

        private async Task DiscardTaskCoreAsync(string path, string branch)
        {
            if ((await ListWorktreePathsAsync(_git, RepositoryRoot)).Any(registered => SamePath(registered, path)))
            {
                RejectLinks(path);
                await _git.RemoveWorktreeAsync(RepositoryRoot, path);
            }
            if (await _git.BranchExistsAsync(RepositoryRoot, branch))
                await _git.DeleteBranchAsync(RepositoryRoot, branch);
            DeleteEmptyTaskFolders();
        }

        /// <summary>Removes clean task worktrees and all task branches; returns a note for each worktree kept because of changes.</summary>
        private async Task<string> CleanupTaskWorktreesAsync()
        {
            var kept = new System.Text.StringBuilder();
            string repositoryTasks = Path.Combine(_planDirectory, TasksFolder, RepositoryName);
            try
            {
                foreach (string registered in await ListWorktreePathsAsync(_git, RepositoryRoot))
                {
                    string? parent = Path.GetDirectoryName(Path.GetFullPath(registered));
                    if (parent is null || !SamePath(parent, repositoryTasks)) continue;
                    string path = Path.GetFullPath(registered);
                    try
                    {
                        if (Directory.Exists(path))
                        {
                            RejectLinks(path);
                            string outstanding = await _git.OutstandingChangesAsync(path);
                            if (outstanding.Length > 0)
                            {
                                kept.Append($"\nMerge succeeded; task worktree kept at {path} because of uncommitted changes:\n{outstanding}");
                                continue;
                            }
                        }
                        await _git.RemoveWorktreeAsync(RepositoryRoot, path);
                    }
                    catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        kept.Append($"\nMerge succeeded; task worktree kept at {path} because it could not be removed: {(ex as GitException)?.Output ?? ex.Message}");
                    }
                }
                foreach (string taskBranch in await _git.ListLocalBranchesAsync(RepositoryRoot))
                {
                    if (!taskBranch.StartsWith(Branch + "--", StringComparison.Ordinal)) continue;
                    // A branch still checked out in a kept worktree cannot be deleted and is kept with it.
                    try { await _git.DeleteBranchAsync(RepositoryRoot, taskBranch); }
                    catch (GitException) { }
                }
            }
            catch (GitException) { }
            DeleteEmptyTaskFolders();
            return kept.ToString();
        }

        private void DeleteEmptyTaskFolders()
        {
            string tasksRoot = Path.Combine(_planDirectory, TasksFolder);
            foreach (string directory in new[] { Path.Combine(tasksRoot, RepositoryName), tasksRoot })
            {
                try
                {
                    if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                        Directory.Delete(directory);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        private async Task<(string Path, string Branch)> ResolveTaskAsync(string taskId)
        {
            string branch = TaskBranch(taskId);
            if (!await _git.ValidateBranchNameAsync(branch))
                throw new InvalidOperationException($"TaskId '{taskId}' does not form a valid git branch name ('{branch}').");
            return (TaskWorktreePath(taskId), branch);
        }

        private static void EnsureTaskWorktreeExists(string path)
        {
            if (!Directory.Exists(path))
                throw new InvalidOperationException($"Task worktree '{path}' does not exist.");
        }

        private async Task<string> TaskBaseCommitAsync(string path, string branch)
        {
            // While a merge of the run branch is unfinished, the merged run commit becomes the base once it is committed.
            if (await HasMergeHeadAsync(path))
                return (await _git.OutputAsync(path, ["rev-parse", "--verify", "MERGE_HEAD"])).Trim();
            return await _git.MergeBaseAsync(RepositoryRoot, "refs/heads/" + branch, "refs/heads/" + Branch);
        }

        private async Task<bool> HasMergeHeadAsync(string dir)
        {
            try
            {
                await _git.OutputAsync(dir, ["rev-parse", "--verify", "--quiet", "MERGE_HEAD"]);
                return true;
            }
            catch (GitException) { return false; }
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
                string changed = await _git.OutputAsync(RepositoryRoot, ["diff", "--name-only", "--no-renames", "-z", mergeBase, "refs/heads/" + Branch, "--"]);
                string[] paths = changed.Split('\0', StringSplitOptions.RemoveEmptyEntries);
                if (await _git.HasConflictingChangesAsync(RepositoryRoot, paths))
                {
                    string status = await _git.OutputAsync(RepositoryRoot, new[] { "status", "--porcelain", "--" }.Concat(paths));
                    return new MergeResult(false, "Cannot merge: the original repository has overlapping uncommitted changes.\n" + status);
                }

                // The run branch is an ancestor of HEAD exactly when it is their merge base.
                bool alreadyMerged = mergeBase == await _git.ResolveRefAsync(RepositoryRoot, "refs/heads/" + Branch);
                MergeResult result = alreadyMerged
                    ? new MergeResult(true, "Nothing to merge: the run branch has no new commits.")
                    : await _git.MergeNoFfAsync(RepositoryRoot, Branch, $"Implement plan: {Plan.Title}");
                if (!result.Succeeded) return result;
                if (!alreadyMerged && await _git.GetHeadAsync(RepositoryRoot) == originalHead)
                    return new MergeResult(false, "Merge did not create a merge commit.\n" + result.Output);

                string outstanding = await _git.OutstandingChangesAsync(WorktreePath);
                if (outstanding.Length > 0)
                    return new MergeResult(true, result.Output + $"\nMerge succeeded; worktree kept at {WorktreePath} because of uncommitted changes:\n" + outstanding);
                // A clean porcelain status excludes only ignored, disposable build output.
                string keptTasks = await CleanupTaskWorktreesAsync();
                string notes = keptTasks;
                bool removed = false;
                try
                {
                    await _git.RemoveWorktreeAsync(RepositoryRoot, WorktreePath);
                    removed = true;
                }
                catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    notes += $"\nMerge succeeded; worktree kept at {WorktreePath} and branch '{Branch}' kept because the worktree could not be removed: {(ex as GitException)?.Output ?? ex.Message}";
                }
                if (removed)
                {
                    try
                    {
                        await _git.DeleteBranchAsync(RepositoryRoot, Branch);
                    }
                    catch (GitException ex)
                    {
                        notes += $"\nMerge succeeded; branch '{Branch}' kept because it could not be deleted: {ex.Output}";
                    }
                }
                try
                {
                    if (Directory.Exists(_planDirectory) && !Directory.EnumerateFileSystemEntries(_planDirectory).Any())
                        Directory.Delete(_planDirectory);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                return notes.Length == 0 ? result : result with { Output = result.Output + notes };
            }
            finally { _gate.Release(); }
        }

        private async Task WritePlanAsync(CancellationToken cancellationToken)
        {
            if (_runCosts is not null && Plan.Costs is { } costs && _runCostIndex < (costs.Implementation?.Count ?? 0))
            {
                // A new report instead of an in-place update keeps concurrent readers of Plan consistent.
                List<ImplementationRunCost> runs = [.. costs.Implementation!];
                runs[_runCostIndex] = _runCosts();
                Plan.Costs = new PlanCostReport { Planning = costs.Planning, Implementation = runs };
            }
            string path = PlanJsonPath;
            RejectLinks(path);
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

        private static void ValidatePathComponent(string component, string name)
        {
            if (string.IsNullOrWhiteSpace(component) || component.Contains("..", StringComparison.Ordinal) || component.IndexOfAny(['/', '\\']) >= 0)
                throw new InvalidOperationException($"{name} must be a single safe path component without '..'.");
        }

        private static void ValidateTaskId(string taskId)
        {
            ValidatePathComponent(taskId, "TaskId");
            if (taskId == "." || taskId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidOperationException("TaskId must be a single safe path component without '..'.");
        }

        private static bool IsSafeTaskId(string taskId)
        {
            try { ValidateTaskId(taskId); return true; }
            catch (InvalidOperationException) { return false; }
        }

        private static async Task<IReadOnlyList<string>> ListWorktreePathsAsync(GitClient git, string repositoryRoot)
        {
            string worktrees = await git.OutputAsync(repositoryRoot, ["worktree", "list", "--porcelain", "-z"]);
            return worktrees.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Where(entry => entry.StartsWith("worktree ", StringComparison.Ordinal))
                .Select(entry => entry["worktree ".Length..]).ToArray();
        }

        private static async Task ValidateExistingWorktreeAsync(GitClient git, string repositoryRoot, string worktreePath, string branch)
        {
            try
            {
                string repoCommon = (await git.OutputAsync(repositoryRoot, ["rev-parse", "--path-format=absolute", "--git-common-dir"])).TrimEnd('\r', '\n');
                string treeCommon = (await git.OutputAsync(worktreePath, ["rev-parse", "--path-format=absolute", "--git-common-dir"])).TrimEnd('\r', '\n');
                string treeRoot = (await git.OutputAsync(worktreePath, ["rev-parse", "--show-toplevel"])).TrimEnd('\r', '\n');
                bool registered = (await ListWorktreePathsAsync(git, repositoryRoot)).Any(path => SamePath(path, worktreePath));
                if (!registered || !SamePath(repoCommon, treeCommon) || !SamePath(treeRoot, worktreePath) || await git.GetCurrentBranchAsync(worktreePath) != branch)
                    throw new InvalidOperationException($"Existing directory '{worktreePath}' is not the expected worktree and branch of the repository.");
            }
            catch (GitException ex)
            {
                throw new InvalidOperationException($"Existing directory '{worktreePath}' is not a worktree of the repository: {ex.Output}", ex);
            }
        }

        private static void RejectLinks(string path)
        {
            string? current = Path.GetFullPath(path);
            while (current is not null)
            {
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidOperationException($"Workspace path '{current}' is a link or reparse point.");
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                current = Path.GetDirectoryName(current);
            }
        }

        private static bool SamePath(string a, string b) => string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
}
