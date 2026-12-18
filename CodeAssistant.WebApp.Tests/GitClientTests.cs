using CodeAssistant.Lib.Implementation;
using Xunit;

namespace CodeAssistant.WebApp.Tests;

public class GitClientTests
{
    private static GitClient CreateInjectedClient(ImplementationGitFixture repo) =>
        new(new Dictionary<string, string>(repo.GitEnvironment) { ["GIT_AUTHOR_NAME"] = "Injected Author" });

    [Fact]
    public async Task InjectedEnvironment_AppliesToCommandsWithoutChangingProcessEnvironment()
    {
        string? before = Environment.GetEnvironmentVariable("GIT_AUTHOR_NAME");
        using var repo = new ImplementationGitFixture();
        var git = CreateInjectedClient(repo);
        File.WriteAllText(Path.Combine(repo.Root, "task.txt"), "changed\n");

        await git.CommitAsync(repo.Root, ["task.txt"], "msg");

        Assert.Equal("Injected Author", repo.Git(repo.Root, "log", "-1", "--format=%an").Trim());
        Assert.Equal(before, Environment.GetEnvironmentVariable("GIT_AUTHOR_NAME"));
    }

    [Fact]
    public async Task RunAsync_EnablesLongPathsOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var repo = new ImplementationGitFixture();
        var git = CreateInjectedClient(repo);

        Assert.Equal("true", (await git.OutputAsync(repo.Root, ["config", "--get", "core.longpaths"])).Trim());
    }

    [Fact]
    public async Task OutputAsync_UsesInjectedEnvironmentAndThrowsGitExceptionOnFailure()
    {
        using var repo = new ImplementationGitFixture();
        var git = CreateInjectedClient(repo);

        Assert.StartsWith("Injected Author <", await git.OutputAsync(repo.Root, ["var", "GIT_AUTHOR_IDENT"]));
        await Assert.ThrowsAsync<GitException>(() => git.OutputAsync(repo.Root, ["rev-parse", "--verify", "no-such-ref"]));
    }
}
