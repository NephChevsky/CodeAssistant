using CodeAssistant.Lib.Implementation;
using LLMLib;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public class McpServerSelectorTests
    {
        private static McpServerOptions Local(string name = "srv") => new()
        {
            Name = name,
            Repositories = ["*"],
            Roles = [AgentRole.Implementer],
            Type = LLMMcpServerType.Local,
            Command = "npx",
        };

        [Theory]
        [InlineData("Repo")]
        [InlineData("repo")]
        [InlineData("REPO")]
        public void Select_MatchesRepositoryCaseInsensitively(string configured)
        {
            McpServerOptions server = Local();
            server.Repositories = [configured];

            IReadOnlyList<LLMMcpServer>? result = McpServerSelector.Select([server], "Repo", AgentRole.Implementer);

            Assert.NotNull(result);
            Assert.Single(result);
        }

        [Fact]
        public void Select_StarMatchesEveryRepository()
        {
            IReadOnlyList<LLMMcpServer>? result = McpServerSelector.Select([Local()], "Anything", AgentRole.Implementer);

            Assert.NotNull(result);
            Assert.Single(result);
        }

        [Fact]
        public void Select_ReturnsNullForOtherRepository()
        {
            McpServerOptions server = Local();
            server.Repositories = ["Other"];

            Assert.Null(McpServerSelector.Select([server], "Repo", AgentRole.Implementer));
        }

        [Fact]
        public void Select_ReturnsNullForRoleNotListed()
        {
            Assert.Null(McpServerSelector.Select([Local()], "Repo", AgentRole.Reviewer));
        }

        [Fact]
        public void Select_MapsAllFields()
        {
            McpServerOptions server = new()
            {
                Name = "full",
                Repositories = ["*"],
                Roles = [AgentRole.Reporter],
                Type = LLMMcpServerType.Sse,
                Command = "cmd",
                Args = ["a", "b"],
                Env = new() { ["K"] = "V" },
                WorkingDirectory = "/work",
                Url = "https://example.com/sse",
                Headers = new() { ["H"] = "X" },
                Timeout = TimeSpan.FromSeconds(7),
            };

            LLMMcpServer mapped = Assert.Single(McpServerSelector.Select([server], "Repo", AgentRole.Reporter)!);

            Assert.Equal("full", mapped.Name);
            Assert.Equal(LLMMcpServerType.Sse, mapped.Type);
            Assert.Equal("cmd", mapped.Command);
            Assert.Equal(server.Args, mapped.Args);
            Assert.Equal(server.Env, mapped.Env);
            Assert.Equal("/work", mapped.WorkingDirectory);
            Assert.Equal("https://example.com/sse", mapped.Url);
            Assert.Equal(server.Headers, mapped.Headers);
            Assert.Equal(TimeSpan.FromSeconds(7), mapped.Timeout);
        }

        [Fact]
        public void Validate_AcceptsValidEntries()
        {
            McpServerOptions remote = Local("remote");
            remote.Type = LLMMcpServerType.Http;
            remote.Url = "http://localhost:1234/mcp";

            McpServerSelector.Validate([Local(), remote]);
        }

        public static TheoryData<string, McpServerOptions[]> InvalidEntries()
        {
            McpServerOptions Mutate(Action<McpServerOptions> change, string name = "bad")
            {
                McpServerOptions s = Local(name);
                change(s);
                return s;
            }

            return new()
            {
                { "bad", [Mutate(s => s.Name = "bad name")] },
                { "OK", [Local("ok"), Mutate(s => s.Name = "OK")] },
                { "bad", [Mutate(s => s.Repositories = [])] },
                { "bad", [Mutate(s => s.Repositories = ["  "])] },
                { "bad", [Mutate(s => s.Roles = [])] },
                { "bad", [Mutate(s => s.Roles = [(AgentRole)99])] },
                { "bad", [Mutate(s => s.Type = (LLMMcpServerType)99)] },
                { "bad", [Mutate(s => s.Command = " ")] },
                { "bad", [Mutate(s => { s.Type = LLMMcpServerType.Http; s.Url = null; })] },
                { "bad", [Mutate(s => { s.Type = LLMMcpServerType.Sse; s.Url = "/relative"; })] },
                { "bad", [Mutate(s => { s.Type = LLMMcpServerType.Http; s.Url = "ftp://host/x"; })] },
            };
        }

        [Theory]
        [MemberData(nameof(InvalidEntries))]
        public void Validate_RejectsInvalidEntryNamingIt(string name, McpServerOptions[] servers)
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => McpServerSelector.Validate(servers));

            Assert.Contains(name, ex.Message);
        }

        [Fact]
        public void Validate_BlankNameIsReportedByPosition()
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(
                () => McpServerSelector.Validate([Local("a"), Local(" ")]));

            Assert.Contains("#1", ex.Message);
        }
    }
}
