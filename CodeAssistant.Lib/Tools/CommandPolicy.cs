using System.Text;
using System.Text.RegularExpressions;

namespace CodeAssistant.Lib.Tools
{
    internal static class CommandPolicy
    {
        private const string DenialReason = "The app owns git operations; this command is not permitted.";

        private static readonly HashSet<string> DeniedGitCommands = new(StringComparer.OrdinalIgnoreCase)
        {
            "push", "remote", "fetch", "pull", "commit", "checkout", "switch", "reset", "rebase", "merge",
            "cherry-pick", "revert", "branch", "tag", "worktree", "stash", "clean"
        };

        private static readonly HashSet<string> GitOptionsWithValues = new(StringComparer.OrdinalIgnoreCase)
        {
            "-C", "-c", "--git-dir", "--work-tree", "--namespace", "--config-env", "--super-prefix", "--attr-source"
        };

        public static string? GetDenialReason(string command)
        {
            ArgumentNullException.ThrowIfNull(command);

            // PowerShell accepts several typographic quote characters; reject them conservatively.
            if (OperatingSystem.IsWindows() && command.IndexOfAny(['\u2018', '\u2019', '\u201A', '\u201B', '\u201C', '\u201D', '\u201E']) >= 0)
            {
                return DenialReason;
            }
            if (Regex.IsMatch(command, @"(?<![\w.\-])\.git(?![\w.\-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                return DenialReason;
            }

            List<string?> tokens = Tokenize(command);
            for (int i = 0; i < tokens.Count; i++)
            {
                string? token = tokens[i];
                if (token is null)
                {
                    continue;
                }
                if (Regex.IsMatch(token, @"(?<![\w.\-])\.git(?![\w.\-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                {
                    return DenialReason;
                }
                string executable = token.Replace('\\', '/').Split('/')[^1];
                if (executable.Equals("gh", StringComparison.OrdinalIgnoreCase) || executable.Equals("gh.exe", StringComparison.OrdinalIgnoreCase))
                {
                    return DenialReason;
                }

                if (!executable.Equals("git", StringComparison.OrdinalIgnoreCase) && !executable.Equals("git.exe", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int subcommand = i + 1;
                while (subcommand < tokens.Count && tokens[subcommand] is string option && option.StartsWith('-'))
                {
                    subcommand++;
                    if (GitOptionsWithValues.Contains(option) && subcommand < tokens.Count && tokens[subcommand] is not null)
                    {
                        subcommand++;
                    }
                }

                if (subcommand >= tokens.Count || tokens[subcommand] is not string gitCommand)
                {
                    continue;
                }

                if (DeniedGitCommands.Contains(gitCommand))
                {
                    return DenialReason;
                }

                if (gitCommand.Equals("restore", StringComparison.OrdinalIgnoreCase))
                {
                    for (int j = subcommand + 1; j < tokens.Count && tokens[j] is not null; j++)
                    {
                        if (string.Equals(tokens[j], "--staged", StringComparison.OrdinalIgnoreCase) || string.Equals(tokens[j], "-S", StringComparison.OrdinalIgnoreCase))
                        {
                            return DenialReason;
                        }
                    }
                }
            }

            return null;
        }

        private static List<string?> Tokenize(string command, int depth = 0)
        {
            List<string?> tokens = [];
            List<string> quotedContents = [];
            StringBuilder word = new();
            StringBuilder quoted = new();
            char quote = '\0';
            bool wordStarted = false;
            for (int i = 0; i < command.Length; i++)
            {
                char c = command[i];
                if (quote != '\0')
                {
                    if (c == quote)
                    {
                        if (OperatingSystem.IsWindows() && quote == '\u0027' && i + 1 < command.Length && command[i + 1] == '\u0027')
                        {
                            word.Append(c);
                            quoted.Append(c);
                            i++;
                        }
                        else
                        {
                            quote = '\0';
                            quotedContents.Add(quoted.ToString());
                            quoted.Clear();
                        }
                    }
                    else if (quote == '"' && IsEscape(c) && i + 1 < command.Length &&
                        (OperatingSystem.IsWindows() || command[i + 1] is '"' or '\\' or '$' or '`' or '\n'))
                    {
                        char escaped = command[++i];
                        if (escaped != '\n')
                        {
                            word.Append(escaped);
                            quoted.Append(escaped);
                        }
                    }
                    else
                    {
                        word.Append(c);
                        quoted.Append(c);
                    }
                }
                else if (c is '\u0027' or '"')
                {
                    quote = c;
                    wordStarted = true;
                }
                else if (IsEscape(c))
                {
                    if (++i == command.Length)
                    {
                        return ["gh"];
                    }
                    if (command[i] != '\n')
                    {
                        word.Append(command[i]);
                        wordStarted = true;
                    }
                }
                else if (char.IsWhiteSpace(c) || IsBoundary(c))
                {
                    if (wordStarted)
                    {
                        tokens.Add(word.ToString());
                        word.Clear();
                        wordStarted = false;
                    }
                    if (IsBoundary(c))
                    {
                        tokens.Add(null);
                    }
                }
                else
                {
                    word.Append(c);
                    wordStarted = true;
                }
            }

            if (quote != '\0')
            {
                return ["gh"];
            }
            if (wordStarted)
            {
                tokens.Add(word.ToString());
            }
            foreach (string content in quotedContents)
            {
                if (content.IndexOfAny([' ', '\t', '\r', '\n', ';', '&', '|', '(', ')', '{', '}', '\u0060']) < 0)
                {
                    continue;
                }
                tokens.Add(null);
                // Excessive nested quoting is conservatively denied instead of recursing without bound.
                tokens.AddRange(depth >= 16 ? ["gh"] : Tokenize(content, depth + 1));
            }
            return tokens;
        }

        private static bool IsBoundary(char c) => c is ';' or '&' or '|' or '(' or ')' or '{' or '}' or '\n' or '\r' || (!OperatingSystem.IsWindows() && c == '\u0060');

        private static bool IsEscape(char c) => OperatingSystem.IsWindows() ? c == '`' : c == '\\';
    }
}



