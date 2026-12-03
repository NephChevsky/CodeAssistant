using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace CodeAssistant.Lib.Tools
{
    internal sealed record CommandResult(int? ExitCode, bool TimedOut, string Output, TimeSpan Duration);

    internal static class CommandRunner
    {
        internal const string DefaultShell = "pwsh";
        internal const string MissingShellMessage = "PowerShell 7 (pwsh) is required to run commands but could not be started. Install PowerShell 7 and make sure 'pwsh' is on PATH.";

        public static async Task<CommandResult> RunAsync(string command, string workingDirectory, TimeSpan timeout, int maxOutputChars, CancellationToken cancellationToken, IEnumerable<string>? additionalSensitiveNames = null, string shell = DefaultShell)
        {
            ArgumentNullException.ThrowIfNull(command);
            ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
            ArgumentOutOfRangeException.ThrowIfNegative(maxOutputChars);
            if (timeout != Timeout.InfiniteTimeSpan && timeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(timeout));
            }
            cancellationToken.ThrowIfCancellationRequested();

            ProcessStartInfo startInfo = new()
            {
                FileName = shell,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            string[] sensitiveValues = RemoveSensitiveEnvironment(startInfo, additionalSensitiveNames);
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add(command);

            using CancellationTokenSource timeoutSource = new();
            timeoutSource.CancelAfter(timeout);
            using CancellationTokenSource linkedSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
            Stopwatch stopwatch = Stopwatch.StartNew();
            using Process process = new() { StartInfo = startInfo };
            try
            {
                process.Start();
            }
            catch (Win32Exception ex)
            {
                throw new Win32Exception(ex.NativeErrorCode, MissingShellMessage + " (" + ex.Message + ")");
            }
            process.StandardInput.Close();

            OutputBuffer output = new(maxOutputChars);
            Task stdout = CaptureAsync(process.StandardOutput, output, sensitiveValues, linkedSource.Token);
            Task stderr = CaptureAsync(process.StandardError, output, sensitiveValues, linkedSource.Token);
            Task exited = process.WaitForExitAsync();
            bool timedOut = false;
            try
            {
                await Task.WhenAll(exited, stdout, stderr).WaitAsync(linkedSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linkedSource.IsCancellationRequested)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    // The process may exit between cancellation and the kill attempt.
                }
                await exited.ConfigureAwait(false);
                try
                {
                    await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (linkedSource.IsCancellationRequested)
                {
                }
                cancellationToken.ThrowIfCancellationRequested();
                timedOut = true;
            }

            stopwatch.Stop();
            return new CommandResult(timedOut ? null : process.ExitCode, timedOut, Redact(output.GetOutput(), sensitiveValues), stopwatch.Elapsed);
        }

        internal static string[] SensitiveEnvironmentValues(IEnumerable<string>? additionalSensitiveNames = null)
        {
            var names = new HashSet<string>(additionalSensitiveNames ?? [], StringComparer.OrdinalIgnoreCase);
            return Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .Where(entry => IsSensitiveName((string)entry.Key, names))
                .Select(entry => (string?)entry.Value)
                .Where(value => value is { Length: >= 6 })
                .Cast<string>().Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray();
        }

        internal static string Redact(string text, IEnumerable<string> values)
        {
            foreach (string value in values) text = text.Replace(value, "***", StringComparison.Ordinal);
            return text;
        }

        private static bool IsSensitiveName(string name, HashSet<string> additionalNames) =>
            name.StartsWith("ConnectionStrings__", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("ConnectionStrings:", StringComparison.OrdinalIgnoreCase)
            || additionalNames.Contains(name);

        private static string[] RemoveSensitiveEnvironment(ProcessStartInfo startInfo, IEnumerable<string>? additionalSensitiveNames)
        {
            var names = new HashSet<string>(additionalSensitiveNames ?? [], StringComparer.OrdinalIgnoreCase);
            var values = new List<string>();
            foreach (string name in startInfo.Environment.Keys.Where(name => IsSensitiveName(name, names)).ToArray())
            {
                string? value = startInfo.Environment[name];
                if (value is { Length: >= 6 }) values.Add(value);
                startInfo.Environment.Remove(name);
            }
            return values.Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray();
        }

        private static async Task CaptureAsync(StreamReader reader, OutputBuffer output, string[] secrets, CancellationToken cancellationToken)
        {
            char[] chars = new char[4096];
            string pending = string.Empty;
            int overlap = secrets.Length == 0 ? 0 : secrets[0].Length - 1;
            try
            {
                int count;
                while ((count = await reader.ReadAsync(chars.AsMemory(), cancellationToken).ConfigureAwait(false)) != 0)
                {
                    pending += new string(chars, 0, count);
                    int safeLength = Math.Max(0, pending.Length - overlap);
                    while (safeLength > 0)
                    {
                        int first = safeLength;
                        string? match = null;
                        foreach (string secret in secrets)
                        {
                            int index = pending.IndexOf(secret, StringComparison.Ordinal);
                            if (index >= 0 && (index < first || (index == first && match is null)))
                            {
                                first = index;
                                match = secret;
                            }
                        }
                        if (match is null)
                        {
                            output.Append(pending.AsSpan(0, safeLength));
                            pending = pending[safeLength..];
                            break;
                        }
                        output.Append(pending.AsSpan(0, first));
                        output.Append("***".AsSpan());
                        pending = pending[(first + match.Length)..];
                        safeLength = Math.Max(0, pending.Length - overlap);
                    }
                }
            }
            finally { output.Append(Redact(pending, secrets).AsSpan()); }
        }

        private sealed class OutputBuffer(int limit)
        {
            private readonly object _lock = new();
            private readonly int _headLimit = limit / 2 + limit % 2;
            private readonly int _tailLimit = limit / 2;
            private readonly StringBuilder _head = new();
            private readonly Queue<string> _tail = new();
            private int _tailLength;
            private long _totalLength;

            public void Append(ReadOnlySpan<char> chars)
            {
                lock (_lock)
                {
                    _totalLength += chars.Length;
                    int headCount = Math.Min(chars.Length, _headLimit - _head.Length);
                    _head.Append(chars[..headCount]);
                    chars = chars[headCount..];
                    if (_tailLimit == 0 || chars.IsEmpty)
                    {
                        return;
                    }
                    if (chars.Length >= _tailLimit)
                    {
                        _tail.Clear();
                        _tail.Enqueue(chars[^_tailLimit..].ToString());
                        _tailLength = _tailLimit;
                        return;
                    }
                    _tail.Enqueue(chars.ToString());
                    _tailLength += chars.Length;
                    while (_tailLength > _tailLimit)
                    {
                        string oldest = _tail.Dequeue();
                        int excess = _tailLength - _tailLimit;
                        if (oldest.Length <= excess)
                        {
                            _tailLength -= oldest.Length;
                        }
                        else
                        {
                            // Preserve order when trimming only part of the oldest chunk.
                            string[] remaining = _tail.ToArray();
                            _tail.Clear();
                            _tail.Enqueue(oldest[excess..]);
                            foreach (string chunk in remaining) _tail.Enqueue(chunk);
                            _tailLength -= excess;
                        }
                    }
                }
            }

            public string GetOutput()
            {
                lock (_lock)
                {
                    string tail = string.Concat(_tail);
                    if (_totalLength <= limit)
                    {
                        return _head.ToString() + tail;
                    }

                    int retained = limit;
                    string marker;
                    do
                    {
                        marker = $"... ({_totalLength - retained} characters omitted) ...";
                        int next = Math.Max(0, limit - marker.Length);
                        if (next == retained) break;
                        retained = next;
                    } while (true);

                    if (marker.Length > limit)
                    {
                        return marker[..limit];
                    }
                    int headCount = retained / 2 + retained % 2;
                    int tailCount = retained / 2;
                    return _head.ToString(0, headCount) + marker + tail[^tailCount..];
                }
            }
        }
    }
}
