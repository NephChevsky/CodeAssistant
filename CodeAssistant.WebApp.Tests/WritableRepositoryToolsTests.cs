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

        public void Dispose() => Directory.Delete(_parent, recursive: true);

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
}
