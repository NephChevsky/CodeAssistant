using System.ComponentModel;
using CodeAssistant.Lib.Implementation;
using Microsoft.Extensions.AI;

namespace CodeAssistant.Lib.Tools
{
    internal sealed class WritableRepositoryTools
    {
        public const string WriteFileName = "write_file";
        public const string EditFileName = "edit_file";
        public const string DeleteFileName = "delete_file";
        public const string RunCommandName = "run_command";
        public const string GitDiffName = "git_diff";

        private readonly RepositorySandbox _sandbox;
        private readonly ImplementationOptions _options;
        private readonly string _taskId;
        private readonly FileClaims _claims;
        private readonly HashSet<string> _protectedPaths;
        private readonly GitClient _git;
        private readonly Action<string, string>? _onInvoked;
        private readonly Func<IReadOnlyCollection<string>?, CancellationToken, Task<string>>? _diff;

        public WritableRepositoryTools(RepositorySandbox sandbox, ImplementationOptions options, string taskId, FileClaims claims, IEnumerable<string> protectedPaths, GitClient git, Action<string, string>? onInvoked = null, Func<IReadOnlyCollection<string>?, CancellationToken, Task<string>>? diff = null)
        {
            _sandbox = sandbox;
            _options = options;
            _taskId = taskId;
            _claims = claims;
            _git = git;
            _onInvoked = onInvoked;
            _diff = diff;
            if (sandbox.Root is null) throw new ArgumentException("A repository root is required.", nameof(sandbox));
            _protectedPaths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (string path in protectedPaths) _protectedPaths.Add(_sandbox.ToRelative(ResolvePath(path)));
        }

        public static IReadOnlyList<AIFunction> CreateImplementerTools(RepositorySandbox sandbox, ImplementationOptions options, string taskId, FileClaims claims, IEnumerable<string> protectedPaths, GitClient git, Action<string, string>? onInvoked = null)
        {
            WritableRepositoryTools tools = new(sandbox, options, taskId, claims, protectedPaths, git, onInvoked);
            return
            [
                AIFunctionFactory.Create(tools.WriteFile, WriteFileName, "Create or overwrite a file in the worktree."),
                AIFunctionFactory.Create(tools.EditFile, EditFileName, "Replace text in a file in the worktree."),
                AIFunctionFactory.Create(tools.DeleteFile, DeleteFileName, "Delete a file in the worktree."),
                AIFunctionFactory.Create(tools.RunCommandAsync, RunCommandName, "Run a shell command in the worktree."),
            ];
        }

        public static IReadOnlyList<AIFunction> CreateReviewerTools(RepositorySandbox sandbox, ImplementationOptions options, string taskId, FileClaims claims, IEnumerable<string> protectedPaths, GitClient git, Action<string, string>? onInvoked = null, Func<IReadOnlyCollection<string>?, CancellationToken, Task<string>>? diff = null)
        {
            WritableRepositoryTools tools = new(sandbox, options, taskId, claims, protectedPaths, git, onInvoked, diff);
            return
            [
                AIFunctionFactory.Create(tools.RunCommandAsync, RunCommandName, "Run a shell command in the worktree."),
                AIFunctionFactory.Create(tools.GitDiffAsync, GitDiffName, "Show changes in the worktree, optionally limited to paths."),
            ];
        }
        public string WriteFile([Description("File path relative to the worktree root.")] string path, [Description("The complete file content.")] string content)
        {
            _onInvoked?.Invoke(WriteFileName, path);
            return Run(() =>
            {
                (string fullPath, string relative, string? error) = PrepareWrite(path);
                if (error is not null) return error;
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                ResolveWritePath(path);
                ReplaceFile(path, fullPath, content);
                return $"Wrote {relative}.";
            });
        }

        public string EditFile(
            [Description("File path relative to the worktree root.")] string path,
            [Description("Text to replace.")] string oldText,
            [Description("Replacement text.")] string newText,
            [Description("Replace every occurrence instead of requiring a unique match.")] bool replaceAll = false)
        {
            _onInvoked?.Invoke(EditFileName, path);
            return Run(() =>
            {
                if (string.IsNullOrEmpty(oldText)) return "Error: oldText must not be empty.";
                (string fullPath, string relative, string? error) = PrepareWrite(path);
                if (error is not null) return error;
                string content = File.ReadAllText(fullPath);
                int count = 0;
                int index = 0;
                while ((index = content.IndexOf(oldText, index, StringComparison.Ordinal)) >= 0)
                {
                    count++;
                    index += oldText.Length;
                }
                if (count == 0 || (!replaceAll && count != 1))
                    return $"Error: oldText has {count} matches in '{relative}'.";
                ResolveWritePath(path);
                ReplaceFile(path, fullPath, content.Replace(oldText, newText, StringComparison.Ordinal));
                return $"Edited {relative} ({count} replacement(s)).";
            });
        }
        public string DeleteFile([Description("File path relative to the worktree root.")] string path)
        {
            _onInvoked?.Invoke(DeleteFileName, path);
            return Run(() =>
            {
                (string fullPath, string relative, string? error) = PrepareWrite(path);
                if (error is not null) return error;
                if (!File.Exists(fullPath)) return $"Error: file '{relative}' does not exist.";
                ResolveWritePath(path);
                File.Delete(fullPath);
                return $"Deleted {relative}.";
            });
        }
        public async Task<string> RunCommandAsync(
            [Description("Shell command to run in the worktree.")] string command,
            [Description("Optional timeout in seconds, capped by the configured maximum.")] int? timeoutSeconds = null,
            CancellationToken cancellationToken = default)
        {
            _onInvoked?.Invoke(RunCommandName, command);
            try
            {
                string? denial = CommandPolicy.GetDenialReason(command);
                if (denial is not null) return "Error: " + denial;
                TimeSpan timeout = timeoutSeconds.HasValue ? TimeSpan.FromSeconds(timeoutSeconds.Value) : _options.DefaultCommandTimeout;
                if (timeout > _options.MaxCommandTimeout) timeout = _options.MaxCommandTimeout;
                if (timeout <= TimeSpan.Zero) return "Error: command timeout must be positive.";
                CommandResult result = await CommandRunner.RunAsync(command, _sandbox.Root!, timeout, _options.MaxCommandOutputChars, cancellationToken);
                string status = result.TimedOut ? $"timed out after {result.Duration}" : $"exit code {result.ExitCode} ({result.Duration})";
                return status + Environment.NewLine + result.Output;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException or System.ComponentModel.Win32Exception)
            {
                return "Error: " + ex.Message;
            }
        }
        public async Task<string> GitDiffAsync([Description("Optional paths to include in the diff, relative to the worktree.")] string[]? paths = null, CancellationToken cancellationToken = default)
        {
            _onInvoked?.Invoke(GitDiffName, paths is null ? "." : string.Join(", ", paths));
            try
            {
                string[]? relative = paths?.Select(path => _sandbox.ToRelative(ResolvePath(path))).ToArray();
                return _diff is null ? await _git.DiffAsync(_sandbox.Root!, relative) : await _diff(relative, cancellationToken);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException or GitException or System.ComponentModel.Win32Exception)
            {
                return "Error: " + ex.Message;
            }
        }
        private void ReplaceFile(string path, string fullPath, string content)
        {
            string temporary = Path.Combine(Path.GetDirectoryName(fullPath)!, ".codeassistant-" + Guid.NewGuid().ToString("N"));
            UnixFileMode? mode = !OperatingSystem.IsWindows() && File.Exists(fullPath) ? File.GetUnixFileMode(fullPath) : null;
            try
            {
                using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (StreamWriter writer = new(stream)) writer.Write(content);
                if (mode.HasValue && !OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, mode.Value);
                ResolveWritePath(path);
                // Replacing the directory entry avoids modifying any other hard links to the old file.
                File.Move(temporary, fullPath, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        private (string FullPath, string Relative, string? Error) PrepareWrite(string path)
        {
            string fullPath = ResolveWritePath(path);
            string relative = _sandbox.ToRelative(fullPath);
            if (_protectedPaths.Contains(relative)) return (fullPath, relative, $"Error: '{relative}' is a protected file.");
            string? owner = _claims.TryClaim(_taskId, relative);
            return (fullPath, relative, owner is null ? null : $"Error: {relative} is being changed by task {owner} in parallel; coordinate through your report instead");
        }

        private string ResolveWritePath(string path)
        {
            string fullPath = ResolvePath(path);
            if (string.Equals(fullPath, _sandbox.Root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new ArgumentException("A file path is required.");

            // Reject links even when their target is inside the worktree: aliases could bypass claims or protected paths.
            string current = _sandbox.Root!;
            foreach (string part in Path.GetRelativePath(current, fullPath).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                try
                {
                    if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                        throw new UnauthorizedAccessException($"Path '{path}' goes through a link.");
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
            return fullPath;
        }

        private string ResolvePath(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            string candidate = Path.IsPathFullyQualified(path) ? Path.GetRelativePath(_sandbox.Root!, Path.GetFullPath(path)) : path;
            return _sandbox.Resolve(candidate);
        }

        private static string Run(Func<string> action)
        {
            try { return action(); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException)
            {
                return "Error: " + ex.Message;
            }
        }
    }
}