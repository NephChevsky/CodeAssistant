using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Tools;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public sealed class WritableRepositoryToolsTests : IDisposable
    {
        private readonly string _parent = Path.Combine(Path.GetTempPath(), "WritableRepositoryToolsTests-" + Guid.NewGuid().ToString("N"));
        private readonly string _root;
        private readonly FileClaims _claims = new();
        private readonly RepositorySandbox _sandbox;
        private readonly WritableRepositoryTools _tools;

        public WritableRepositoryToolsTests()
        {
            _root = Path.Combine(_parent, "root");
            Directory.CreateDirectory(_root);
            _sandbox = new RepositorySandbox(_root, [".git", "bin"]);
            _tools = CreateTools("task-1");
        }

        private WritableRepositoryTools CreateTools(string taskId) => new(_sandbox, new ImplementationOptions(), taskId, _claims,
            ["Plans/feature.plan.md", "Plans/feature.plan.json"], new GitClient());

        public void Dispose()
        {
            foreach (string file in Directory.EnumerateFiles(_parent, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_parent, recursive: true);
        }

        [Fact]
        public void WriteEditDelete_ChangesFilesWithinRoot()
        {
            Assert.StartsWith("Wrote ", _tools.WriteFile("src/file.txt", "before"));
            string path = Path.Combine(_root, "src", "file.txt");
            Assert.Equal("before", File.ReadAllText(path));
            Assert.StartsWith("Edited ", _tools.EditFile("src/file.txt", "before", "after"));
            Assert.Equal("after", File.ReadAllText(path));
            Assert.StartsWith("Deleted ", _tools.DeleteFile("src/file.txt"));
            Assert.False(File.Exists(path));
        }

        [Theory]
        [InlineData(".git/config")]
        [InlineData("bin/output.txt")]
        [InlineData("Plans/feature.plan.md")]
        [InlineData("Plans/feature.plan.json")]
        public void ProtectedPaths_RejectAllWriteOperations(string path)
        {
            string fullPath = Path.Combine(_root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, "before");
            Assert.StartsWith("Error: ", _tools.WriteFile(path, "value"));
            Assert.StartsWith("Error: ", _tools.EditFile(path, "before", "after"));
            Assert.StartsWith("Error: ", _tools.DeleteFile(path));
            Assert.Equal("before", File.ReadAllText(fullPath));
        }

        [Fact]
        public void GitFiles_InLinkedWorktreeAndNestedDirectory_AreProtected()
        {
            string repository = Path.Combine(_parent, "repository");
            string worktree = Path.Combine(_parent, "worktree");
            Directory.CreateDirectory(repository);
            RunGit(repository, "init");
            RunGit(repository, "-c", "user.name=Test User", "-c", "user.email=test@example.com", "commit", "--allow-empty", "-m", "initial");
            RunGit(repository, "worktree", "add", "-b", "test-worktree", worktree);
            string nested = Path.Combine(worktree, "sub", ".git");
            Directory.CreateDirectory(Path.GetDirectoryName(nested)!);
            File.WriteAllText(nested, "nested metadata");
            var tools = new WritableRepositoryTools(new RepositorySandbox(worktree, [".git", "bin"]), new ImplementationOptions(), "task-1", new FileClaims(), [], new GitClient());
            foreach (string relative in new[] { ".git", "sub/.git" })
            {
                string full = Path.Combine(worktree, relative);
                byte[] original = File.ReadAllBytes(full);
                Assert.StartsWith("Error: ", tools.WriteFile(relative, "changed"));
                Assert.StartsWith("Error: ", tools.EditFile(relative, "git", "changed"));
                Assert.StartsWith("Error: ", tools.DeleteFile(relative));
                Assert.Equal(original, File.ReadAllBytes(full));
            }
        }

        [Fact]
        public void GitDirectory_RejectsExistingAndNewFiles()
        {
            string gitDirectory = Path.Combine(_root, ".git");
            Directory.CreateDirectory(gitDirectory);
            string config = Path.Combine(gitDirectory, "config");
            File.WriteAllText(config, "before");
            byte[] original = File.ReadAllBytes(config);
            Assert.StartsWith("Error: ", _tools.WriteFile(".git/config", "changed"));
            Assert.StartsWith("Error: ", _tools.EditFile(".git/config", "before", "changed"));
            Assert.StartsWith("Error: ", _tools.DeleteFile(".git/config"));
            Assert.StartsWith("Error: ", _tools.WriteFile(".git/newfile", "changed"));
            Assert.Equal(original, File.ReadAllBytes(config));
            Assert.False(File.Exists(Path.Combine(gitDirectory, "newfile")));
            if (OperatingSystem.IsWindows())
            {
                Assert.StartsWith("Error: ", _tools.WriteFile(".GiT/config", "changed"));
                Assert.StartsWith("Error: ", _tools.EditFile(".GIT/config", "before", "changed"));
                Assert.StartsWith("Error: ", _tools.DeleteFile(".Git/config"));
                Assert.StartsWith("Error: ", _tools.WriteFile(".GIT/newfile", "changed"));
                Assert.Equal(original, File.ReadAllBytes(config));
            }
        }

        private static void RunGit(string directory, params string[] arguments)
        {
            var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(start)!;
            string error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, error);
        }

        [DirectoryLinksFact]
        public void DirectoryCreation_RejectsIntermediateLinkWithoutCreatingOutsideDirectories()
        {
            string ancestor = Path.Combine(_root, "ancestor");
            string outside = Path.Combine(_parent, "outside");
            Directory.CreateDirectory(ancestor);
            Directory.CreateDirectory(outside);
            string link = Path.Combine(ancestor, "link");
            Assert.True(TryCreateDirectoryLink(link, outside));
            try
            {
                Assert.StartsWith("Error: ", _tools.WriteFile("ancestor/link/new/deeper/file.txt", "content"));
                Assert.Empty(Directory.GetFileSystemEntries(outside));
            }
            finally { Directory.Delete(link); }
        }

        [DirectoryLinksFact]
        public void AncestorSwap_BeforeOpen_DoesNotWriteOutsideRoot()
        {
            string ancestor = Path.Combine(_root, "ancestor");
            string parked = Path.Combine(_root, "parked");
            string outside = Path.Combine(_parent, "outside");
            Directory.CreateDirectory(ancestor);
            Directory.CreateDirectory(outside);
            string probe = Path.Combine(_root, "link-probe");
            Assert.True(TryCreateDirectoryLink(probe, outside), "Directory link creation failed after capability detection.");
            Directory.Delete(probe);
            var hook = typeof(WritableRepositoryTools).GetProperty("BeforeFileOpen", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(hook);
            hook.SetValue(_tools, (Action)(() =>
            {
                Directory.Move(ancestor, parked);
                Assert.True(TryCreateDirectoryLink(ancestor, outside));
            }));
            bool wroteOutside = false;
            _tools.AfterTemporaryWrite = () => wroteOutside = Directory.GetFiles(outside).Any(file => File.ReadAllText(file) == "outside write");
            try
            {
                Assert.StartsWith("Error: ", _tools.WriteFile("ancestor/file.txt", "outside write"));
                Assert.False(wroteOutside);
                Assert.Empty(Directory.GetFileSystemEntries(outside));
            }
            finally { if (Directory.Exists(ancestor)) Directory.Delete(ancestor); }
        }

        [DirectoryLinksFact]
        public void AncestorSwap_BeforeDelete_DoesNotDeleteOutsideFile()
        {
            string ancestor = Path.Combine(_root, "ancestor");
            string parked = Path.Combine(_root, "parked");
            string outside = Path.Combine(_parent, "outside");
            Directory.CreateDirectory(ancestor);
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(ancestor, "file.txt"), "inside");
            string outsideFile = Path.Combine(outside, "file.txt");
            File.WriteAllText(outsideFile, "outside");
            _tools.BeforeFileDelete = () =>
            {
                Directory.Move(ancestor, parked);
                Assert.True(TryCreateDirectoryLink(ancestor, outside));
            };
            try
            {
                Assert.StartsWith("Error: ", _tools.DeleteFile("ancestor/file.txt"));
                Assert.Equal("outside", File.ReadAllText(outsideFile));
            }
            finally { if (Directory.Exists(ancestor)) Directory.Delete(ancestor); }
        }

        internal static bool TryCreateDirectoryLink(string path, string target)
        {
            try
            {
                if (!OperatingSystem.IsWindows())
                {
                    Directory.CreateSymbolicLink(path, target);
                    return true;
                }
                var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                start.Arguments = $"/c mklink /J \"{path}\" \"{target}\"";
                using var process = System.Diagnostics.Process.Start(start)!;
                process.WaitForExit();
                return process.ExitCode == 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or PlatformNotSupportedException) { return false; }
        }

        [Fact]
        public void OutsidePaths_AreRejected()
        {
            string outside = Path.Combine(_parent, "outside.txt");
            File.WriteAllText(outside, "before");
            foreach (string path in new[] { Path.Combine("..", "outside.txt"), outside })
            {
                Assert.StartsWith("Error: ", _tools.WriteFile(path, "changed"));
                Assert.StartsWith("Error: ", _tools.EditFile(path, "before", "changed"));
                Assert.StartsWith("Error: ", _tools.DeleteFile(path));
                Assert.Equal("before", File.ReadAllText(outside));
            }
        }

        [Fact]
        public void Edit_RequiresUniqueMatchUnlessReplaceAll()
        {
            Assert.StartsWith("Wrote ", _tools.WriteFile("file.txt", "one one"));
            Assert.StartsWith("Error: ", _tools.EditFile("file.txt", "missing", "new"));
            Assert.StartsWith("Error: ", _tools.EditFile("file.txt", "one", "new"));
            Assert.Equal("one one", File.ReadAllText(Path.Combine(_root, "file.txt")));
            Assert.StartsWith("Edited ", _tools.EditFile("file.txt", "one", "new", replaceAll: true));
            Assert.Equal("new new", File.ReadAllText(Path.Combine(_root, "file.txt")));
        }

        [Fact]
        public void Claims_RejectOtherTaskUntilOwnerReleases()
        {
            WritableRepositoryTools other = CreateTools("task-2");
            Assert.StartsWith("Wrote ", _tools.WriteFile("dir/file.txt", "owner"));
            string result = other.WriteFile("dir/./file.txt", "other");
            Assert.StartsWith("Error: ", result);
            Assert.Contains("task-1", result);
            Assert.Equal("owner", File.ReadAllText(Path.Combine(_root, "dir", "file.txt")));
            _claims.Release("task-1");
            Assert.StartsWith("Wrote ", other.WriteFile("dir/file.txt", "other"));
            Assert.Equal("other", File.ReadAllText(Path.Combine(_root, "dir", "file.txt")));
        }

        [Fact]
        public async Task RunCommand_RunsAllowedCommandsInRoot()
        {
            string command = OperatingSystem.IsWindows() ? "(Get-Location).Path" : "pwd";
            string result = await _tools.RunCommandAsync(command);
            Assert.StartsWith("exit code 0", result);
            Assert.Contains(_root, result.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries));
        }

        [Fact]
        public async Task RunCommand_RedactsCredentialInSummaryAndOutput()
        {
            const string name = "ConnectionStrings__WritableTest";
            const string secret = "synthetic-secret-39052";
            string? previous = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, secret);
            try
            {
                string? summary = null;
                var tools = new WritableRepositoryTools(_sandbox, new ImplementationOptions(), "task-1", _claims, [], new GitClient(), (_, text) => summary = text);
                string result = await tools.RunCommandAsync($"echo '{secret}'");
                Assert.StartsWith("exit code 0", result);
                Assert.DoesNotContain(secret, result);
                Assert.DoesNotContain(secret, summary!);
                Assert.Contains("***", result);
                Assert.Contains("***", summary!);
            }
            finally { Environment.SetEnvironmentVariable(name, previous); }
        }

        [Fact]
        public async Task RunCommand_DeniesWithoutExecutingAnyPart()
        {
            string marker = Path.Combine(_root, "executed.txt");
            string command = OperatingSystem.IsWindows() ? "git push; Set-Content executed.txt executed" : "git push; touch executed.txt";
            string result = await _tools.RunCommandAsync(command);
            Assert.StartsWith("Error: ", result);
            Assert.True(result.Length > "Error: ".Length);
            Assert.False(File.Exists(marker));
        }
    }
    public sealed class DirectoryLinksFactAttribute : FactAttribute
    {
        public DirectoryLinksFactAttribute()
        {
            string root = Path.Combine(Path.GetTempPath(), "link-probe-" + Guid.NewGuid().ToString("N"));
            string target = Path.Combine(root, "target");
            string link = Path.Combine(root, "link");
            try
            {
                Directory.CreateDirectory(target);
                if (!WritableRepositoryToolsTests.TryCreateDirectoryLink(link, target))
                    Skip = "Directory link creation is not supported or permitted in this environment.";
                else
                    Directory.Delete(link);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                Skip = "Directory link creation is not supported or permitted in this environment: " + ex.Message;
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        }
    }

}
