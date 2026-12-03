using System.Globalization;
using System.Text.RegularExpressions;

namespace CodeAssistant.Lib.Implementation
{
    public sealed record BranchList(IReadOnlyList<string> Branches, string? CurrentBranch);

    public sealed record BranchComparison(string BaseBranch, string HeadBranch, string MergeBase, string HeadCommit,
        int Commits, int FilesChanged, int Insertions, int Deletions, string Patch, bool Truncated);

    /// <summary>Read-only three-dot comparison of local branches.</summary>
    public sealed class BranchComparer(ImplementationOptions options)
    {
        private const string FileBoundary = "\ndiff --git ";
        private readonly GitClient _git = new(options.GitEnvironment);

        public async Task<BranchList> ListBranchesAsync(string repo, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var branches = await _git.ListLocalBranchesAsync(repo);
                cancellationToken.ThrowIfCancellationRequested();
                return new BranchList(branches, await _git.GetCurrentBranchAsync(repo));
            }
            catch (GitException ex)
            {
                throw Wrap(ex);
            }
        }

        public async Task<string?> GetCurrentBranchAsync(string repo, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await _git.GetCurrentBranchAsync(repo);
            }
            catch (GitException ex)
            {
                throw Wrap(ex);
            }
        }

        public async Task<bool> BranchExistsAsync(string repo, string branch, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsValidName(branch)) return false;
            try
            {
                return await _git.BranchExistsAsync(repo, branch);
            }
            catch (GitException ex)
            {
                throw Wrap(ex);
            }
        }

        public async Task<BranchComparison> CompareAsync(string repo, string baseBranch, string headBranch, CancellationToken cancellationToken)
        {
            if (!IsValidName(baseBranch) || !IsValidName(headBranch)) throw new ArgumentException("Invalid branch name.");
            try
            {
                foreach (var name in new[] { baseBranch, headBranch })
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!await _git.BranchExistsAsync(repo, name)) throw new ArgumentException($"Unknown branch '{name}'.");
                }

                string baseRef = "refs/heads/" + baseBranch, headRef = "refs/heads/" + headBranch;
                cancellationToken.ThrowIfCancellationRequested();
                string mergeBase;
                try
                {
                    mergeBase = await _git.MergeBaseAsync(repo, baseRef, headRef);
                }
                catch (GitException ex) when (string.IsNullOrWhiteSpace(ex.Output))
                {
                    throw new InvalidOperationException("The branches have no common history.");
                }
                if (mergeBase.Length == 0) throw new InvalidOperationException("The branches have no common history.");

                cancellationToken.ThrowIfCancellationRequested();
                string headCommit = await _git.ResolveRefAsync(repo, headRef);
                int commits = await _git.CountCommitsAsync(repo, mergeBase, headRef);
                cancellationToken.ThrowIfCancellationRequested();
                var (files, insertions, deletions) = ParseShortStat(await _git.ShortStatAsync(repo, mergeBase, headRef));
                cancellationToken.ThrowIfCancellationRequested();
                string patch = await _git.ThreeDotDiffAsync(repo, mergeBase, headRef);
                (patch, bool truncated) = Truncate(patch, options.MaxComparePatchChars);
                return new BranchComparison(baseBranch, headBranch, mergeBase, headCommit, commits, files, insertions, deletions, patch, truncated);
            }
            catch (GitException ex)
            {
                throw Wrap(ex);
            }
        }

        private static bool IsValidName(string? name) =>
            !string.IsNullOrWhiteSpace(name) && name[0] != '-' && !name.Any(char.IsControl);

        private static InvalidOperationException Wrap(GitException ex) =>
            new(string.IsNullOrWhiteSpace(ex.Output) ? ex.Message : ex.Output.Trim(), ex);

        private static (int Files, int Insertions, int Deletions) ParseShortStat(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return (0, 0, 0);
            return (Extract(output, @"(\d+) files? changed"), Extract(output, @"(\d+) insertions?\(\+\)"), Extract(output, @"(\d+) deletions?\(-\)"));

            static int Extract(string text, string pattern)
            {
                var match = Regex.Match(text, pattern);
                return match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            }
        }

        private static (string Patch, bool Truncated) Truncate(string patch, int limit)
        {
            if (patch.Length <= limit) return (patch, false);
            if (limit <= 0) return (string.Empty, true);
            int boundary = patch.LastIndexOf(FileBoundary, Math.Min(patch.Length - 1, limit + FileBoundary.Length - 2), StringComparison.Ordinal);
            if (boundary >= 0) return (patch[..(boundary + 1)], true);
            int newline = patch.LastIndexOf('\n', limit - 1);
            return (newline >= 0 ? patch[..(newline + 1)] : string.Empty, true);
        }
    }
}
