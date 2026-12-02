using System.Diagnostics;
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
            RepositoryName = Path.GetFileName(worktreePath);
            PlanJsonRelativePath = $"Plans/{planId}.plan.json";
            ProtectedPaths = Array.AsReadOnly(new[] { $"Plans/{planId}.plan.md", PlanJsonRelativePath });
        }

        public string RepositoryRoot { get; }
        public string RepositoryName { get; }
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
                string targetPlans = Path.Combine(worktreePath, "Plans");
                ValidatePlanDestinations(worktreePath, request.PlanId);
                Directory.CreateDirectory(targetPlans);
                ValidatePlanDestinations(worktreePath, request.PlanId);
                File.Copy(markdownPath, Path.Combine(targetPlans, $"{request.PlanId}.plan.md"), true);
                File.Copy(jsonPath, Path.Combine(targetPlans, $"{request.PlanId}.plan.json"), true);
                await git.CommitAsync(worktreePath, [$"Plans/{request.PlanId}.plan.md", $"Plans/{request.PlanId}.plan.json"], $"Add plan {request.PlanId}", allowEmpty: true);
            }

            ValidatePlanDestinations(worktreePath, request.PlanId);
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
            var workspace = new ImplementationWorkspace(repositoryRoot, worktreePath, branch, baseCommit, request.PlanId, plan, resumed, git);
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

        public async Task<string> OutstandingChangesAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try { return await _git.OutstandingChangesAsync(WorktreePath); }
            finally { _gate.Release(); }
        }

        public async Task<string> DiffAsync(IReadOnlyCollection<string>? paths, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try { return await _git.DiffAsync(WorktreePath, paths); }
            finally { _gate.Release(); }
        }

        public async Task<string> BranchDiffAsync(IReadOnlyCollection<string>? paths, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try { return await _git.BranchDiffAsync(WorktreePath, BaseCommit, "HEAD", paths); }
            finally { _gate.Release(); }
        }

        public async Task RestoreAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try { await _git.RestoreAsync(WorktreePath, paths); }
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
                    if ((await ListWorktreePathsAsync(RepositoryRoot)).Any(registered => SamePath(registered, path)))
                        await GitOutputAsync(RepositoryRoot, ["worktree", "prune"]);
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
                return await _git.ChangedFilesAsync(path, await TaskBaseCommitAsync(path, branch), ProtectedPaths);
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
                    ? await _git.ChangedFilesAsync(path, baseCommit, ProtectedPaths)
                    : paths.Where(candidate => !IsProtected(candidate)).ToArray();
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
                // CommitAllAsync commits the whole index, so protected plan files must not carry staged task changes.
                await ResetProtectedPathsAsync(path);
                await _git.CommitAllAsync(path, ProtectedPaths, message);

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

                string staged = await GitOutputAsync(WorktreePath, ["diff", "--cached", "--name-only", "--no-renames", "-z"]);
                string[] files = staged.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                    .Append(PlanJsonRelativePath).Distinct(StringComparer.Ordinal).ToArray();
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
            if ((await ListWorktreePathsAsync(RepositoryRoot)).Any(registered => SamePath(registered, path)))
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
                foreach (string registered in await ListWorktreePathsAsync(RepositoryRoot))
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
                return (await GitOutputAsync(path, ["rev-parse", "--verify", "MERGE_HEAD"])).Trim();
            return await _git.MergeBaseAsync(RepositoryRoot, "refs/heads/" + branch, "refs/heads/" + Branch);
        }

        private static async Task<bool> HasMergeHeadAsync(string dir)
        {
            try
            {
                await GitOutputAsync(dir, ["rev-parse", "--verify", "--quiet", "MERGE_HEAD"]);
                return true;
            }
            catch (GitException) { return false; }
        }

        /// <summary>Resets the protected plan files in a task worktree to the committed (or merged-in run) version.</summary>
        private async Task ResetProtectedPathsAsync(string dir)
        {
            string source = await HasMergeHeadAsync(dir) ? "MERGE_HEAD" : "HEAD";
            foreach (string path in ProtectedPaths)
            {
                RejectLinks(Path.Combine(dir, path));
                if ((await GitOutputAsync(dir, ["ls-tree", "-z", "--name-only", source, "--", path])).Length > 0)
                    await GitOutputAsync(dir, ["checkout", source, "--", path]);
                else
                    await GitOutputAsync(dir, ["rm", "--cached", "--force", "--quiet", "--ignore-unmatch", "--", path]);
            }
        }

        private bool IsProtected(string path)
        {
            string normalized = path.Replace('\\', '/');
            return ProtectedPaths.Any(candidate => string.Equals(candidate, normalized,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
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
                string markdown = ProtectedPaths.First();
                string markdownPath = Path.Combine(RepositoryRoot, markdown);
                if (File.Exists(markdownPath))
                {
                    string originalBlob = (await GitOutputAsync(RepositoryRoot, ["hash-object", "--path=" + markdown, "--", markdown])).Trim();
                    string branchBlob = (await GitOutputAsync(RepositoryRoot, ["rev-parse", "--verify", "refs/heads/" + Branch + ":" + markdown])).Trim();
                    if (originalBlob != branchBlob)
                        return new MergeResult(false, $"Cannot merge: the original plan markdown '{markdown}' differs from the committed plan.");
                }
                else
                {
                    return new MergeResult(false, $"Cannot merge: the original plan markdown '{markdown}' is missing or not a file.");
                }

                // The initial plan commit is immutable even as task statuses change later.
                string planId = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(PlanJsonRelativePath));
                string history = await GitOutputAsync(WorktreePath, ["log", "--first-parent", "--reverse", "--format=%H%x00%s", BaseCommit + "..refs/heads/" + Branch]);
                string? initialCommit = history.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => line.TrimEnd('\r').Split('\0', 2))
                    .Where(parts => parts.Length == 2 && parts[1] == "Add plan " + planId)
                    .Select(parts => parts[0]).FirstOrDefault();
                initialCommit ??= BaseCommit; // Compatibility with worktrees created before empty initial commits were recorded.
                string captured = await GitOutputAsync(WorktreePath, ["show", initialCommit + ":" + PlanJsonRelativePath]);
                string expected;
                try { expected = NormalizePlan(captured); }
                catch (Exception ex) when (ex is JsonException or NullReferenceException)
                {
                    return new MergeResult(false, $"Cannot merge: captured plan JSON '{PlanJsonRelativePath}' is invalid.");
                }
                string originalJson = Path.Combine(RepositoryRoot, PlanJsonRelativePath);
                try
                {
                    if (File.Exists(originalJson) && NormalizePlan(await File.ReadAllTextAsync(originalJson, cancellationToken)) != expected)
                        return new MergeResult(false, $"Cannot merge: the original plan JSON '{PlanJsonRelativePath}' has substantive changes.");
                    string index = await GitOutputAsync(RepositoryRoot, ["ls-files", "--stage", "-z", "--", PlanJsonRelativePath]);
                    string[] entries = index.Split('\0', StringSplitOptions.RemoveEmptyEntries);
                    if (entries.Length > 1 || (entries.Length == 1 && !entries[0].Split('\t')[0].EndsWith(" 0", StringComparison.Ordinal)))
                        return new MergeResult(false, $"Cannot merge: plan file '{PlanJsonRelativePath}' has unresolved index entries.");
                    if (entries.Length == 1)
                    {
                        string[] metadata = entries[0].Split('\t')[0].Split(' ');
                        string headEntry = await GitOutputAsync(RepositoryRoot, ["ls-tree", "-z", "HEAD", "--", PlanJsonRelativePath]);
                        string indexTreeEntry = metadata[0] + " blob " + metadata[1] + "\t";
                        // An index entry identical to HEAD is not a staged user change.
                        if (!headEntry.StartsWith(indexTreeEntry, StringComparison.Ordinal))
                        {
                            string indexed = await GitOutputAsync(RepositoryRoot, ["cat-file", "blob", metadata[1]]);
                            if (NormalizePlan(indexed) != expected)
                                return new MergeResult(false, $"Cannot merge: the staged plan JSON '{PlanJsonRelativePath}' has substantive changes.");
                        }
                    }
                }
                catch (Exception ex) when (ex is JsonException or NullReferenceException)
                {
                    return new MergeResult(false, $"Cannot merge: plan JSON '{PlanJsonRelativePath}' is invalid.");
                }

                string[] otherPaths = paths.Except(ProtectedPaths, StringComparer.Ordinal).ToArray();
                if (await _git.HasConflictingChangesAsync(RepositoryRoot, otherPaths))
                {
                    string status = await GitOutputAsync(RepositoryRoot, new[] { "status", "--porcelain", "--" }.Concat(otherPaths));
                    return new MergeResult(false, "Cannot merge: the original repository has overlapping uncommitted changes.\n" + status);
                }

                var planChanges = new List<PlanFileBackup>();
                foreach (string path in ProtectedPaths)
                {
                    string status = await GitOutputAsync(RepositoryRoot, ["status", "--porcelain", "--ignored", "--untracked-files=all", "--", path]);
                    if (status.Length == 0) continue;
                    string index = await GitOutputAsync(RepositoryRoot, ["ls-files", "--stage", "-z", "--", path]);
                    string[] entries = index.Split('\0', StringSplitOptions.RemoveEmptyEntries);
                    if (entries.Length > 1 || (entries.Length == 1 && !entries[0].Split('\t')[0].EndsWith(" 0", StringComparison.Ordinal)))
                        return new MergeResult(false, $"Cannot merge: plan file '{path}' has unresolved index entries.");
                    string? indexMetadata = entries.Length == 0 ? null : entries[0].Split('\t')[0];
                    if (path == markdown)
                    {
                        string headIndex = await GitOutputAsync(RepositoryRoot, ["ls-tree", "-z", "HEAD", "--", path]);
                        if (indexMetadata is null && headIndex.Length > 0)
                            return new MergeResult(false, $"Cannot merge: the plan markdown '{path}' has a staged deletion.");
                        if (indexMetadata is not null)
                        {
                            string[] indexParts = indexMetadata.Split(' ');
                            string treeEntry = indexParts[0] + " blob " + indexParts[1] + "\t";
                            string branchIndex = await GitOutputAsync(RepositoryRoot, ["ls-tree", "-z", "refs/heads/" + Branch, "--", path]);
                            if (!headIndex.StartsWith(treeEntry, StringComparison.Ordinal) && !branchIndex.StartsWith(treeEntry, StringComparison.Ordinal))
                                return new MergeResult(false, $"Cannot merge: the staged plan markdown '{path}' differs from the committed plan.");
                        }
                    }
                    planChanges.Add(new PlanFileBackup(path, indexMetadata));
                }

                string backupDirectory = Path.Combine(RepositoryRoot, "Plans", ".codeassistant-backup-" + Guid.NewGuid().ToString("N"));
                bool merged = false;
                try
                {
                    if (planChanges.Count > 0) Directory.CreateDirectory(backupDirectory);
                    foreach (PlanFileBackup planFile in planChanges)
                    {
                        string originalPath = Path.Combine(RepositoryRoot, planFile.Path);
                        string backupPath = Path.Combine(backupDirectory, Path.GetFileName(planFile.Path));
                        if (File.Exists(originalPath))
                        {
                            File.Move(originalPath, backupPath);
                            planFile.Moved = true;
                        }
                        planFile.Prepared = true;
                        if (planFile.IndexMetadata is not null || (await GitOutputAsync(RepositoryRoot, ["ls-tree", "-z", "HEAD", "--", planFile.Path])).Length > 0)
                            await GitOutputAsync(RepositoryRoot, ["restore", "--source=HEAD", "--staged", "--worktree", "--", planFile.Path]);
                    }
                    MergeResult result = await _git.MergeNoFfAsync(RepositoryRoot, Branch, $"Implement plan: {Plan.Title}");
                    if (!result.Succeeded) return result;
                    if (await _git.GetHeadAsync(RepositoryRoot) == originalHead)
                        return new MergeResult(false, "Merge did not create a merge commit.\n" + result.Output);
                    merged = true;

                    string outstanding = await _git.OutstandingChangesAsync(WorktreePath);
                    if (outstanding.Length > 0)
                        return new MergeResult(true, result.Output + $"\nMerge succeeded; worktree kept at {WorktreePath} because of uncommitted changes:\n" + outstanding);
                    // A clean porcelain status excludes only ignored, disposable build output.
                    string keptTasks = await CleanupTaskWorktreesAsync();
                    await _git.RemoveWorktreeAsync(RepositoryRoot, WorktreePath);
                    await _git.DeleteBranchAsync(RepositoryRoot, Branch);
                    if (Directory.Exists(_planDirectory) && !Directory.EnumerateFileSystemEntries(_planDirectory).Any())
                        Directory.Delete(_planDirectory);
                    return keptTasks.Length == 0 ? result : result with { Output = result.Output + keptTasks };
                }
                finally
                {
                    if (!merged)
                    {
                        foreach (PlanFileBackup planFile in planChanges.AsEnumerable().Reverse())
                        {
                            string originalPath = Path.Combine(RepositoryRoot, planFile.Path);
                            string backupPath = Path.Combine(backupDirectory, Path.GetFileName(planFile.Path));
                            if (planFile.Prepared || planFile.Moved)
                            {
                                if (planFile.IndexMetadata is null)
                                    await GitOutputAsync(RepositoryRoot, ["update-index", "--force-remove", "--", planFile.Path]);
                                else
                                {
                                    string[] metadata = planFile.IndexMetadata.Split(' ');
                                    await GitOutputAsync(RepositoryRoot, ["update-index", "--add", "--cacheinfo", metadata[0], metadata[1], planFile.Path]);
                                }
                                if (planFile.Moved)
                                    File.Move(backupPath, originalPath, true);
                                else if (planFile.Prepared && File.Exists(originalPath))
                                    File.Delete(originalPath);
                            }
                        }
                    }
                    if (Directory.Exists(backupDirectory))
                    {
                        foreach (string file in Directory.EnumerateFiles(backupDirectory)) File.SetAttributes(file, FileAttributes.Normal);
                        Directory.Delete(backupDirectory, true);
                    }
                }
            }
            finally { _gate.Release(); }
        }

        private sealed class PlanFileBackup(string path, string? indexMetadata)
        {
            public string Path { get; } = path;
            public string? IndexMetadata { get; } = indexMetadata;
            public bool Moved { get; set; }
            public bool Prepared { get; set; }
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
            string path = Path.Combine(WorktreePath, PlanJsonRelativePath);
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

        private static async Task<IReadOnlyList<string>> ListWorktreePathsAsync(string repositoryRoot)
        {
            string worktrees = await GitOutputAsync(repositoryRoot, ["worktree", "list", "--porcelain", "-z"]);
            return worktrees.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Where(entry => entry.StartsWith("worktree ", StringComparison.Ordinal))
                .Select(entry => entry["worktree ".Length..]).ToArray();
        }

        private static async Task ValidateExistingWorktreeAsync(GitClient git, string repositoryRoot, string worktreePath, string branch)
        {
            try
            {
                string repoCommon = (await GitOutputAsync(repositoryRoot, ["rev-parse", "--path-format=absolute", "--git-common-dir"])).TrimEnd('\r', '\n');
                string treeCommon = (await GitOutputAsync(worktreePath, ["rev-parse", "--path-format=absolute", "--git-common-dir"])).TrimEnd('\r', '\n');
                string treeRoot = (await GitOutputAsync(worktreePath, ["rev-parse", "--show-toplevel"])).TrimEnd('\r', '\n');
                bool registered = (await ListWorktreePathsAsync(repositoryRoot)).Any(path => SamePath(path, worktreePath));
                if (!registered || !SamePath(repoCommon, treeCommon) || !SamePath(treeRoot, worktreePath) || await git.GetCurrentBranchAsync(worktreePath) != branch)
                    throw new InvalidOperationException($"Existing directory '{worktreePath}' is not the expected worktree and branch of the repository.");
            }
            catch (GitException ex)
            {
                throw new InvalidOperationException($"Existing directory '{worktreePath}' is not a worktree of the repository: {ex.Output}", ex);
            }
        }

        private static void ValidatePlanDestinations(string worktreePath, string planId)
        {
            RejectLinks(Path.Combine(worktreePath, "Plans", planId + ".plan.md"));
            RejectLinks(Path.Combine(worktreePath, "Plans", planId + ".plan.json"));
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

        private static string NormalizePlan(string json)
        {
            FeaturePlan plan = FeaturePlanJson.Deserialize(json);
            plan.Costs = null;
            foreach (PlanTask task in plan.Phases.SelectMany(phase => phase.Tasks)) task.Status = PlanTaskStatus.Todo;
            return FeaturePlanJson.Serialize(plan);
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
