using System.Text;

namespace CodeAssistant.Lib.Tools
{
    /// <summary>Pure text helpers for write_file and edit_file: encoding, line endings, matching and result snippets. No file IO.</summary>
    internal static class TextFileEdit
    {
        private const int ContextLines = 3;
        private const int MaxSnippetRegions = 5;
        private const int MaxListedMatches = 10;
        private const int MaxSnippetChars = 8000;

        private static readonly UTF8Encoding Utf8NoBom = new(false);
        private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

        /// <param name="NewLine">The main line ending: "\r\n" when CRLF pairs outnumber lone '\n', otherwise "\n".</param>
        /// <param name="HasLineBreaks">False when the text has no '\n' at all, so <paramref name="NewLine"/> is only a default.</param>
        internal sealed record FileText(string Text, bool HasBom, string NewLine, bool HasLineBreaks);

        /// <summary>Either <see cref="Error"/> (without the 'Error: ' prefix) or the edited content with its feedback.</summary>
        internal sealed record EditOutcome(string? Error, string NewContent, int Count, string Snippet, string? Warning)
        {
            public bool Succeeded => Error is null;

            public static EditOutcome Fail(string error) => new(error, string.Empty, 0, string.Empty, null);
        }

        public static FileText Decode(byte[] bytes)
        {
            bool hasBom = bytes.AsSpan().StartsWith(Utf8Bom);
            string text = hasBom ? Utf8NoBom.GetString(bytes, Utf8Bom.Length, bytes.Length - Utf8Bom.Length) : Utf8NoBom.GetString(bytes);
            int crlf = 0;
            int lf = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != '\n') continue;
                if (i > 0 && text[i - 1] == '\r') crlf++;
                else lf++;
            }
            return new FileText(text, hasBom, crlf > lf ? "\r\n" : "\n", crlf + lf > 0);
        }

        public static byte[] Encode(string text, bool bom)
        {
            byte[] body = Utf8NoBom.GetBytes(text);
            if (!bom) return body;
            byte[] result = new byte[Utf8Bom.Length + body.Length];
            Utf8Bom.CopyTo(result, 0);
            body.CopyTo(result, Utf8Bom.Length);
            return result;
        }

        public static string NormalizeNewLines(string s) => s.Replace("\r\n", "\n", StringComparison.Ordinal);

        public static string ToNewLine(string s, string newLine)
        {
            string normalized = NormalizeNewLines(s);
            return newLine == "\n" ? normalized : normalized.Replace("\n", newLine, StringComparison.Ordinal);
        }

        public static EditOutcome Apply(string content, string oldText, string newText, bool replaceAll, string newLine, string relative)
        {
            string oldNormalized = NormalizeNewLines(oldText);
            string newNormalized = NormalizeNewLines(newText);
            if (oldNormalized.Length == 0) return EditOutcome.Fail("oldText must not be empty.");
            if (oldNormalized == newNormalized) return EditOutcome.Fail("oldText and newText are identical; nothing to change.");

            (string normalized, int[] map) = BuildNormalizedView(content);

            List<int> matches = [];
            int index = 0;
            while ((index = normalized.IndexOf(oldNormalized, index, StringComparison.Ordinal)) >= 0)
            {
                matches.Add(index);
                index += oldNormalized.Length;
            }

            if (matches.Count == 0) return EditOutcome.Fail(NotFoundMessage(normalized, oldNormalized, relative));

            int[] matchLines = LineNumbers(normalized, matches);
            if (matches.Count > 1 && !replaceAll)
            {
                string lines = string.Join(", ", matchLines.Take(MaxListedMatches));
                string shown = matches.Count > MaxListedMatches ? $" (first {MaxListedMatches} shown)" : string.Empty;
                return EditOutcome.Fail($"oldText has {matches.Count} matches in '{relative}' starting at lines {lines}{shown}. Include more surrounding lines to make it unique, or set replaceAll to true.");
            }

            string? warning = null;
            if (newText.Length > 0 && (newText[0] == ' ' || newText[0] == '\t'))
            {
                for (int i = 0; i < matches.Count; i++)
                {
                    if (StartsMidLine(normalized, matches[i]))
                    {
                        warning = $"Warning: oldText starts mid-line at line {matchLines[i]} but newText starts with indentation; check the indentation of the result below.";
                        break;
                    }
                }
            }

            string replacement = ToNewLine(newText, newLine);
            var ranges = new (int Start, int End)[matches.Count];
            for (int i = 0; i < matches.Count; i++)
            {
                int s = matches[i];
                int e = s + oldNormalized.Length;
                int start = map[s];
                int end = map[e - 1] + 1;
                // A match starting with a '\n' that was part of a CRLF pair replaces the whole pair.
                if (start > 0 && content[start - 1] == '\r' && normalized[s] == '\n') start--;
                ranges[i] = (start, end);
            }

            StringBuilder result = new(content.Length);
            var replacedRegions = new (int Start, int End)[ranges.Length];
            int previous = 0;
            for (int i = 0; i < ranges.Length; i++)
            {
                result.Append(content, previous, ranges[i].Start - previous);
                int newStart = result.Length;
                result.Append(replacement);
                replacedRegions[i] = (newStart, result.Length);
                previous = ranges[i].End;
            }
            result.Append(content, previous, content.Length - previous);
            string newContent = result.ToString();

            return new EditOutcome(null, newContent, matches.Count, BuildSnippet(newContent, replacedRegions), warning);
        }

        private static (string Normalized, int[] Map) BuildNormalizedView(string content)
        {
            StringBuilder normalized = new(content.Length);
            List<int> map = new(content.Length + 1);
            for (int i = 0; i < content.Length; i++)
            {
                if (content[i] == '\r' && i + 1 < content.Length && content[i + 1] == '\n') continue;
                normalized.Append(content[i]);
                map.Add(i);
            }
            map.Add(content.Length);
            return (normalized.ToString(), map.ToArray());
        }

        /// <summary>1-based line numbers of ascending indices: the count of '\n' before each index, plus 1.</summary>
        private static int[] LineNumbers(string text, IReadOnlyList<int> ascendingIndices)
        {
            int[] lines = new int[ascendingIndices.Count];
            int line = 1;
            int position = 0;
            for (int i = 0; i < ascendingIndices.Count; i++)
            {
                for (; position < ascendingIndices[i]; position++)
                {
                    if (text[position] == '\n') line++;
                }
                lines[i] = line;
            }
            return lines;
        }

        private static bool StartsMidLine(string normalized, int index)
        {
            for (int i = index - 1; i >= 0 && normalized[i] != '\n'; i--)
            {
                if (!char.IsWhiteSpace(normalized[i])) return true;
            }
            return false;
        }

        private static string NotFoundMessage(string normalized, string oldNormalized, string relative)
        {
            string[] oldLines = oldNormalized.Split('\n');
            int first = 0;
            int last = oldLines.Length - 1;
            while (first <= last && oldLines[first].Trim().Length == 0) first++;
            while (last >= first && oldLines[last].Trim().Length == 0) last--;
            if (first <= last)
            {
                string[] wanted = oldLines[first..(last + 1)].Select(line => line.Trim()).ToArray();
                string[] contentLines = normalized.Split('\n');
                for (int i = 0; i + wanted.Length <= contentLines.Length; i++)
                {
                    bool matched = true;
                    for (int j = 0; j < wanted.Length && matched; j++)
                    {
                        matched = contentLines[i + j].Trim() == wanted[j];
                    }
                    if (matched)
                    {
                        return $"oldText was not found in '{relative}'. Text at line {i + 1} matches when leading/trailing whitespace is ignored; copy the exact indentation from read_file.";
                    }
                }
            }
            return $"oldText was not found in '{relative}'. Line endings are ignored when matching, so the text really differs; re-read the file with read_file and copy the exact text.";
        }

        private static string BuildSnippet(string newContent, IReadOnlyList<(int Start, int End)> replacedRegions)
        {
            string normalized = NormalizeNewLines(newContent);
            List<string> lines = [.. normalized.Split('\n')];
            if (normalized.EndsWith('\n')) lines.RemoveAt(lines.Count - 1);
            if (lines.Count == 0) return string.Empty;

            // '\n' counts are the same in the original and normalized text, so line numbers come from the original indices.
            List<int> boundaries = new(replacedRegions.Count * 2);
            foreach ((int start, int end) in replacedRegions)
            {
                boundaries.Add(start);
                boundaries.Add(end > start ? end - 1 : start);
            }
            int[] boundaryLines = LineNumbers(newContent, boundaries);

            List<(int From, int To)> regions = [];
            for (int i = 0; i < replacedRegions.Count; i++)
            {
                int from = Math.Max(1, boundaryLines[2 * i] - ContextLines);
                int to = Math.Min(lines.Count, boundaryLines[2 * i + 1] + ContextLines);
                if (from > to) continue;
                if (regions.Count > 0 && from <= regions[^1].To + 1)
                {
                    regions[^1] = (regions[^1].From, Math.Max(regions[^1].To, to));
                }
                else
                {
                    regions.Add((from, to));
                }
            }

            StringBuilder snippet = new();
            int shown = Math.Min(regions.Count, MaxSnippetRegions);
            for (int r = 0; r < shown; r++)
            {
                if (r > 0) snippet.AppendLine("...");
                for (int line = regions[r].From; line <= regions[r].To; line++)
                {
                    string text = $"{line}: {lines[line - 1]}";
                    if (snippet.Length + text.Length > MaxSnippetChars)
                    {
                        snippet.AppendLine("... (truncated)");
                        return snippet.ToString();
                    }
                    snippet.AppendLine(text);
                }
            }

            if (regions.Count > shown) snippet.AppendLine($"... ({regions.Count - shown} more replaced region(s) not shown)");
            return snippet.ToString();
        }
    }
}
