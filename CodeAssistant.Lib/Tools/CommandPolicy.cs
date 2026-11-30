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
            "cherry-pick", "revert", "branch", "tag", "worktree", "stash", "clean", "update-ref", "symbolic-ref",
            "clone", "init", "submodule", "replace", "notes", "filter-branch", "filter-repo", "am", "send-email",
            "request-pull", "bundle", "ls-remote"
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
                    if (option.Equals("--config-env", StringComparison.OrdinalIgnoreCase) ||
                        option.StartsWith("--config-env=", StringComparison.OrdinalIgnoreCase))
                    {
                        return DenialReason;
                    }

                    // Git distinguishes -c (configuration) from -C (working directory).
                    if (option.Equals("-c", StringComparison.Ordinal))
                    {
                        if (subcommand + 1 < tokens.Count && IsHooksPathSetting(tokens[subcommand + 1]))
                        {
                            return DenialReason;
                        }
                    }
                    else if (option.StartsWith("-c", StringComparison.Ordinal) && IsHooksPathSetting(option[2..].TrimStart('=')))
                    {
                        return DenialReason;
                    }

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

                if (gitCommand.Equals("config", StringComparison.OrdinalIgnoreCase) && !IsReadOnlyConfig(tokens, subcommand + 1))
                {
                    return DenialReason;
                }

                if (gitCommand.Equals("archive", StringComparison.OrdinalIgnoreCase))
                {
                    for (int j = subcommand + 1; j < tokens.Count && tokens[j] is string argument; j++)
                    {
                        string optionName = argument.Split('=', 2)[0];
                        // Git accepts unambiguous long-option abbreviations.
                        if (optionName.Length > 2 && "--remote".StartsWith(optionName, StringComparison.OrdinalIgnoreCase))
                        {
                            return DenialReason;
                        }
                    }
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

        private static bool IsHooksPathSetting(string? setting) =>
            setting is not null && setting.Split('=', 2)[0].Trim().Equals("core.hooksPath", StringComparison.OrdinalIgnoreCase);

        private static bool IsReadOnlyConfig(List<string?> tokens, int start)
        {
            string? operation = null;
            int argumentCount = 0;
            bool showOrigin = false;
            for (int i = start; i < tokens.Count && tokens[i] is string argument; i++)
            {
                if (argument.Equals("--show-origin", StringComparison.OrdinalIgnoreCase) && !showOrigin)
                {
                    showOrigin = true;
                }
                else if (argument.Equals("--get", StringComparison.OrdinalIgnoreCase) ||
                    argument.Equals("--get-all", StringComparison.OrdinalIgnoreCase) ||
                    argument.Equals("--get-regexp", StringComparison.OrdinalIgnoreCase) ||
                    argument.Equals("--list", StringComparison.OrdinalIgnoreCase) || argument == "-l")
                {
                    if (operation is not null)
                    {
                        return false;
                    }
                    operation = argument;
                }
                else if (argument.StartsWith('-'))
                {
                    return false;
                }
                else
                {
                    argumentCount++;
                }
            }

            return operation switch
            {
                null => false,
                _ when operation.Equals("--list", StringComparison.OrdinalIgnoreCase) || operation == "-l" => argumentCount == 0,
                _ when operation.Equals("--get-regexp", StringComparison.OrdinalIgnoreCase) => argumentCount is 1 or 2,
                _ => argumentCount == 1
            };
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



