using CodeAssistant.Lib.Tools;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public sealed class RepositorySandboxTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "RepositorySandboxTests-" + Guid.NewGuid().ToString("N"));
        private readonly RepositorySandbox _sandbox;

        public RepositorySandboxTests()
        {
            Directory.CreateDirectory(Path.Combine(_root, "node_modules", "pkg"));
            Directory.CreateDirectory(Path.Combine(_root, "src"));
            Directory.CreateDirectory(Path.Combine(_root, ".git"));
            File.WriteAllText(Path.Combine(_root, "node_modules", "pkg", "index.js"), "x");
            File.WriteAllText(Path.Combine(_root, "src", "a.cs"), "x");
            File.WriteAllText(Path.Combine(_root, ".git", "config"), "x");
            _sandbox = new RepositorySandbox(_root, ["node_modules", ".git"]);
        }

        public void Dispose()
        {
            Directory.Delete(_root, recursive: true);
        }

        [Theory]
        [InlineData("node_modules/pkg/index.js")]
        [InlineData(".git/config")]
        public void ResolveForRead_AcceptsExcludedPaths(string path)
        {
            Assert.Equal(Path.GetFullPath(Path.Combine(_root, path)), _sandbox.ResolveForRead(path));
        }

        [Fact]
        public void ResolveForRead_RejectsOutsidePaths()
        {
            UnauthorizedAccessException ex = Assert.Throws<UnauthorizedAccessException>(() => _sandbox.ResolveForRead("../outside"));
            Assert.Contains("outside the repository", ex.Message);
        }

        [Fact]
        public void Resolve_StillRejectsExcludedPaths()
        {
            UnauthorizedAccessException ex = Assert.Throws<UnauthorizedAccessException>(() => _sandbox.Resolve("node_modules/pkg/index.js"));
            Assert.Contains("excluded directory", ex.Message);
        }

        [Fact]
        public void EnumerateFiles_FromRoot_SkipsAndReportsExcludedDirectories()
        {
            List<string> skipped = [];
            List<string> files = [.. _sandbox.EnumerateFiles(_root, skipped.Add)];

            Assert.Single(files);
            Assert.EndsWith("a.cs", files[0]);
            Assert.Contains(Path.Combine(_root, "node_modules"), skipped);
        }

        [Fact]
        public void EnumerateFiles_StartedInExcludedDirectory_YieldsItsFiles()
        {
            List<string> files = [.. _sandbox.EnumerateFiles(Path.Combine(_root, "node_modules"))];

            Assert.Single(files);
            Assert.EndsWith("index.js", files[0]);
        }
    }
}
