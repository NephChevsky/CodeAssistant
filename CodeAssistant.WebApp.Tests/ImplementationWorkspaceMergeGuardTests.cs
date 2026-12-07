using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using Xunit;

namespace CodeAssistant.WebApp.Tests;

public sealed class ImplementationWorkspaceMergeGuardTests
{
    [Fact]
    public async Task Merge_OverlappingChangesInRepositoryPlansAreNotExcluded()
    {
        using var repo = new ImplementationGitFixture();
        Directory.CreateDirectory(Path.Combine(repo.Root, "Plans"));
        string file = Path.Combine(repo.Root, "Plans", "notes.txt");
        File.WriteAllText(file, "original\n");
        repo.Git(repo.Root, "add", "Plans/notes.txt");
        repo.Git(repo.Root, "commit", "-m", "Add existing repository file");
        var workspace = await repo.OpenAsync();
        File.WriteAllText(Path.Combine(workspace.WorktreePath, "Plans", "notes.txt"), "branch\n");
        await workspace.CommitTaskAsync(workspace.Plan.Phases[0].Tasks[0], ["Plans/notes.txt"]);
        File.WriteAllText(file, "local\n");
        var result = await workspace.MergeAsync();
        Assert.False(result.Succeeded);
        Assert.Contains("Plans/notes.txt", result.Output);
        Assert.Equal("local\n", File.ReadAllText(file));
        Assert.True(Directory.Exists(workspace.WorktreePath));
    }
}
