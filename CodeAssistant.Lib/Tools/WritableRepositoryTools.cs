using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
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

        private const string RunCommandDescription = "Run a PowerShell 7 (pwsh) command in the worktree. On every OS the command is executed with `pwsh -NoProfile -NonInteractive -Command`, so use PowerShell syntax (for example `;` to chain commands, `$env:NAME` for environment variables, Get-Content, Select-String), not bash or cmd syntax.";

        private readonly RepositorySandbox _sandbox;
        private readonly ImplementationOptions _options;
        private readonly string _taskId;
        private readonly HashSet<string> _protectedPaths;
        private readonly GitClient _git;
        private readonly Action<string, string>? _onInvoked;
        private readonly Func<IReadOnlyCollection<string>?, CancellationToken, Task<string>>? _diff;
        internal Action? BeforeFileOpen { get; set; }
        internal Action? AfterTemporaryWrite { get; set; }
        internal Action? BeforeFileDelete { get; set; }

        public WritableRepositoryTools(RepositorySandbox sandbox, ImplementationOptions options, string taskId, IEnumerable<string> protectedPaths, GitClient git, Action<string, string>? onInvoked = null, Func<IReadOnlyCollection<string>?, CancellationToken, Task<string>>? diff = null)
        {
            _sandbox = sandbox;
            _options = options;
            _taskId = taskId;
            _git = git;
            _onInvoked = onInvoked;
            _diff = diff;
            if (sandbox.Root is null) throw new ArgumentException("A repository root is required.", nameof(sandbox));
            _protectedPaths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (string path in protectedPaths) _protectedPaths.Add(_sandbox.ToRelative(ResolvePath(path)));
        }

        public static IReadOnlyList<AIFunction> CreateImplementerTools(RepositorySandbox sandbox, ImplementationOptions options, string taskId, IEnumerable<string> protectedPaths, GitClient git, Action<string, string>? onInvoked = null)
        {
            WritableRepositoryTools tools = new(sandbox, options, taskId, protectedPaths, git, onInvoked);
            return
            [
                AIFunctionFactory.Create(tools.WriteFile, WriteFileName, "Create or overwrite a file in the worktree. When overwriting, the existing file's line endings and BOM are preserved. Prefer edit_file for changes to existing files."),
                AIFunctionFactory.Create(tools.EditFile, EditFileName, "Replace exact text in a file in the worktree. oldText must match the file exactly, including indentation; line-ending differences (CRLF/LF) are ignored and the file's line endings and BOM are preserved. oldText must be unique unless replaceAll is true; include a few surrounding lines to make it unique. On success the edited lines are returned with line numbers; check them."),
                AIFunctionFactory.Create(tools.DeleteFile, DeleteFileName, "Delete a file in the worktree."),
                AIFunctionFactory.Create(tools.RunCommandAsync, RunCommandName, RunCommandDescription),
            ];
        }

        public static IReadOnlyList<AIFunction> CreateReviewerTools(RepositorySandbox sandbox, ImplementationOptions options, string taskId, IEnumerable<string> protectedPaths, GitClient git, Action<string, string>? onInvoked = null, Func<IReadOnlyCollection<string>?, CancellationToken, Task<string>>? diff = null)
        {
            WritableRepositoryTools tools = new(sandbox, options, taskId, protectedPaths, git, onInvoked, diff);
            return
            [
                AIFunctionFactory.Create(tools.RunCommandAsync, RunCommandName, RunCommandDescription),
                AIFunctionFactory.Create(tools.GitDiffAsync, GitDiffName, "Show changes in the worktree, optionally limited to paths."),
            ];
        }

        /// <summary>Read-only reporter tools: run_command in the worktree and git_diff over the full branch (<paramref name="branchDiff"/>).</summary>
        public static IReadOnlyList<AIFunction> CreateReporterTools(RepositorySandbox sandbox, ImplementationOptions options, GitClient git, Func<IReadOnlyCollection<string>?, CancellationToken, Task<string>> branchDiff, Action<string, string>? onInvoked = null)
        {
            WritableRepositoryTools tools = new(sandbox, options, string.Empty, [], git, onInvoked, branchDiff);
            return
            [
                AIFunctionFactory.Create(tools.RunCommandAsync, RunCommandName, RunCommandDescription + " Use it for inspection only; never modify files."),
                AIFunctionFactory.Create(tools.GitDiffAsync, GitDiffName, "Show the full branch diff (BaseCommit..HEAD), optionally limited to paths."),
            ];
        }

        public string WriteFile([Description("File path relative to the worktree root.")] string path, [Description("The complete file content.")] string content)
        {
            _onInvoked?.Invoke(WriteFileName, path);
            return Run(() =>
            {
                (string fullPath, string relative, string? error) = PrepareWrite(path);
                if (error is not null) return error;
                CreateParentDirectories(fullPath);
                bool bom = false;
                string? converted = null;
                if (File.Exists(fullPath))
                {
                    TextFileEdit.FileText file = ReadExisting(fullPath);
                    bom = file.HasBom;
                    if (file.HasLineBreaks)
                    {
                        string result = TextFileEdit.ToNewLine(content, file.NewLine);
                        if (!string.Equals(result, content, StringComparison.Ordinal))
                            converted = file.NewLine == "\r\n" ? "CRLF" : "LF";
                        content = result;
                    }
                }
                ResolveWritePath(path);
                ReplaceFile(path, fullPath, TextFileEdit.Encode(content, bom));
                return converted is null
                    ? $"Wrote {relative}."
                    : $"Wrote {relative}. Line endings converted to {converted} to match the existing file.";
            });
        }

        public string EditFile(
            [Description("File path relative to the worktree root.")] string path,
            [Description("Exact existing text to replace, including indentation and whole lines where possible.")] string oldText,
            [Description("Replacement text, with the indentation it should have in the file.")] string newText,
            [Description("Replace every occurrence instead of requiring a unique match.")] bool replaceAll = false)
        {
            _onInvoked?.Invoke(EditFileName, path);
            return Run(() =>
            {
                if (string.IsNullOrEmpty(oldText)) return "Error: oldText must not be empty.";
                (string fullPath, string relative, string? error) = PrepareWrite(path);
                if (error is not null) return error;
                TextFileEdit.FileText file = ReadExisting(fullPath);
                string newLine = file.HasLineBreaks ? file.NewLine : (newText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n");
                TextFileEdit.EditOutcome outcome = TextFileEdit.Apply(file.Text, oldText, newText, replaceAll, newLine, relative);
                if (!outcome.Succeeded) return "Error: " + outcome.Error;
                ResolveWritePath(path);
                ReplaceFile(path, fullPath, TextFileEdit.Encode(outcome.NewContent, file.HasBom));
                string result = $"Edited {relative} ({outcome.Count} replacement(s)).";
                if (outcome.Warning is not null) result += Environment.NewLine + outcome.Warning;
                return result + Environment.NewLine + outcome.Snippet;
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
                BeforeFileDelete?.Invoke();
                ResolveWritePath(path);
                File.Delete(fullPath);
                return $"Deleted {relative}.";
            });
        }
        public async Task<string> RunCommandAsync(
            [Description("PowerShell 7 (pwsh) command to run in the worktree.")] string command,
            [Description("Optional timeout in seconds, capped by the configured maximum.")] int? timeoutSeconds = null,
            CancellationToken cancellationToken = default)
        {
            string[] sensitiveValues = CommandRunner.SensitiveEnvironmentValues();
            _onInvoked?.Invoke(RunCommandName, CommandRunner.Redact(command, sensitiveValues));
            try
            {
                string? denial = CommandPolicy.GetDenialReason(command);
                if (denial is not null) return "Error: " + CommandRunner.Redact(denial, sensitiveValues);
                TimeSpan timeout = timeoutSeconds.HasValue ? TimeSpan.FromSeconds(timeoutSeconds.Value) : _options.DefaultCommandTimeout;
                if (timeout > _options.MaxCommandTimeout) timeout = _options.MaxCommandTimeout;
                if (timeout <= TimeSpan.Zero) return "Error: command timeout must be positive.";
                CommandResult result = await CommandRunner.RunAsync(command, _sandbox.Root!, timeout, _options.MaxCommandOutputChars, cancellationToken, shell: _options.CommandShell);
                string status = result.TimedOut ? $"timed out after {result.Duration}" : $"exit code {result.ExitCode} ({result.Duration})";
                return CommandRunner.Redact(status + Environment.NewLine + result.Output, sensitiveValues);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException or System.ComponentModel.Win32Exception)
            {
                return "Error: " + CommandRunner.Redact(ex.Message, sensitiveValues);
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
        private void CreateParentDirectories(string fullPath)
        {
            string parent = Path.GetDirectoryName(fullPath)!;
            string current = _sandbox.Root!;
            foreach (string part in Path.GetRelativePath(current, parent).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                if (part == ".") continue;
                current = Path.Combine(current, part);
                ResolveWritePath(current);
                Directory.CreateDirectory(current);
                ResolveWritePath(current);
            }
        }

        private TextFileEdit.FileText ReadExisting(string fullPath)
        {
            using FileStream stream = new(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            VerifyOpenedPath(stream, fullPath);
            using MemoryStream buffer = new();
            stream.CopyTo(buffer);
            return TextFileEdit.Decode(buffer.ToArray());
        }

        private void ReplaceFile(string path, string fullPath, byte[] bytes)
        {
            string temporary = Path.Combine(Path.GetDirectoryName(fullPath)!, ".codeassistant-" + Guid.NewGuid().ToString("N"));
            UnixFileMode? mode = !OperatingSystem.IsWindows() && File.Exists(fullPath) ? File.GetUnixFileMode(fullPath) : null;
            bool created = false;
            try
            {
                BeforeFileOpen?.Invoke();
                using (FileStream stream = OpenTemporaryFile(temporary))
                {
                    created = true;
                    try { VerifyOpenedPath(stream, temporary); }
                    catch
                    {
                        // The file was created by this call. On Windows bind its cleanup to the opened handle.
                        if (OperatingSystem.IsWindows())
                        {
                            created = false;
                            MarkForDeletion(stream.SafeFileHandle);
                        }
                        throw;
                    }
                    stream.Write(bytes);
                }
                AfterTemporaryWrite?.Invoke();
                if (mode.HasValue && !OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, mode.Value);
                ResolveWritePath(path);
                // Replacing the directory entry avoids modifying any other hard links to the old file.
                File.Move(temporary, fullPath, overwrite: true);
                created = false;
            }
            finally
            {
                if (created) File.Delete(temporary);
            }
        }

        private static FileStream OpenTemporaryFile(string path)
        {
            if (!OperatingSystem.IsWindows()) return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            // DELETE access allows cleanup of the exact opened file, even if its parent is swapped.
            SafeFileHandle handle = CreateFileW(path, 0x40010000, 0, IntPtr.Zero, 1, 0x80, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new IOException("Could not create the temporary file.", new Win32Exception(error));
            }
            try { return new FileStream(handle, FileAccess.Write); }
            catch { handle.Dispose(); throw; }
        }

        private void VerifyOpenedPath(FileStream stream, string path)
        {
            string actual;
            string root;
            if (OperatingSystem.IsWindows())
            {
                actual = FinalWindowsPath(stream.SafeFileHandle);
                using SafeFileHandle rootHandle = CreateFileW(_sandbox.Root!, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
                if (rootHandle.IsInvalid) throw new IOException("Could not open the repository root.");
                root = FinalWindowsPath(rootHandle);
            }
            else
            {
                // On Unix, check the physical parent after open; this is best effort, not an atomic path binding.
                actual = Path.Combine(RealPath(Path.GetDirectoryName(path)!), Path.GetFileName(path));
                root = RealPath(_sandbox.Root!);
            }
            root = Path.TrimEndingDirectorySeparator(root);
            string prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            if (!actual.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new UnauthorizedAccessException($"Path '{path}' opened outside the repository.");
        }

        private static string FinalWindowsPath(SafeFileHandle handle)
        {
            var buffer = new StringBuilder(512);
            uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0) throw new IOException("Could not resolve the opened file path.");
            if (length >= buffer.Capacity)
            {
                buffer.EnsureCapacity(checked((int)length + 1));
                length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
                if (length == 0 || length >= buffer.Capacity) throw new IOException("Could not resolve the opened file path.");
            }
            return buffer.ToString();
        }

        private static string RealPath(string path)
        {
            IntPtr result = realpath(path, IntPtr.Zero);
            if (result == IntPtr.Zero) throw new IOException($"Could not resolve path '{path}'.");
            try { return Marshal.PtrToStringUTF8(result) ?? throw new IOException("Could not resolve path."); }
            finally { free(result); }
        }

        private static void MarkForDeletion(SafeFileHandle handle)
        {
            var disposition = new FileDispositionInfo { DeleteFile = true };
            if (!SetFileInformationByHandle(handle, 4, ref disposition, (uint)Marshal.SizeOf<FileDispositionInfo>()))
                throw new IOException("Could not delete the newly created file after an escaped open.");
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileDispositionInfo { [MarshalAs(UnmanagedType.Bool)] public bool DeleteFile; }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, ref FileDispositionInfo info, uint size);
        [DllImport("libc", SetLastError = true)]
        private static extern IntPtr realpath(string path, IntPtr resolvedPath);
        [DllImport("libc")]
        private static extern void free(IntPtr pointer);

        private (string FullPath, string Relative, string? Error) PrepareWrite(string path)
        {
            string fullPath = ResolveWritePath(path);
            string relative = _sandbox.ToRelative(fullPath);
            if (_protectedPaths.Contains(relative)) return (fullPath, relative, $"Error: '{relative}' is a protected file.");
            return (fullPath, relative, null);
        }

        private string ResolveWritePath(string path)
        {
            string fullPath = ResolvePath(path);
            if (string.Equals(fullPath, _sandbox.Root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new ArgumentException("A file path is required.");

            // Reject links even when their target is inside the worktree: aliases could bypass protected paths.
            string current = _sandbox.Root!;
            foreach (string part in Path.GetRelativePath(current, fullPath).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.Equals(part, ".git", OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new UnauthorizedAccessException($"Path '{path}' contains a protected .git entry.");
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