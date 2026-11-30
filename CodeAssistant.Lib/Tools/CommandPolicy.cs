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

            if (Regex.IsMatch(command, @"(?<![\w.\-])\.git(?![\w.\-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                return DenialReason;
            }

            List<string> tokens = Tokenize(command);
            for (int i = 0; i < tokens.Count; i++)
            {
                string executable = tokens[i].Replace('\\', '/').Split('/')[^1];
                if (executable.Equals("gh", StringComparison.OrdinalIgnoreCase) || executable.Equals("gh.exe", StringComparison.OrdinalIgnoreCase))
                {
                    return DenialReason;
                }

                if (!executable.Equals("git", StringComparison.OrdinalIgnoreCase) && !executable.Equals("git.exe", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int subcommand = i + 1;
                while (subcommand < tokens.Count && tokens[subcommand] != "|" && tokens[subcommand].StartsWith('-'))
                {
                    string option = tokens[subcommand++];
                    if (GitOptionsWithValues.Contains(option) && subcommand < tokens.Count && tokens[subcommand] != "|")
                    {
                        subcommand++;
                    }
                }

                if (subcommand >= tokens.Count || tokens[subcommand] == "|")
                {
                    continue;
                }

                if (DeniedGitCommands.Contains(tokens[subcommand]))
                {
                    return DenialReason;
                }

                if (tokens[subcommand].Equals("restore", StringComparison.OrdinalIgnoreCase))
                {
                    for (int j = subcommand + 1; j < tokens.Count && tokens[j] != "|"; j++)
                    {
                        if (tokens[j].Equals("--staged", StringComparison.OrdinalIgnoreCase) || tokens[j].Equals("-S", StringComparison.OrdinalIgnoreCase))
                        {
                            return DenialReason;
                        }
                    }
                }
            }

            return null;
        }

        private static List<string> Tokenize(string command, int depth = 0)
        {
            List<string> tokens = [];
            StringBuilder word = new();
            List<string> quotedContents = [];
            StringBuilder quoted = new();
            char quote = '\0';
            for (int i = 0; i < command.Length; i++)
            {
                char c = command[i];
                if (quote != '\0')
                {
                    if (c == quote)
                    {
                        quote = '\0';
                        quotedContents.Add(quoted.ToString());
                        quoted.Clear();
                    }
                    else if ((c == '`' || (c == '\\' && !OperatingSystem.IsWindows())) && i + 1 < command.Length)
                    {
                        char escaped = command[++i];
                        word.Append(escaped);
                        quoted.Append(escaped);
                    }
                    else
                    {
                        word.Append(c);
                        quoted.Append(c);
                    }
                }
                else if (c is '\'' or '"')
                {
                    quote = c;
                }
                else if (char.IsWhiteSpace(c) || c is ';' or '&' or '|' or '(' or ')')
                {
                    if (word.Length > 0)
                    {
                        tokens.Add(word.ToString());
                        word.Clear();
                    }
                    if (c is ';' or '&' or '|' or '(' or ')' or '\n' or '\r')
                    {
                        tokens.Add("|");
                    }
                }
                else
                {
                    word.Append(c);
                }
            }

            if (word.Length > 0)
            {
                tokens.Add(word.ToString());
            }
            foreach (string content in quotedContents)
            {
                if (content.IndexOfAny([' ', '\t', '\r', '\n', ';', '&', '|', '(', ')']) < 0)
                {
                    continue;
                }
                tokens.Add("|");
                // Excessive nested quoting is conservatively denied instead of recursing without bound.
                tokens.AddRange(depth >= 16 ? ["gh"] : Tokenize(content, depth + 1));
            }
            return tokens;
        }
    }
}


