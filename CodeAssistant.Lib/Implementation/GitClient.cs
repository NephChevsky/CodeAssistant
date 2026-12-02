using System.Diagnostics;

namespace CodeAssistant.Lib.Implementation
{
    internal sealed class GitException(string message, string output) : Exception(message)
    {
        public string Output { get; } = output;
    }

    internal sealed record MergeResult(bool Succeeded, string Output);

    internal sealed class GitClient
    {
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

        private static async Task<List<string>> GetIdentityOptionsAsync(string dir)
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
            if (result.ExitCode != 0) throw new GitException($"Git exited with code {result.ExitCode}.", result.Output);
        }

        private static async Task<GitCommandResult> RunAsync(string dir, IEnumerable<string> arguments, bool throwOnError = true)
        {
            var info = new ProcessStartInfo("git")
            {
                WorkingDirectory = dir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            info.ArgumentList.Add("--literal-pathspecs");
            foreach (var argument in arguments) info.ArgumentList.Add(argument);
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