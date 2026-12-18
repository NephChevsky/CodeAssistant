using System.Diagnostics;

namespace CodeAssistant.Lib.Implementation
{
    internal sealed class GitException(string message, string output) : Exception(message)
    {
        public string Output { get; } = output;
    }

    internal sealed record MergeResult(bool Succeeded, string Output, IReadOnlyList<string>? ConflictedFiles = null);

    internal sealed class GitClient(IReadOnlyDictionary<string, string>? environment = null)
    {
        internal async Task<string> OutputAsync(string dir, IEnumerable<string> arguments) => (await RunAsync(dir, arguments)).StandardOutput;

        public async Task<string> GetHeadAsync(string dir) => (await RunAsync(dir, ["rev-parse", "HEAD"])).StandardOutput.Trim();

        public async Task<string?> GetCurrentBranchAsync(string dir)
        {
            var result = await RunAsync(dir, ["symbolic-ref", "--quiet", "--short", "HEAD"], false);
            if (result.ExitCode == 1) return null;
            EnsureSuccess(result);
            return result.StandardOutput.Trim();
        }

        public async Task<bool> BranchExistsAsync(string repo, string branch)
        {
            var result = await RunAsync(repo, ["show-ref", "--verify", "--quiet", "refs/heads/" + branch], false);
            if (result.ExitCode == 1) return false;
            EnsureSuccess(result);
            return true;
        }

        internal async Task<IReadOnlyList<string>> ListLocalBranchesAsync(string dir)
        {
            var output = (await RunAsync(dir, ["for-each-ref", "--format=%(refname:short)", "refs/heads"])).StandardOutput;
            var names = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            names.Sort(StringComparer.Ordinal);
            return names;
        }

        internal async Task<string> ThreeDotDiffAsync(string dir, string mergeBase, string headRef) =>
            (await RunAsync(dir, ["diff", "--no-color", "--no-ext-diff", "--no-textconv", "--find-renames", "--end-of-options", mergeBase, headRef, "--"])).StandardOutput;

        internal async Task<string> ShortStatAsync(string dir, string from, string to) =>
            (await RunAsync(dir, ["diff", "--shortstat", "--no-color", "--end-of-options", from, to, "--"])).StandardOutput;

        internal async Task<string> ResolveRefAsync(string dir, string reference) =>
            (await RunAsync(dir, ["rev-parse", "--verify", "--end-of-options", reference])).StandardOutput.Trim();

        internal async Task<int> CountCommitsAsync(string dir, string from, string to) =>
            int.Parse((await RunAsync(dir, ["rev-list", "--count", "--end-of-options", $"{from}..{to}"])).StandardOutput.Trim(), System.Globalization.CultureInfo.InvariantCulture);

        public async Task AddWorktreeAsync(string repo, string path, string branch, string startPoint)
        {
            if (await BranchExistsAsync(repo, branch))
                await RunAsync(repo, ["worktree", "add", "--", path, branch]);
            else
                await RunAsync(repo, ["worktree", "add", "-b", branch, "--", path, startPoint]);
        }

        public async Task RemoveWorktreeAsync(string repo, string path) =>
            _ = await RunAsync(repo, ["worktree", "remove", "--force", "--", path]);

        public async Task DeleteBranchAsync(string repo, string branch) =>
            _ = await RunAsync(repo, ["branch", "-D", "--", branch]);

        // Ignored files are disposable build output; all tracked and non-ignored untracked changes are retained.
        public async Task<string> OutstandingChangesAsync(string dir) =>
            (await RunAsync(dir, ["status", "--porcelain=v1", "--untracked-files=all"])).StandardOutput;

        internal async Task<IReadOnlyList<string>> OutstandingChangesAsync(string dir, IReadOnlyCollection<string> excluded)
        {
            var skip = new HashSet<string>(excluded.Select(NormalizePath), PathComparer);
            var entries = SplitPaths((await RunAsync(dir, ["status", "--porcelain=v1", "-z", "--untracked-files=all"])).StandardOutput);
            var result = new List<string>();
            for (int i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                if (entry.Length < 4) continue;
                var status = entry[..2];
                var path = entry[3..];
                string? original = null;
                // Renames and copies are followed by the original path as a separate entry.
                if (entry[0] is 'R' or 'C' || entry[1] is 'R' or 'C')
                {
                    if (i + 1 < entries.Length) original = entries[i + 1];
                    i++;
                }
                if (skip.Contains(NormalizePath(path)) && (original is null || skip.Contains(NormalizePath(original)))) continue;
                result.Add(original is null ? $"{status} {path}" : $"{status} {original} -> {path}");
            }
            return result;
        }

        public async Task<string> DiffStatAsync(string dir, string fromRef, string toRef) =>
            (await RunAsync(dir, ["diff", "--stat", "--end-of-options", fromRef, toRef, "--"])).StandardOutput;

        public async Task<string> MergeBaseAsync(string dir, string a, string b) =>
            (await RunAsync(dir, ["merge-base", "--", a, b])).StandardOutput.Trim();

        public async Task<string?> CommitAsync(string dir, IReadOnlyCollection<string> relativePaths, string message, bool allowEmpty = false)
        {
            if (relativePaths.Count == 0) return null;
            var selected = new List<string>();
            var toAdd = new List<string>();
            foreach (var path in relativePaths)
            {
                var indexedOrUntracked = await RunAsync(dir, ["ls-files", "--cached", "--others", "--exclude-standard", "-z", "--", path]);
                if (indexedOrUntracked.StandardOutput.Length > 0)
                {
                    selected.Add(path);
                    toAdd.Add(path);
                }
                else if ((await RunAsync(dir, ["ls-tree", "-r", "--name-only", "-z", "HEAD", "--", path])).StandardOutput.Length > 0)
                {
                    // A staged deletion is present in HEAD but no longer in the index.
                    selected.Add(path);
                }
            }
            if (selected.Count == 0 && !allowEmpty) return null;
            if (toAdd.Count > 0) await RunAsync(dir, new[] { "add", "-A", "--" }.Concat(toAdd));
            var diff = await RunAsync(dir, new[] { "diff", "--cached", "--quiet", "--" }.Concat(selected), false);
            if (diff.ExitCode == 0 && !allowEmpty) return null;
            if (diff.ExitCode != 0 && diff.ExitCode != 1) EnsureSuccess(diff);

            var args = await GetIdentityOptionsAsync(dir);
            args.AddRange(["commit", "-m", message]);
            if (allowEmpty) args.Add("--allow-empty");
            args.Add("--");
            args.AddRange(selected);
            await RunAsync(dir, args);
            return (await RunAsync(dir, ["rev-parse", "--short", "HEAD"])).StandardOutput.Trim();
        }

        public async Task<bool> HasConflictingChangesAsync(string repo, IReadOnlyCollection<string> paths)
        {
            if (paths.Count == 0) return false;
            return (await RunAsync(repo, new[] { "status", "--porcelain", "--" }.Concat(paths))).StandardOutput.Length != 0;
        }

        public async Task<string> DiffAsync(string dir, IReadOnlyCollection<string>? paths)
        {
            if (paths is { Count: 0 }) return string.Empty;
            var selection = paths ?? Array.Empty<string>();
            var untracked = SplitPaths((await RunAsync(dir, new[] { "ls-files", "--others", "--exclude-standard", "-z", "--" }.Concat(selection))).StandardOutput);
            if (untracked.Length > 0)
                await RunAsync(dir, new[] { "add", "--intent-to-add", "--" }.Concat(untracked));
            return (await RunAsync(dir, new[] { "diff", "HEAD", "--" }.Concat(selection))).StandardOutput;
        }

        public async Task<string> BranchDiffAsync(string dir, string fromRef, string toRef, IReadOnlyCollection<string>? paths)
        {
            if (paths is { Count: 0 }) return string.Empty;
            var selection = paths ?? Array.Empty<string>();
            return (await RunAsync(dir, new[] { "diff", "--end-of-options", fromRef, toRef, "--" }.Concat(selection))).StandardOutput;
        }

        public async Task RestoreAsync(string dir, IReadOnlyCollection<string> paths)
        {
            if (paths.Count == 0) return;
            var tracked = SplitPaths((await RunAsync(dir, new[] { "ls-tree", "-r", "--name-only", "-z", "HEAD", "--" }.Concat(paths))).StandardOutput);
            var present = SplitPaths((await RunAsync(dir, new[] { "ls-files", "--cached", "--others", "--exclude-standard", "-z", "--" }.Concat(paths))).StandardOutput);
            var untracked = present.Except(tracked, StringComparer.Ordinal).ToArray();
            if (tracked.Length > 0) await RunAsync(dir, new[] { "checkout", "HEAD", "--" }.Concat(tracked));
            if (untracked.Length > 0)
            {
                await RunAsync(dir, new[] { "rm", "--cached", "-f", "--ignore-unmatch", "--" }.Concat(untracked));
                foreach (string path in untracked) File.Delete(Path.Combine(dir, path));
            }
        }

        private static string[] SplitPaths(string paths) => paths.Split('\0', StringSplitOptions.RemoveEmptyEntries);

        public async Task<MergeResult> MergeNoFfAsync(string repo, string branch, string message)
        {
            var args = await GetIdentityOptionsAsync(repo);
            args.AddRange(["merge", "--no-ff", "-m", message, "--", branch]);
            var result = await RunAsync(repo, args, false);
            if (result.ExitCode == 0) return new MergeResult(true, result.Output);
            await RunAsync(repo, ["merge", "--abort"], false);
            return new MergeResult(false, result.Output);
        }

        private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private static string NormalizePath(string path) => path.Replace('\\', '/');

        internal async Task<IReadOnlyList<string>> ChangedFilesAsync(string dir, string baseCommit, IReadOnlyCollection<string> excluded)
        {
            var tracked = SplitPaths((await RunAsync(dir, ["diff", "--name-only", "--no-renames", "-z", baseCommit, "--"])).StandardOutput);
            var untracked = SplitPaths((await RunAsync(dir, ["ls-files", "--others", "--exclude-standard", "-z"])).StandardOutput);
            var skip = new HashSet<string>(excluded.Select(NormalizePath), PathComparer);
            var seen = new HashSet<string>(PathComparer);
            var result = new List<string>();
            foreach (var path in tracked.Concat(untracked))
                if (!skip.Contains(NormalizePath(path)) && seen.Add(path)) result.Add(path);
            return result;
        }

        internal async Task<string> DiffFromAsync(string dir, string baseCommit, IReadOnlyCollection<string>? paths)
        {
            if (paths is { Count: 0 }) return string.Empty;
            var selection = paths ?? Array.Empty<string>();
            var untracked = SplitPaths((await RunAsync(dir, new[] { "ls-files", "--others", "--exclude-standard", "-z", "--" }.Concat(selection))).StandardOutput);
            if (untracked.Length > 0)
                await RunAsync(dir, new[] { "add", "--intent-to-add", "--" }.Concat(untracked));
            return (await RunAsync(dir, new[] { "diff", baseCommit, "--" }.Concat(selection))).StandardOutput;
        }

        internal async Task<string?> CommitAllAsync(string dir, IReadOnlyCollection<string> excluded, string message)
        {
            var skip = new HashSet<string>(excluded.Select(NormalizePath), PathComparer);
            var entries = SplitPaths((await RunAsync(dir, ["status", "--porcelain=v1", "-z", "--untracked-files=all"])).StandardOutput);
            var paths = new List<string>();
            for (int i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                if (entry.Length < 4) continue;
                var path = entry[3..];
                // Renames and copies are followed by the original path as a separate entry.
                if (entry[0] is 'R' or 'C' || entry[1] is 'R' or 'C') i++;
                if (!skip.Contains(NormalizePath(path))) paths.Add(path);
            }
            if (paths.Count > 0) await RunAsync(dir, new[] { "add", "-A", "--" }.Concat(paths));
            var staged = await RunAsync(dir, ["diff", "--cached", "--quiet"], false);
            if (staged.ExitCode != 0 && staged.ExitCode != 1) EnsureSuccess(staged);
            var merging = (await RunAsync(dir, ["rev-parse", "--verify", "--quiet", "MERGE_HEAD"], false)).ExitCode == 0;
            if (staged.ExitCode == 0 && !merging) return null;

            var args = await GetIdentityOptionsAsync(dir);
            args.AddRange(["commit", "-m", message]);
            await RunAsync(dir, args);
            return (await RunAsync(dir, ["rev-parse", "--short", "HEAD"])).StandardOutput.Trim();
        }

        private async Task<IReadOnlyList<string>> ConflictedFilesAsync(string dir) =>
            SplitPaths((await RunAsync(dir, ["diff", "--name-only", "--diff-filter=U", "-z"])).StandardOutput);

        internal async Task<MergeResult> MergeSquashAsync(string dir, string branch)
        {
            var result = await RunAsync(dir, ["merge", "--squash", "--", branch], false);
            if (result.ExitCode == 0) return new MergeResult(true, result.Output, []);
            var conflicts = await ConflictedFilesAsync(dir);
            await RunAsync(dir, ["reset", "--merge"], false);
            return new MergeResult(false, result.Output, conflicts);
        }

        internal async Task<IReadOnlyList<string>> MergeNoCommitAsync(string dir, string branch)
        {
            await RunAsync(dir, ["merge", "--no-ff", "--no-commit", "--", branch], false);
            return await ConflictedFilesAsync(dir);
        }

        internal async Task<bool> ValidateBranchNameAsync(string name) =>
            (await RunAsync(Environment.CurrentDirectory, ["check-ref-format", "--branch", name], false)).ExitCode == 0;

        private async Task<List<string>> GetIdentityOptionsAsync(string dir)
        {
            var name = await RunAsync(dir, ["config", "--get", "user.name"], false);
            var email = await RunAsync(dir, ["config", "--get", "user.email"], false);
            if (name.ExitCode != 0 && name.ExitCode != 1) EnsureSuccess(name);
            if (email.ExitCode != 0 && email.ExitCode != 1) EnsureSuccess(email);
            var args = new List<string>();
            if (string.IsNullOrWhiteSpace(name.StandardOutput)) args.AddRange(["-c", "user.name=CodeAssistant"]);
            if (string.IsNullOrWhiteSpace(email.StandardOutput)) args.AddRange(["-c", "user.email=codeassistant@localhost"]);
            return args;
        }

        private sealed record GitCommandResult(int ExitCode, string StandardOutput, string StandardError)
        {
            public string Output => StandardOutput + StandardError;
        }

        private static void EnsureSuccess(GitCommandResult result)
        {
            if (result.ExitCode != 0) throw new GitException($"Git exited with code {result.ExitCode}: {result.StandardError.Trim()}", result.Output);
        }

        private async Task<GitCommandResult> RunAsync(string dir, IEnumerable<string> arguments, bool throwOnError = true)
        {
            var info = new ProcessStartInfo("git")
            {
                WorkingDirectory = dir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            if (OperatingSystem.IsWindows())
            {
                // Ignored build output in worktrees can exceed MAX_PATH, which git for Windows rejects by default.
                info.ArgumentList.Add("-c");
                info.ArgumentList.Add("core.longpaths=true");
            }
            info.ArgumentList.Add("--literal-pathspecs");
            foreach (var argument in arguments) info.ArgumentList.Add(argument);
            if (environment is not null)
                foreach (var (key, value) in environment) info.Environment[key] = value;
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Unable to start git.");
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var result = new GitCommandResult(process.ExitCode, await stdout, await stderr);
            if (throwOnError) EnsureSuccess(result);
            return result;
        }
    }
}