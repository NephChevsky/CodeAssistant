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
        public async Task Timeout_KillsTheChildTreeWithinBoundedTime()
        {
            string ChildCommand(int seconds) => OperatingSystem.IsWindows()
                ? $"$p = Start-Process powershell.exe -NoNewWindow -PassThru -ArgumentList '-NoProfile','-NonInteractive','-Command','Start-Sleep {seconds}; Set-Content child-survived.txt bad'; Write-Output $p.Id; Wait-Process -Id $p.Id"
                : $"sh -c 'sleep {seconds}; printf survived > child-survived.txt' & echo $!; wait";
            string marker = Path.Combine(_root, "child-survived.txt");
            CommandResult control = await CommandRunner.RunAsync(ChildCommand(1), _root, TimeSpan.FromSeconds(15), 1024, CancellationToken.None);
            Assert.False(control.TimedOut);
            Assert.Equal(0, control.ExitCode);
            Assert.True(File.Exists(marker), $"Control child did not create its marker: {control.Output}");
            File.Delete(marker);
            string command = ChildCommand(5);
            Stopwatch elapsed = Stopwatch.StartNew();
            CommandResult result = await CommandRunner.RunAsync(command, _root, TimeSpan.FromSeconds(1), 1024, CancellationToken.None);
            elapsed.Stop();
            Assert.True(result.TimedOut);
            Assert.Null(result.ExitCode);
            Assert.InRange(elapsed.Elapsed, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(15));
            Assert.True(int.TryParse(result.Output.Trim(), out int childPid) && childPid > 0, $"Child PID not captured: {result.Output}");

            // Give an un-killed child enough time to create its marker before checking.
            await Task.Delay(TimeSpan.FromSeconds(6));
            Assert.False(File.Exists(marker));
        }

        [Fact]
        public async Task OutputBeyondCap_IsTruncatedWithOmissionMarker()
        {
            string command = OperatingSystem.IsWindows()
                ? "[Console]::Write(('A' * 200) + ('B' * 200))"
                : "printf '%0200d%0200d' 0 0 | tr 0 A";
            CommandResult result = await CommandRunner.RunAsync(command, _root, TimeSpan.FromSeconds(10), 80, CancellationToken.None);
            Assert.False(result.TimedOut);
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(80, result.Output.Length);
            System.Text.RegularExpressions.Match marker = System.Text.RegularExpressions.Regex.Match(result.Output, @"\.\.\. \((\d+) characters omitted\) \.\.\.");
            Assert.True(marker.Success, result.Output);
            Assert.Equal(400 - (80 - marker.Length), int.Parse(marker.Groups[1].Value));
            Assert.StartsWith("AAAA", result.Output);
            Assert.EndsWith(OperatingSystem.IsWindows() ? "BBBB" : "AAAA", result.Output);
        }
    }
}
