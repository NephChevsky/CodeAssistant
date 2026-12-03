using CodeAssistant.Lib.Planning;
using CodeAssistant.Lib.Tools;
using Microsoft.Extensions.AI;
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

            string grep = tools.GrepSearch("needle", "**/*.{cs,razor}", ".");
            Assert.Contains("a.cs", grep);
            Assert.Contains("b.razor", grep);
            Assert.DoesNotContain("c.txt", grep);

            string files = tools.FileSearch("**/*.{cs,razor}", ".");
            Assert.Contains("a.cs", files);
            Assert.Contains("b.razor", files);
            Assert.DoesNotContain("c.txt", files);

            Assert.StartsWith("Error: ", tools.FileSearch("{a,b}{a,b}{a,b}{a,b}{a,b}{a,b}{a,b}{a,b}{a,b}", "."));
        }

        private ReadOnlyRepositoryTools CreateGrepRepository()
        {
            Write("src/a.cs", "class Alpha {}");
            Write("src/b.razor", "<p>Beta</p>");
            Write("node_modules/pkg/index.js", "module.exports = 'needle';");
            Write("big.txt", "start " + new string('x', 2000));
            Directory.CreateDirectory(_root);
            File.WriteAllBytes(Path.Combine(_root, "data.bin"), [0x41, 0x00, 0x42]);
            PlannerOptions options = new() { MaxFileBytes = 1000 };
            return new ReadOnlyRepositoryTools(new RepositorySandbox(_root, options.ExcludedDirectories), options);
        }

        private void Write(string relative, string content)
        {
            string path = Path.Combine(_root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        [Fact]
        public void Grep_QueryIsAlwaysRegex()
        {
            string result = CreateGrepRepository().GrepSearch("Alpha|Beta");
            Assert.Contains("src/a.cs:1: ", result);
            Assert.Contains("src/b.razor:1: ", result);
        }

        [Fact]
        public void Grep_InvalidRegex_ReturnsError()
        {
            string result = CreateGrepRepository().GrepSearch("(");
            Assert.StartsWith("Error: invalid regular expression: ", result);
            Assert.Contains("with a backslash", result);
            Assert.DoesNotContain("No matches.", result);
        }

        [Fact]
        public void Grep_BraceIncludePattern_MatchesBothExtensions()
        {
            string result = CreateGrepRepository().GrepSearch("Alpha|Beta", "**/*.{cs,razor}");
            Assert.Contains("src/a.cs:1: ", result);
            Assert.Contains("src/b.razor:1: ", result);
        }

        [Fact]
        public void Grep_FileTarget_SearchesOnlyThatFile()
        {
            string result = CreateGrepRepository().GrepSearch("Alpha|Beta", "**/*.txt", "src/a.cs");
            Assert.Contains("src/a.cs:1: ", result);
            Assert.DoesNotContain("b.razor", result);
        }

        [Fact]
        public void Grep_RootSearch_SkipsExcludedFolders_ExplicitTargetSearchesThem()
        {
            ReadOnlyRepositoryTools tools = CreateGrepRepository();

            string root = tools.GrepSearch("needle");
            Assert.StartsWith("No matches.", root);
            Assert.Contains("Excluded folders not searched: node_modules (name one as directory to search it).", root);

            Assert.Contains("node_modules/pkg/index.js:1: ", tools.GrepSearch("needle", directory: "node_modules"));
        }

        [Fact]
        public void Grep_EmptyResult_SummarizesCounts()
        {
            ReadOnlyRepositoryTools tools = CreateGrepRepository();

            string all = tools.GrepSearch("zzz");
            Assert.StartsWith("No matches." + Environment.NewLine, all);
            Assert.Contains("Searched 2 file(s) in .", all);
            Assert.Contains("Skipped 1 binary file(s) and 1 file(s) larger than 1000 bytes.", all);
            Assert.DoesNotContain("includePattern", all);

            string filtered = tools.GrepSearch("zzz", "**/*.cs");
            Assert.Contains("Searched 1 file(s) in .", filtered);
            Assert.Contains("3 file(s) did not match includePattern '**/*.cs'.", filtered);
            Assert.DoesNotContain("Skipped", filtered);

            string none = tools.GrepSearch("zzz", "**/*.none", "src");
            Assert.StartsWith("No matches." + Environment.NewLine + "No files were searched: ", none);
            Assert.Contains("2 file(s) did not match includePattern '**/*.none'.", none);
        }

        [Fact]
        public void FileSearch_BraceGlob_ReturnsBothFiles()
        {
            string result = CreateGrepRepository().FileSearch("**/*.{cs,razor}");
            Assert.Contains("src/a.cs", result);
            Assert.Contains("src/b.razor", result);
        }

        [Fact]
        public void FileSearch_FileTarget_ReturnsFileByNameOrRelativePath()
        {
            ReadOnlyRepositoryTools tools = CreateGrepRepository();
            Assert.Equal("src/a.cs" + Environment.NewLine, tools.FileSearch("*.cs", "src/a.cs"));
            Assert.Equal("src/a.cs" + Environment.NewLine, tools.FileSearch("**/a.cs", "src/a.cs"));
            Assert.StartsWith("No files found.", tools.FileSearch("*.razor", "src/a.cs"));
        }

        [Fact]
        public void FileSearch_RootSkipsExcludedFolders_ExplicitTargetReturnsFile()
        {
            ReadOnlyRepositoryTools tools = CreateGrepRepository();

            string root = tools.FileSearch("**/*.js");
            Assert.StartsWith("No files found." + Environment.NewLine, root);
            Assert.Contains("Scanned 4 file(s) in .", root);
            Assert.Contains("Excluded folders not searched: node_modules", root);

            Assert.Contains("node_modules/pkg/index.js", tools.FileSearch("**/*.js", "node_modules"));
        }

        [Fact]
        public void ListDirAndReadFile_AccessExcludedPaths()
        {
            ReadOnlyRepositoryTools tools = CreateGrepRepository();
            Write(".git/HEAD", "ref: refs/heads/main");

            Assert.Contains("pkg/", tools.ListDir("node_modules"));
            Assert.Contains("1: ref: refs/heads/main", tools.ReadFile(".git/HEAD"));
            Assert.Contains("needle", tools.ReadFile("node_modules/pkg/index.js"));
        }

        [Fact]
        public void Grep_MissingTarget_ReturnsError()
        {
            Assert.Equal("Error: 'missing' does not exist.", CreateGrepRepository().GrepSearch("x", directory: "missing"));
        }

        [Fact]
        public async Task GrepFunction_IgnoresExtraIsRegexArgument()
        {
            CreateGrepRepository();
            PlannerOptions options = new();
            AIFunction grep = ReadOnlyRepositoryTools.Create(new RepositorySandbox(_root, options.ExcludedDirectories), options)
                .Single(f => f.Name == ReadOnlyRepositoryTools.GrepSearchName);

            object? result = await grep.InvokeAsync(new AIFunctionArguments { ["query"] = "Alpha|Beta", ["isRegex"] = true });

            string text = result?.ToString() ?? string.Empty;
            Assert.Contains("src/a.cs:1: ", text);
            Assert.Contains("src/b.razor:1: ", text);
            Assert.DoesNotContain("isRegex", grep.JsonSchema.ToString());
        }
    }
}
