using CodeAssistant.Lib.Tools;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public class CommandPolicyTests
    {
        [Theory]
        [InlineData("git push")]
        [InlineData("git -C x commit -m a")]
        [InlineData("dotnet test && git push")]
        [InlineData("git checkout main")]
        [InlineData("gh pr create")]
        [InlineData("\"git\" push")]
        [InlineData("git.exe push")]
        [InlineData("GIT PUSH")]
        [InlineData("& { git push }")]
        [InlineData("$(git commit -m x)")]
        [InlineData("cmd /c git push")]
        [InlineData("git -c k=v commit")]
        [InlineData("git restore --staged x")]
        [InlineData("git restore -S x")]
        [InlineData("cat .git/config")]
        public void DeniedCommands_ReturnReason(string command)
        {
            Assert.False(string.IsNullOrWhiteSpace(CommandPolicy.GetDenialReason(command)));
        }

        [Theory]
        [InlineData("git status")]
        [InlineData("git diff HEAD")]
        [InlineData("dotnet build")]
        [InlineData("npm run build")]
        [InlineData("git restore x")]
        [InlineData("git log")]
        [InlineData("git show")]
        [InlineData("git blame")]
        [InlineData("git ls-files")]
        [InlineData("git grep")]
        public void AllowedCommands_HaveNoDenialReason(string command)
        {
            Assert.Null(CommandPolicy.GetDenialReason(command));
        }

        [Fact]
        public void ShellSpecificEscapingAndSubstitution_AreDenied()
        {
            string command = OperatingSystem.IsWindows() ? "g`it push" : "echo `git push`";
            Assert.False(string.IsNullOrWhiteSpace(CommandPolicy.GetDenialReason(command)));
        }
    }
}
