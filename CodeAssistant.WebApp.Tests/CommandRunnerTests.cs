using System.Diagnostics;
using CodeAssistant.Lib.Tools;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public sealed class CommandRunnerTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "CommandRunnerTests-" + Guid.NewGuid().ToString("N"));

        public CommandRunnerTests() => Directory.CreateDirectory(_root);
        public void Dispose() => Directory.Delete(_root, recursive: true);

        [Fact]
        public async Task Credentials_AreRemovedFromChildAndRedactedFromOutput()
        {
            const string name = "ConnectionStrings__Test";
            const string secret = "synthetic-secret-98234";
            string? previous = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, secret);
            try
            {
                string command = $"if ($env:ConnectionStrings__Test) {{ 'present' }} else {{ 'missing' }}; Write-Output '{secret}'";
                CommandResult result = await CommandRunner.RunAsync(command, _root, TimeSpan.FromSeconds(10), 1024, CancellationToken.None);
                Assert.Contains("missing", result.Output);
                Assert.DoesNotContain("present", result.Output);
                Assert.DoesNotContain(secret, result.Output);
                Assert.Contains("***", result.Output);
            }
            finally { Environment.SetEnvironmentVariable(name, previous); }
        }

        [Fact]
        public async Task AdditionalNamesAndBothConnectionPrefixes_AreRemovedAndRedacted()
        {
            string[] names = ["connectionstrings__caseTest", "ConnectionStrings:CaseTest", "CODEASSISTANT_TEST_SECRET"];
            string[] secrets = ["synthetic-case-71632", "synthetic-colon-71632", "synthetic-extra-71632"];
            string?[] previous = names.Select(Environment.GetEnvironmentVariable).ToArray();
            try
            {
                for (int i = 0; i < names.Length; i++) Environment.SetEnvironmentVariable(names[i], secrets[i]);
                string command = string.Join("; ", names.Select(name => $"if ([Environment]::GetEnvironmentVariable('{name}')) {{ 'present' }} else {{ 'missing' }}"));
                command += "; echo '" + string.Join(" ", secrets) + "'";
                CommandResult result = await CommandRunner.RunAsync(command, _root, TimeSpan.FromSeconds(10), 1024, CancellationToken.None, [names[2]]);
                Assert.Equal(0, result.ExitCode);
                Assert.Equal(3, result.Output.Split("missing").Length - 1);
                Assert.DoesNotContain("present", result.Output);
                foreach (string secret in secrets) Assert.DoesNotContain(secret, result.Output);
                Assert.Equal(3, result.Output.Split("***").Length - 1);
            }
            finally { for (int i = 0; i < names.Length; i++) Environment.SetEnvironmentVariable(names[i], previous[i]); }
        }

        [Fact]
        public async Task Redaction_HappensBeforeOutputTruncation()
        {
            const string name = "ConnectionStrings__TruncationTest";
            const string secret = "synthetic-truncation-secret";
            string? previous = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, secret);
            try
            {
                string command = $"[Console]::Write(('A' * 4090) + '{secret}' + ('B' * 100))";
                CommandResult result = await CommandRunner.RunAsync(command, _root, TimeSpan.FromSeconds(10), 80, CancellationToken.None);
                Assert.DoesNotContain(secret, result.Output);
                Assert.DoesNotContain("truncation", result.Output);
                Assert.Equal(80, result.Output.Length);
            }
            finally { Environment.SetEnvironmentVariable(name, previous); }
        }

        [Fact]
        public async Task SecretSplitAcrossOutputStreams_IsRedactedAfterMerge()
        {
            const string name = "ConnectionStrings__CrossStreamTest";
            const string otherName = "ConnectionStrings__CrossStreamReverseTest";
            const string secret = "synthetic-cross-stream-secret";
            const string reversed = "stream-secretsynthetic-cross-";
            string? previous = Environment.GetEnvironmentVariable(name);
            string? otherPrevious = Environment.GetEnvironmentVariable(otherName);
            Environment.SetEnvironmentVariable(name, secret);
            Environment.SetEnvironmentVariable(otherName, reversed);
            try
            {
                string command = "[Console]::Out.Write('synthetic-cross-'); [Console]::Out.Close(); Start-Sleep -Milliseconds 200; [Console]::Error.Write('stream-secret')";
                CommandResult result = await CommandRunner.RunAsync(command, _root, TimeSpan.FromSeconds(10), 1024, CancellationToken.None);
                Assert.DoesNotContain(secret, result.Output);
                Assert.DoesNotContain(reversed, result.Output);
                Assert.Contains("***", result.Output);
            }
            finally
            {
                Environment.SetEnvironmentVariable(name, previous);
                Environment.SetEnvironmentVariable(otherName, otherPrevious);
            }
        }

        [Fact]
        public async Task Timeout_KillsTheChildTreeWithinBoundedTime()
        {
            string ChildCommand(int milliseconds) =>
                $"$p = Start-Process pwsh -NoNewWindow -PassThru -ArgumentList '-NoProfile','-NonInteractive','-Command','Start-Sleep -Milliseconds {milliseconds}; Set-Content child-survived.txt bad'; Write-Output $p.Id; Wait-Process -Id $p.Id";
            string marker = Path.Combine(_root, "child-survived.txt");
            CommandResult control = await CommandRunner.RunAsync(ChildCommand(300), _root, TimeSpan.FromSeconds(15), 1024, CancellationToken.None);
            Assert.False(control.TimedOut);
            Assert.Equal(0, control.ExitCode);
            Assert.True(File.Exists(marker), $"Control child did not create its marker: {control.Output}");
            File.Delete(marker);
            string command = ChildCommand(3000);
            DateTime runStart = DateTime.Now;
            Stopwatch elapsed = Stopwatch.StartNew();
            CommandResult result = await CommandRunner.RunAsync(command, _root, TimeSpan.FromSeconds(1), 1024, CancellationToken.None);
            elapsed.Stop();
            Assert.True(result.TimedOut);
            Assert.Null(result.ExitCode);
            Assert.InRange(elapsed.Elapsed, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(15));
            Assert.True(int.TryParse(result.Output.Trim(), out int childPid) && childPid > 0, $"Child PID not captured: {result.Output}");

            Process? child = null;
            try
            {
                try { child = Process.GetProcessById(childPid); }
                catch (ArgumentException) { }
                // A start time after the run began means the PID was reused, so the original child is gone.
                if (child is not null && child.StartTime < runStart)
                {
                    using CancellationTokenSource wait = new(TimeSpan.FromSeconds(5));
                    try { await child.WaitForExitAsync(wait.Token); }
                    catch (OperationCanceledException) { Assert.Fail($"Child process {childPid} is still alive after the timeout."); }
                }
            }
            finally { child?.Dispose(); }

            Assert.False(File.Exists(marker));
        }

        [Fact]
        public async Task OutputBeyondCap_IsTruncatedWithOmissionMarker()
        {
            string command = "[Console]::Write(('A' * 200) + ('B' * 200))";
            CommandResult result = await CommandRunner.RunAsync(command, _root, TimeSpan.FromSeconds(10), 80, CancellationToken.None);
            Assert.False(result.TimedOut);
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(80, result.Output.Length);
            System.Text.RegularExpressions.Match marker = System.Text.RegularExpressions.Regex.Match(result.Output, @"\.\.\. \((\d+) characters omitted\) \.\.\.");
            Assert.True(marker.Success, result.Output);
            Assert.Equal(400 - (80 - marker.Length), int.Parse(marker.Groups[1].Value));
            Assert.StartsWith("AAAA", result.Output);
            Assert.EndsWith("BBBB", result.Output);
        }

        [Fact]
        public async Task UsesPowerShell7()
        {
            CommandResult result = await CommandRunner.RunAsync("$PSVersionTable.PSEdition; $PSVersionTable.PSVersion.Major", _root, TimeSpan.FromSeconds(10), 1024, CancellationToken.None);
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("Core", result.Output);
            string major = result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Last().Trim();
            Assert.True(int.Parse(major) >= 7, result.Output);
        }

        [Fact]
        public async Task MissingShell_ThrowsClearError()
        {
            var ex = await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() => CommandRunner.RunAsync(
                "Write-Output hi", _root, TimeSpan.FromSeconds(10), 1024, CancellationToken.None, shell: "pwsh-missing-" + Guid.NewGuid().ToString("N")));
            Assert.Contains("PowerShell 7 (pwsh)", ex.Message);
            Assert.Contains("PATH", ex.Message);
        }
    }
}
