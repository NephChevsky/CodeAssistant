using CodeAssistant.Lib.Planning;
using CodeAssistant.Lib.Tools;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public sealed class MultiRootReadOnlyToolsTests : IDisposable
    {
        private readonly string _parent = Path.Combine(Path.GetTempPath(), "MultiRootReadOnlyToolsTests-" + Guid.NewGuid().ToString("N"));
        private readonly MultiRootReadOnlyTools _tools;

        public MultiRootReadOnlyToolsTests()
        {
            Write("worktree/src/a.txt", "worktree content");
            Write("worktree/bin/hidden.txt", "hidden in worktree");
            Write("codeassistant/readme.txt", "assistant content");
            Write("agent1/events.jsonl", "{\"event\":1}");
            Write("agent1/bin/visible.txt", "visible in session");
            Write("planning/events.jsonl", "{\"event\":2}");

            PlannerOptions options = new();
            var roots = MultiRootReadOnlyTools.CreateRoots(
                Path.Combine(_parent, "worktree"),
                Path.Combine(_parent, "codeassistant"),
                [new("session:agent1", Path.Combine(_parent, "agent1")), new("session:planning", Path.Combine(_parent, "planning"))],
                options);
            _tools = new MultiRootReadOnlyTools(roots, options, 1024);
        }

        public void Dispose() => Directory.Delete(_parent, recursive: true);

        private void Write(string relative, string content)
        {
            string path = Path.Combine(_parent, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        [Fact]
        public void GrepAndFileSearch_SupportBraces()
        {
            Write("worktree/src/a.cs", "needle");
            Write("worktree/src/b.razor", "needle");
            Write("worktree/src/c.txt", "needle");

            string files = _tools.FileSearch("worktree", "**/*.{cs,razor}", ".");
            Assert.Contains("a.cs", files);
            Assert.Contains("b.razor", files);
            Assert.DoesNotContain("c.txt", files);

            string grep = _tools.GrepSearch("worktree", "needle", "**/*.{cs,razor}", ".");
            Assert.Contains("a.cs", grep);
            Assert.Contains("b.razor", grep);
            Assert.DoesNotContain("c.txt", grep);
        }

        [Fact]
        public void ReadFile_ReadsEachRoot()
        {
            Assert.Contains("1: worktree content", _tools.ReadFile("worktree", "src/a.txt"));
            Assert.Contains("1: assistant content", _tools.ReadFile("codeassistant", "readme.txt"));
            Assert.Contains("1: {\"event\":1}", _tools.ReadFile("session:agent1", "events.jsonl"));
            Assert.Contains("1: {\"event\":2}", _tools.ReadFile("session:planning", "events.jsonl"));
            Assert.Contains("events.jsonl", _tools.FileSearch("session:planning", "**/*.jsonl"));
            Assert.Contains("src/a.txt:1: worktree content", _tools.GrepSearch("worktree", "worktree content"));
            Assert.Contains("src/", _tools.ListDir("worktree"));
        }

        [Fact]
        public void UnknownRoot_ListsValidRoots()
        {
            string result = _tools.ReadFile("nope", "a.txt");
            Assert.StartsWith("Error: unknown root 'nope'", result);
            Assert.Contains("worktree", result);
            Assert.Contains("session:agent1", result);
        }

        [Fact]
        public void Traversal_IsRejected()
        {
            Assert.Contains("outside the repository", _tools.ReadFile("worktree", "../codeassistant/readme.txt"));
            Assert.Contains("outside the repository", _tools.ListDir("session:agent1", ".."));
        }

        [Fact]
        public void BinFolder_IsVisibleInSessionRootOnly()
        {
            Assert.Contains("visible in session", _tools.ReadFile("session:agent1", "bin/visible.txt"));
            Assert.Contains("visible.txt", _tools.FileSearch("session:agent1", "**/visible.txt"));
            Assert.Contains("hidden in worktree", _tools.ReadFile("worktree", "bin/hidden.txt"));

            string files = _tools.FileSearch("worktree", "**/hidden.txt");
            Assert.StartsWith("No files found.", files);
            Assert.Contains("bin", files);

            Assert.StartsWith("No matches.", _tools.GrepSearch("worktree", "hidden in worktree"));
            Assert.Contains("bin/hidden.txt:1: hidden in worktree", _tools.GrepSearch("worktree", "hidden in worktree", null, "bin"));
        }

        [Fact]
        public void Grep_AlternationWithBraceIncludePattern_FindsWorktreeMatch()
        {
            string result = _tools.GrepSearch("worktree", "worktree|assistant", "**/*.{txt,md}");
            Assert.Contains("src/a.txt:1: worktree content", result);
        }

        [Fact]
        public void SessionRoot_UsesSessionFileLimit()
        {
            Write("agent1/big.log", new string('x', 2000));
            Assert.Contains("too large", _tools.ReadFile("session:agent1", "big.log"));
        }

        [Fact]
        public void CodeAssistantRoot_IsOmittedWhenFolderMissing()
        {
            var roots = MultiRootReadOnlyTools.CreateRoots(Path.Combine(_parent, "worktree"), Path.Combine(_parent, "missing"), [], new PlannerOptions());
            Assert.Equal(["worktree"], roots.Keys);
        }
    }
}
