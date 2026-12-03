using System.ComponentModel;
using CodeAssistant.Lib.Planning;
using Microsoft.Extensions.AI;

namespace CodeAssistant.Lib.Tools
{
    /// <summary>
    /// Read-only file system tools over several named roots. Same tools as <see cref="ReadOnlyRepositoryTools"/> with a required <c>root</c> parameter.
    /// Roots named <c>session:*</c> use <c>maxSessionLogFileBytes</c> as file size limit.
    /// </summary>
    public sealed class MultiRootReadOnlyTools
    {
        public const string WorktreeRoot = "worktree";
        public const string CodeAssistantRoot = "codeassistant";
        public const string SessionRootPrefix = "session:";
        public const string PlanningSessionRoot = SessionRootPrefix + "planning";

        private const string RootDescription = "Name of the root to access. See the list of roots in the instructions.";

        private readonly IReadOnlyDictionary<string, RepositorySandbox> _roots;
        private readonly PlannerOptions _options;
        private readonly int _maxSessionLogFileBytes;
        private readonly Action<string, string>? _onInvoked;

        public MultiRootReadOnlyTools(IReadOnlyDictionary<string, RepositorySandbox> roots, PlannerOptions options, int maxSessionLogFileBytes, Action<string, string>? onInvoked = null)
        {
            _roots = roots;
            _options = options;
            _maxSessionLogFileBytes = maxSessionLogFileBytes;
            _onInvoked = onInvoked;
        }

        /// <summary>
        /// Builds the sandboxes of the standard roots. The codeassistant root is left out when its folder does not exist;
        /// session roots expose no excluded directories (so bin folders are visible).
        /// </summary>
        public static Dictionary<string, RepositorySandbox> CreateRoots(string worktreePath, string? codeAssistantPath, IEnumerable<KeyValuePair<string, string>> sessionDirectories, PlannerOptions options)
        {
            Dictionary<string, RepositorySandbox> roots = new(StringComparer.Ordinal)
            {
                [WorktreeRoot] = new RepositorySandbox(worktreePath, options.ExcludedDirectories),
            };

            if (codeAssistantPath is not null && Directory.Exists(codeAssistantPath))
            {
                roots[CodeAssistantRoot] = new RepositorySandbox(codeAssistantPath, options.ExcludedDirectories);
            }

            foreach ((string name, string directory) in sessionDirectories)
            {
                roots[name.StartsWith(SessionRootPrefix, StringComparison.Ordinal) ? name : SessionRootPrefix + name] = new RepositorySandbox(directory, []);
            }

            return roots;
        }

        public static IReadOnlyList<AIFunction> Create(IReadOnlyDictionary<string, RepositorySandbox> roots, PlannerOptions options, int maxSessionLogFileBytes, Action<string, string>? onInvoked = null)
        {
            MultiRootReadOnlyTools tools = new(roots, options, maxSessionLogFileBytes, onInvoked);
            return
            [
                AIFunctionFactory.Create(tools.ListDir, ReadOnlyRepositoryTools.ListDirName, "List the files and directories of a directory in a root. Directories end with '/'."),
                AIFunctionFactory.Create(tools.ReadFile, ReadOnlyRepositoryTools.ReadFileName, "Read a range of lines of a text file in a root. Lines are prefixed with their 1-based number."),
                AIFunctionFactory.Create(tools.GrepSearch, ReadOnlyRepositoryTools.GrepSearchName, "Search the text files of a directory tree, or a single file, in a root for a query. The query is always a case-insensitive regular expression. Returns 'path:line: text' matches, or 'No matches.' with a summary of what was searched and skipped."),
                AIFunctionFactory.Create(tools.FileSearch, ReadOnlyRepositoryTools.FileSearchName, "Find the files of a directory tree in a root whose path relative to that directory matches a glob pattern, e.g. '**/*.cs', '**/*.{cs,razor}' or 'src/**/Program.cs'."),
            ];
        }

        public string ListDir(
            [Description(RootDescription)] string root,
            [Description("Directory path relative to the root. Defaults to the root.")] string path = ".")
        {
            _onInvoked?.Invoke(ReadOnlyRepositoryTools.ListDirName, $"{root}:{path}");
            return TryGetRoot(root, out RepositorySandbox sandbox, out string error) ? ReadOnlyRepositoryTools.ListDirCore(sandbox, path) : error;
        }

        public string ReadFile(
            [Description(RootDescription)] string root,
            [Description("File path relative to the root.")] string path,
            [Description("First line to read, 1-based.")] int startLine = 1,
            [Description("Last line to read, inclusive. Defaults to the end of the file, within the line limit.")] int? endLine = null)
        {
            _onInvoked?.Invoke(ReadOnlyRepositoryTools.ReadFileName, endLine is null ? $"{root}:{path} from line {startLine}" : $"{root}:{path} lines {startLine}-{endLine}");
            return TryGetRoot(root, out RepositorySandbox sandbox, out string error) ? ReadOnlyRepositoryTools.ReadFileCore(sandbox, LimitsFor(root), path, startLine, endLine) : error;
        }

        public string GrepSearch(
            [Description(RootDescription)] string root,
            [Description(ReadOnlyRepositoryTools.GrepQueryDescription)] string query,
            [Description(ReadOnlyRepositoryTools.GrepIncludePatternDescription)] string? includePattern = null,
            [Description("File or directory to search (directories recursively), relative to the root. Defaults to the root. Excluded folders such as node_modules, bin, obj and .git are skipped unless named here.")] string directory = ".")
        {
            _onInvoked?.Invoke(ReadOnlyRepositoryTools.GrepSearchName, (includePattern is null ? query : $"{query} in {includePattern}") + $" ({root}:{directory})");
            return TryGetRoot(root, out RepositorySandbox sandbox, out string error) ? ReadOnlyRepositoryTools.GrepSearchCore(sandbox, LimitsFor(root), query, includePattern, directory) : error;
        }

        public string FileSearch(
            [Description(RootDescription)] string root,
            [Description("Glob pattern matched against paths relative to the searched directory, e.g. '**/*.csproj' or '**/*.{cs,razor}'.")] string pattern,
            [Description("File or directory to search (directories recursively), relative to the root. Defaults to the root. Excluded folders such as node_modules, bin, obj and .git are skipped unless named here.")] string directory = ".")
        {
            _onInvoked?.Invoke(ReadOnlyRepositoryTools.FileSearchName, $"{pattern} ({root}:{directory})");
            return TryGetRoot(root, out RepositorySandbox sandbox, out string error) ? ReadOnlyRepositoryTools.FileSearchCore(sandbox, LimitsFor(root), pattern, directory) : error;
        }

        private ReadOnlyRepositoryTools.Limits LimitsFor(string root)
        {
            ReadOnlyRepositoryTools.Limits limits = ReadOnlyRepositoryTools.Limits.From(_options);
            return root.Trim().StartsWith(SessionRootPrefix, StringComparison.Ordinal) ? limits with { MaxFileBytes = _maxSessionLogFileBytes } : limits;
        }

        private bool TryGetRoot(string? root, out RepositorySandbox sandbox, out string error)
        {
            if (root is not null && _roots.TryGetValue(root.Trim(), out RepositorySandbox? found))
            {
                sandbox = found;
                error = string.Empty;
                return true;
            }

            sandbox = null!;
            error = $"Error: unknown root '{root}'. Valid roots: {string.Join(", ", _roots.Keys.Order(StringComparer.Ordinal))}.";
            return false;
        }
    }
}
