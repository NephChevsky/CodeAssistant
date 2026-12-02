using CodeAssistant.Lib.Implementation;
using Xunit;

namespace CodeAssistant.WebApp.Tests;

[Collection("Isolated git environment")]
public sealed class BranchComparerTests
{
    private static void Commit(ImplementationGitFixture repo, string file, string content, string message)
    {
        File.WriteAllText(Path.Combine(repo.Root, file), content);
        repo.Git(repo.Root, "add", ".");
        repo.Git(repo.Root, "commit", "-m", message);
    }

    [Fact]
    public async Task Compare_UsesThreeDotSemantics()
    {
        using var repo = new ImplementationGitFixture();
        repo.Git(repo.Root, "checkout", "-b", "feature");
        Commit(repo, "task.txt", "initial\nchanged\n", "feature change");
        File.WriteAllText(Path.Combine(repo.Root, "added.txt"), "new\n");
        repo.Git(repo.Root, "add", ".");
        repo.Git(repo.Root, "commit", "--amend", "--no-edit");
        repo.Git(repo.Root, "checkout", "main");
        Commit(repo, "other.txt", "initial\nmain only\n", "main change");

        var result = await new BranchComparer(repo.Options).CompareAsync(repo.Root, "main", "feature", CancellationToken.None);

        Assert.Contains("task.txt", result.Patch);
        Assert.Contains("added.txt", result.Patch);
        Assert.DoesNotContain("other.txt", result.Patch);
        Assert.Equal(1, result.Commits);
        Assert.Equal(2, result.FilesChanged);
        Assert.Equal(2, result.Insertions);
        Assert.Equal(0, result.Deletions);
        Assert.False(result.Truncated);
        Assert.Equal(repo.Git(repo.Root, "merge-base", "main", "feature").Trim(), result.MergeBase);
    }

    [Fact]
    public async Task Compare_SameBranch_IsEmpty()
    {
        using var repo = new ImplementationGitFixture();
        var result = await new BranchComparer(repo.Options).CompareAsync(repo.Root, "main", "main", CancellationToken.None);
        Assert.Equal(string.Empty, result.Patch);
        Assert.Equal(0, result.FilesChanged);
        Assert.Equal(0, result.Commits);
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("--output=x")]
    [InlineData("-x")]
    [InlineData("   ")]
    public async Task Compare_RejectsBadNamesWithoutSideEffects(string name)
    {
        using var repo = new ImplementationGitFixture();
        var comparer = new BranchComparer(repo.Options);
        await Assert.ThrowsAsync<ArgumentException>(() => comparer.CompareAsync(repo.Root, "main", name, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => comparer.CompareAsync(repo.Root, name, "main", CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(repo.Root, "x")));
        Assert.False(File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "x")));
    }

    [Fact]
    public async Task Compare_TruncatesAtFileBoundary()
    {
        using var repo = new ImplementationGitFixture();
        repo.Git(repo.Root, "checkout", "-b", "feature");
        File.WriteAllText(Path.Combine(repo.Root, "task.txt"), "initial\nchanged\n");
        File.WriteAllText(Path.Combine(repo.Root, "other.txt"), "initial\nchanged\n");
        repo.Git(repo.Root, "add", ".");
        repo.Git(repo.Root, "commit", "-m", "two files");

        string full = (await new BranchComparer(repo.Options).CompareAsync(repo.Root, "main", "feature", CancellationToken.None)).Patch;
        int firstLength = full.IndexOf("\ndiff --git ", StringComparison.Ordinal) + 1;
        Assert.True(firstLength > 0);

        repo.Options.MaxComparePatchChars = firstLength + 5;
        var result = await new BranchComparer(repo.Options).CompareAsync(repo.Root, "main", "feature", CancellationToken.None);

        Assert.True(result.Truncated);
        Assert.Equal(1, CountOccurrences(result.Patch, "diff --git "));
        Assert.Equal(full[..firstLength], result.Patch);
        Assert.EndsWith("\n", result.Patch);
        Assert.Equal(2, result.FilesChanged);
    }

    [Fact]
    public async Task ListBranches_AndCurrentBranch()
    {
        using var repo = new ImplementationGitFixture();
        repo.Git(repo.Root, "branch", "feature");
        var comparer = new BranchComparer(repo.Options);

        var list = await comparer.ListBranchesAsync(repo.Root, CancellationToken.None);
        Assert.Contains("main", list.Branches);
        Assert.Contains("feature", list.Branches);
        Assert.Equal("main", list.CurrentBranch);

        repo.Git(repo.Root, "checkout", "--detach");
        Assert.Null(await comparer.GetCurrentBranchAsync(repo.Root, CancellationToken.None));
    }

    [Fact]
    public async Task Compare_UnrelatedHistory_Throws()
    {
        using var repo = new ImplementationGitFixture();
        repo.Git(repo.Root, "checkout", "--orphan", "orphan");
        repo.Git(repo.Root, "rm", "-rf", ".");
        Commit(repo, "solo.txt", "solo\n", "orphan commit");
        repo.Git(repo.Root, "checkout", "main");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new BranchComparer(repo.Options).CompareAsync(repo.Root, "main", "orphan", CancellationToken.None));
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0, index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0) { count++; index += value.Length; }
        return count;
    }
}
