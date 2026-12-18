using CodeAssistant.Lib.Implementation;
using CodeAssistant.WebApp.Services;
using LLMLib;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public class McpServerConfigurationTests
    {
        private static IConfiguration Build(Dictionary<string, string?> values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        [Fact]
        public void Read_BindsLocalEntry()
        {
            IConfiguration configuration = Build(new()
            {
                ["Implementation:McpServers:0:Name"] = "repo-tools",
                ["Implementation:McpServers:0:Repositories:0"] = "CodeAssistant",
                ["Implementation:McpServers:0:Roles:0"] = "implementer",
                ["Implementation:McpServers:0:Roles:1"] = "reviewer",
                ["Implementation:McpServers:0:Type"] = "local",
                ["Implementation:McpServers:0:Command"] = "npx",
                ["Implementation:McpServers:0:Args:0"] = "-y",
                ["Implementation:McpServers:0:Args:1"] = "some-server",
                ["Implementation:McpServers:0:Env:TOKEN"] = "abc",
                ["Implementation:McpServers:0:WorkingDirectory"] = "C:\\work",
                ["Implementation:McpServers:0:Timeout"] = "00:01:00",
            });

            McpServerOptions server = Assert.Single(McpServerConfiguration.Read(configuration));

            Assert.Equal("repo-tools", server.Name);
            Assert.Equal(["CodeAssistant"], server.Repositories);
            Assert.Equal([AgentRole.Implementer, AgentRole.Reviewer], server.Roles);
            Assert.Equal(LLMMcpServerType.Local, server.Type);
            Assert.Equal("npx", server.Command);
            Assert.Equal(["-y", "some-server"], server.Args);
            Assert.Equal("abc", server.Env["TOKEN"]);
            Assert.Equal("C:\\work", server.WorkingDirectory);
            Assert.Equal(TimeSpan.FromMinutes(1), server.Timeout);
        }

        [Fact]
        public void Read_BindsHttpEntry()
        {
            IConfiguration configuration = Build(new()
            {
                ["Implementation:McpServers:0:Name"] = "remote",
                ["Implementation:McpServers:0:Repositories:0"] = "*",
                ["Implementation:McpServers:0:Roles:0"] = "Orchestrator",
                ["Implementation:McpServers:0:Type"] = "Http",
                ["Implementation:McpServers:0:Url"] = "https://example.com/mcp",
                ["Implementation:McpServers:0:Headers:Authorization"] = "Bearer x",
            });

            McpServerOptions server = Assert.Single(McpServerConfiguration.Read(configuration));

            Assert.Equal(LLMMcpServerType.Http, server.Type);
            Assert.Equal("https://example.com/mcp", server.Url);
            Assert.Equal("Bearer x", server.Headers["Authorization"]);
            Assert.Equal(["*"], server.Repositories);
            Assert.Equal([AgentRole.Orchestrator], server.Roles);
        }

        [Fact]
        public void Read_MissingSection_ReturnsEmptyList()
        {
            Assert.Empty(McpServerConfiguration.Read(Build([])));
        }

        [Fact]
        public void Read_UnknownRole_Throws()
        {
            IConfiguration configuration = Build(new()
            {
                ["Implementation:McpServers:0:Name"] = "bad",
                ["Implementation:McpServers:0:Roles:0"] = "wizard",["Implementation:McpServers:0:Type"] = "bogus",
            });

            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => McpServerConfiguration.Read(configuration));
            Assert.Contains("Invalid Implementation:McpServers configuration", ex.Message);
        }
    }
}
