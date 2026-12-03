using CodeAssistant.Lib.Planning;
using CodeAssistant.Lib.Tools;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public sealed class ReadOnlyRepositoryToolsTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "ReadOnlyRepositoryToolsTests-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }

        [Fact]
        public void ExpandBraces_SingleGroup()
        {
            Assert.Equal(["**/*.cs", "**/*.razor"], ReadOnlyRepositoryTools.ExpandBraces("**/*.{cs,razor}"));
        }

        [Fact]
        public void ExpandBraces_MultipleGroups()
        {
            Assert.Equal(
                ["src/a/*.x", "src/a/*.y", "src/b/*.x", "src/b/*.y"],
                ReadOnlyRepositoryTools.ExpandBraces("src/{a,b}/*.{x,y}"));
        }

        [Fact]
        public void ExpandBraces_NestedGroups()
        {
            Assert.Equal(["a", "bc", "bd"], ReadOnlyRepositoryTools.ExpandBraces("{a,b{c,d}}"));
        }

        [Fact]
        public void ExpandBraces_EmptyAlternative()
        {
            Assert.Equal(["*.cs", "*."], ReadOnlyRepositoryTools.ExpandBraces("*.{cs,}"));
        }

        [Theory]
        [InlineData("{a}")]
        [InlineData("*.{cs,razor")]
        [InlineData("*.cs}")]
        [InlineData("plain")]
        public void ExpandBraces_KeepsLiteralOrUnbalanced(string pattern)
        {
            Assert.Equal([pattern], ReadOnlyRepositoryTools.ExpandBraces(pattern));
        }

        [Fact]
        public void ExpandBraces_AtCap_Works()
        {
            string pattern = "{a,b}{a,b}{a,b}{a,b}{a,b}{a,b}{a,b}{a,b}";
            Assert.Equal(256, ReadOnlyRepositoryTools.ExpandBraces(pattern).Count);
        }

        [Fact]
        public void ExpandBraces_OverCap_Throws()
        {
            ArgumentException ex = Assert.Throws<ArgumentException>(() => ReadOnlyRepositoryTools.ExpandBraces("{a,b}{a,b}{a,b}{a,b}{a,b}{a,b}{a,b}{a,b}{a,b}"));
            Assert.Equal("Glob pattern expands to more than 256 patterns.", ex.Message);
        }

        [Fact]
        public void GrepAndFileSearch_SupportBraces()
        {
            Directory.CreateDirectory(_root);
            File.WriteAllText(Path.Combine(_root, "a.cs"), "needle");
            File.WriteAllText(Path.Combine(_root, "b.razor"), "needle");
            File.WriteAllText(Path.Combine(_root, "c.txt"), "needle");
            PlannerOptions options = new();
            ReadOnlyRepositoryTools tools = new(new RepositorySandbox(_root, options.ExcludedDirectories), options);

            string grep = tools.GrepSearch("needle", false, "**/*.{cs,razor}", ".");
            Assert.Contains("a.cs", grep);
            Assert.Contains("b.razor", grep);
            Assert.DoesNotContain("c.txt", grep);

            string files = tools.FileSearch("**/*.{cs,razor}", ".");
            Assert.Contains("a.cs", files);
            Assert.Contains("b.razor", files);
            Assert.DoesNotContain("c.txt", files);

            Assert.StartsWith("Error: ", tools.FileSearch("{a,b}{a,b}{a,b}{a,b}{a,b}{a,b}{a,b}{a,b}{a,b}", "."));
        }
    }
}
