using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using CodeAssistant.Lib.Planning;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.FileSystemGlobbing;

namespace CodeAssistant.Lib.Tools
{
    /// <summary>Read-only file system tools. Every path goes through a <see cref="RepositorySandbox"/>.</summary>
    public sealed class ReadOnlyRepositoryTools
    {
        public const string ListDirName = "list_dir";
        public const string ReadFileName = "read_file";
        public const string GrepSearchName = "grep_search";
        public const string FileSearchName = "file_search";

        private const int MaxListEntries = 1000;
        private const int MaxLineLength = 300;
        private const int BinaryProbeBytes = 8000;
        private const int MaxListedExcludedDirectories = 10;
        private const string SearchDirectoryDescription = "File or directory to search (directories recursively), absolute or relative to the repository root. Defaults to the repository root; required when there is no repository root. Excluded folders such as node_modules, bin, obj and .git are skipped unless named here.";
        private const string SearchTargetDescription = "File or directory to search (directories recursively), absolute or relative to the repository root. Defaults to the repository root; required when there is no repository root. Excluded folders such as node_modules, bin, obj and .git are skipped unless named here.";
        internal const string GrepQueryDescription = "Case-insensitive regular expression (e.g. Foo|Bar, \\bName\\b). Plain words match as-is; escape special characters with a backslash to match them literally.";
        internal const string GrepIncludePatternDescription = "Optional glob restricting the searched files, relative to the searched directory, e.g. '**/*.cs' or '**/*.{cs,razor}'. Ignored when directory is a file.";

        private readonly RepositorySandbox _sandbox;
        private readonly PlannerOptions _options;
        private readonly Action<string, string>? _onInvoked;

        public ReadOnlyRepositoryTools(RepositorySandbox sandbox, PlannerOptions options, Action<string, string>? onInvoked = null)
        {
            _sandbox = sandbox;
            _options = options;
            _onInvoked = onInvoked;
        }

        public static IReadOnlyList<AIFunction> Create(RepositorySandbox sandbox, PlannerOptions options, Action<string, string>? onInvoked = null)
        {
            ReadOnlyRepositoryTools tools = new(sandbox, options, onInvoked);
            return
            [
                AIFunctionFactory.Create(tools.ListDir, ListDirName, "List the files and directories of a directory. Directories end with '/'."),
                AIFunctionFactory.Create(tools.ReadFile, ReadFileName, "Read a range of lines of a text file. Lines are prefixed with their 1-based number."),
                AIFunctionFactory.Create(tools.GrepSearch, GrepSearchName, "Search the text files of a directory tree, or a single file, for a query. The query is always a case-insensitive regular expression. Returns 'path:line: text' matches, or 'No matches.' with a summary of what was searched and skipped."),
                AIFunctionFactory.Create(tools.FileSearch, FileSearchName, "Find the files of a directory tree whose path relative to that directory matches a glob pattern, e.g. '**/*.cs', '**/*.{cs,razor}' or 'src/**/Program.cs'."),
            ];
        }

        public string ListDir([Description("Directory path, absolute or relative to the repository root. Defaults to the repository root, or to the list of drives when there is no repository root.")] string path = ".")
        {
            _onInvoked?.Invoke(ListDirName, path);
            return ListDirCore(_sandbox, path);
        }

        internal static string ListDirCore(RepositorySandbox sandbox, string path)
        {
            return Run(() =>
            {
                if (sandbox.Root is null && (string.IsNullOrWhiteSpace(path) || path.Trim() == "."))
                {
                    return string.Join(Environment.NewLine, DriveInfo.GetDrives().Where(d => d.IsReady).Select(d => d.RootDirectory.FullName));
                }

                string fullPath = sandbox.ResolveForRead(path);
                if (!Directory.Exists(fullPath))
                {
                    return $"Error: '{path}' is not a directory.";
                }

                List<FileSystemInfo> entries = [.. sandbox.ListDirectory(fullPath).Take(MaxListEntries + 1)];
                if (entries.Count == 0)
                {
                    return "(empty directory)";
                }

                StringBuilder result = new();
                foreach (FileSystemInfo entry in entries.Take(MaxListEntries))
                {
                    result.AppendLine(entry is DirectoryInfo ? entry.Name + "/" : entry.Name);
                }

                if (entries.Count > MaxListEntries)
                {
                    result.AppendLine($"... (truncated at {MaxListEntries} entries)");
                }

                return result.ToString();
            });
        }

        public string ReadFile(
            [Description("File path, absolute or relative to the repository root.")] string path,
            [Description("First line to read, 1-based.")] int startLine = 1,
            [Description("Last line to read, inclusive. Defaults to the end of the file, within the line limit.")] int? endLine = null)
        {
            _onInvoked?.Invoke(ReadFileName, endLine is null ? $"{path} from line {startLine}" : $"{path} lines {startLine}-{endLine}");
            return ReadFileCore(_sandbox, Limits.From(_options), path, startLine, endLine);
        }

        internal static string ReadFileCore(RepositorySandbox sandbox, Limits limits, string path, int startLine, int? endLine)
        {
            return Run(() =>
            {
                string fullPath = sandbox.ResolveForRead(path);
                FileInfo file = new(fullPath);
                if (!file.Exists)
                {
                    return $"Error: file '{path}' does not exist.";
                }

                if (file.Length > limits.MaxFileBytes)
                {
                    return $"Error: file '{path}' is too large ({file.Length} bytes, limit {limits.MaxFileBytes}).";
                }

                if (IsBinary(fullPath))
                {
                    return $"Error: file '{path}' is binary.";
                }

                string[] lines = File.ReadAllLines(fullPath);
                int start = Math.Max(1, startLine);
                if (start > lines.Length)
                {
                    return $"Error: start line {start} is past the end of the file ({lines.Length} lines).";
                }

                int requestedEnd = Math.Min(endLine ?? lines.Length, lines.Length);
                int end = Math.Min(requestedEnd, start + limits.MaxReadLines - 1);
                StringBuilder result = new();
                result.AppendLine($"{sandbox.ToRelative(fullPath)} (lines {start}-{end} of {lines.Length})");
                for (int i = start; i <= end; i++)
                {
                    result.Append(i).Append(": ").AppendLine(lines[i - 1]);
                }

                if (end < requestedEnd)
                {
                    result.AppendLine($"... (truncated at {limits.MaxReadLines} lines, continue from line {end + 1})");
                }

                return result.ToString();
            });
        }

        public string GrepSearch(
            [Description(GrepQueryDescription)] string query,
            [Description(GrepIncludePatternDescription)] string? includePattern = null,
            [Description(SearchTargetDescription)] string directory = ".")
        {
            _onInvoked?.Invoke(GrepSearchName, (includePattern is null ? query : $"{query} in {includePattern}") + $" ({directory})");
            return GrepSearchCore(_sandbox, Limits.From(_options), query, includePattern, directory);
        }

        internal static string GrepSearchCore(RepositorySandbox sandbox, Limits limits, string query, string? includePattern, string directory)
        {
            return Run(() =>
            {
                if (string.IsNullOrEmpty(query))
                {
                    return "Error: query is empty.";
                }

                Regex regex;
                try
                {
                    regex = new(query, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, limits.RegexTimeout);
                }
                catch (ArgumentException ex)
                {
                    return $"Error: invalid regular expression: {ex.Message.TrimEnd('.')}. Escape special characters ( . ( ) [ ] {{ }} | * + ? ^ $ \\ ) with a backslash to search them literally.";
                }

                SearchTarget target = ResolveSearchTarget(sandbox, directory);
                Matcher? matcher = target.IsFile ? null : CreateMatcher(includePattern);
                StringBuilder result = new();
                int count = 0;
                int searched = 0;
                int leftOut = 0;
                int binary = 0;
                int tooLarge = 0;
                foreach (string fullPath in target.Files)
                {
                    if (matcher is not null && !matcher.Match(ToSearchRelative(target.Root, fullPath)).HasMatches)
                    {
                        leftOut++;
                        continue;
                    }

                    if (new FileInfo(fullPath).Length > limits.MaxFileBytes)
                    {
                        tooLarge++;
                        continue;
                    }

                    if (IsBinary(fullPath))
                    {
                        binary++;
                        continue;
                    }

                    searched++;
                    string relative = sandbox.ToRelative(fullPath);
                    int lineNumber = 0;
                    foreach (string line in File.ReadLines(fullPath))
                    {
                        lineNumber++;
                        if (!regex.IsMatch(line))
                        {
                            continue;
                        }

                        if (count == limits.MaxSearchResults)
                        {
                            result.AppendLine($"... (truncated at {limits.MaxSearchResults} matches)");
                            return result.ToString();
                        }

                        string text = line.Trim();
                        result.Append(relative).Append(':').Append(lineNumber).Append(": ").AppendLine(text.Length > MaxLineLength ? text[..MaxLineLength] + "..." : text);
                        count++;
                    }
                }

                if (count > 0)
                {
                    return result.ToString();
                }

                StringBuilder summary = new();
                summary.AppendLine("No matches.");
                string relativeTarget = sandbox.ToRelative(target.Path);
                summary.AppendLine(searched == 0
                    ? $"No files were searched: '{relativeTarget}' contains no file that could be searched."
                    : $"Searched {searched} file(s) in {relativeTarget}.");
                if (leftOut > 0)
                {
                    summary.AppendLine($"{leftOut} file(s) did not match includePattern '{includePattern}'.");
                }

                if (binary > 0 || tooLarge > 0)
                {
                    summary.AppendLine($"Skipped {binary} binary file(s) and {tooLarge} file(s) larger than {limits.MaxFileBytes} bytes.");
                }

                AppendExcludedDirectories(summary, sandbox, target.ExcludedDirectories);
                return summary.ToString();
            });
        }

        private static void AppendExcludedDirectories(StringBuilder summary, RepositorySandbox sandbox, IReadOnlyList<string> excludedDirectories)
        {
            if (excludedDirectories.Count == 0)
            {
                return;
            }

            string listed = string.Join(", ", excludedDirectories.Take(MaxListedExcludedDirectories).Select(sandbox.ToRelative));
            if (excludedDirectories.Count > MaxListedExcludedDirectories)
            {
                listed += $" ... and {excludedDirectories.Count - MaxListedExcludedDirectories} more";
            }

            summary.AppendLine($"Excluded folders not searched: {listed} (name one as directory to search it).");
        }

        public string FileSearch(
            [Description("Glob pattern matched against paths relative to the searched directory, e.g. '**/*.csproj' or '**/*.{cs,razor}'.")] string pattern,
            [Description(SearchDirectoryDescription)] string directory = ".")
        {
            _onInvoked?.Invoke(FileSearchName, $"{pattern} ({directory})");
            return FileSearchCore(_sandbox, Limits.From(_options), pattern, directory);
        }

        internal static string FileSearchCore(RepositorySandbox sandbox, Limits limits, string pattern, string directory)
        {
            return Run(() =>
            {
                Matcher matcher = CreateMatcher(pattern) ?? throw new ArgumentException("Pattern is empty.");
                SearchTarget target = ResolveSearchTarget(sandbox, directory);
                int scanned = 0;
                List<string> matches = [.. target.Files
                    .Where(p =>
                    {
                        scanned++;
                        return matcher.Match(ToSearchRelative(target.Root, p)).HasMatches;
                    })
                    .Select(sandbox.ToRelative)
                    .Take(limits.MaxSearchResults + 1)];
                if (matches.Count == 0)
                {
                    StringBuilder empty = new();
                    empty.AppendLine("No files found.");
                    empty.AppendLine($"Scanned {scanned} file(s) in {sandbox.ToRelative(target.Path)}.");
                    AppendExcludedDirectories(empty, sandbox, target.ExcludedDirectories);
                    return empty.ToString();
                }

                StringBuilder result = new();
                foreach (string match in matches.Take(limits.MaxSearchResults))
                {
                    result.AppendLine(match);
                }

                if (matches.Count > limits.MaxSearchResults)
                {
                    result.AppendLine($"... (truncated at {limits.MaxSearchResults} files)");
                }

                return result.ToString();
            });
        }

        internal readonly record struct Limits(int MaxFileBytes, int MaxReadLines, int MaxSearchResults, TimeSpan RegexTimeout)
        {
            public static Limits From(PlannerOptions options) => new(options.MaxFileBytes, options.MaxReadLines, options.MaxSearchResults, options.RegexTimeout);
        }

        /// <summary>
        /// Resolves a search target. <see cref="SearchTarget.Root"/> is the directory paths are matched relative to (the parent folder for a file).
        /// <see cref="SearchTarget.ExcludedDirectories"/> fills up while <see cref="SearchTarget.Files"/> is enumerated.
        /// </summary>
        private static SearchTarget ResolveSearchTarget(RepositorySandbox sandbox, string directory)
        {
            string fullPath = sandbox.ResolveForRead(directory);
            if (File.Exists(fullPath))
            {
                return new SearchTarget(fullPath, Path.GetDirectoryName(fullPath)!, true, [fullPath], []);
            }

            if (Directory.Exists(fullPath))
            {
                List<string> excluded = [];
                return new SearchTarget(fullPath, fullPath, false, sandbox.EnumerateFiles(fullPath, excluded.Add), excluded);
            }

            throw new ArgumentException($"'{directory}' does not exist.");
        }

        private sealed record SearchTarget(string Path, string Root, bool IsFile, IEnumerable<string> Files, List<string> ExcludedDirectories);

        private static string ToSearchRelative(string searchRoot, string fullPath)
        {
            return Path.GetRelativePath(searchRoot, fullPath).Replace(Path.DirectorySeparatorChar, '/');
        }

        private static Matcher? CreateMatcher(string? pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                return null;
            }

            Matcher matcher = new(OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            foreach (string expanded in ExpandBraces(pattern.Trim().TrimStart('/')))
            {
                matcher.AddInclude(expanded);
            }

            return matcher;
        }

        private const int MaxExpandedPatterns = 256;

        internal static IReadOnlyList<string> ExpandBraces(string pattern)
        {
            List<string> results = [];
            Expand(pattern, results);
            return results;
        }

        private static void Expand(string pattern, List<string> results)
        {
            for (int open = 0; open < pattern.Length; open++)
            {
                if (pattern[open] != '{')
                {
                    continue;
                }

                int depth = 0;
                int close = -1;
                List<int> commas = [];
                for (int i = open; i < pattern.Length && close < 0; i++)
                {
                    switch (pattern[i])
                    {
                        case '{':
                            depth++;
                            break;
                        case ',' when depth == 1:
                            commas.Add(i);
                            break;
                        case '}':
                            if (--depth == 0)
                            {
                                close = i;
                            }

                            break;
                    }
                }

                if (close < 0 || commas.Count == 0)
                {
                    continue;
                }

                string prefix = pattern[..open];
                string suffix = pattern[(close + 1)..];
                int start = open + 1;
                foreach (int end in commas.Append(close))
                {
                    Expand(prefix + pattern[start..end] + suffix, results);
                    start = end + 1;
                }

                return;
            }

            if (results.Count >= MaxExpandedPatterns)
            {
                throw new ArgumentException("Glob pattern expands to more than 256 patterns.");
            }

            results.Add(pattern);
        }

        private static bool IsBinary(string fullPath)
        {
            using FileStream stream = File.OpenRead(fullPath);
            Span<byte> buffer = stackalloc byte[BinaryProbeBytes];
            int read = stream.Read(buffer);
            return buffer[..read].Contains((byte)0);
        }

        private static string Run(Func<string> action)
        {
            try
            {
                return action();
            }
            catch (RegexMatchTimeoutException)
            {
                return "Error: the regular expression timed out. Use a simpler pattern.";
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException)
            {
                return "Error: " + ex.Message;
            }
        }
    }
}
