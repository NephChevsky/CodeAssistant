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
        [InlineData("git update-ref refs/heads/x HEAD")]
        [InlineData("git symbolic-ref HEAD refs/heads/x")]
        [InlineData("git config core.hooksPath hooks")]
        [InlineData("git -c core.hooksPath=h status")]
        [InlineData("git -ccore.hooksPath=h status")]
        [InlineData("git -C folder -c core.hooksPath=h status")]
        [InlineData("git -c user.name=Example -c core.hooksPath=h status")]
        [InlineData("git -c CORE.HOOKSPATH=h status")]
        [InlineData("git --config-env=core.hooksPath=HOOKS status")]
        [InlineData("git --config-env user.name=NAME status")]
        [InlineData("git clone https://example/x")]
        [InlineData("git init")]
        [InlineData("git submodule update")]
        [InlineData("git replace HEAD HEAD~1")]
        [InlineData("git notes add -m x")]
        [InlineData("git filter-branch")]
        [InlineData("git filter-repo")]
        [InlineData("git am patch")]
        [InlineData("git send-email patch")]
        [InlineData("git request-pull HEAD origin")]
        [InlineData("git bundle create x HEAD")]
        [InlineData("git archive --remote=origin HEAD")]
        [InlineData("git archive --remote origin HEAD")]
        [InlineData("git archive --rem=origin HEAD")]
        [InlineData("git ls-remote origin")]
        [InlineData("git config --add user.name x")]
        [InlineData("git config --unset user.name")]
        [InlineData("git config --list --add user.name x")]
        [InlineData("git config --get user.name --replace-all user.name x")]
        [InlineData("git config --get user.name x")]
        [InlineData("git config --show-origin")]
        [InlineData("dotnet build; git update-ref refs/heads/x HEAD")]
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
        [InlineData("git config --get user.name")]
        [InlineData("git config --get-all user.name")]
        [InlineData("git config --get-regexp user.name")]
        [InlineData("git config --get-regexp user.name value")]
        [InlineData("git config --list")]
        [InlineData("git config -l")]
        [InlineData("git config --show-origin --get user.name")]
        [InlineData("git config --show-origin --get-all user.name")]
        [InlineData("git config --list --show-origin")]
        [InlineData("git -c user.name=Example status")]
        [InlineData("git -C folder status")]
        [InlineData("git archive HEAD")]
        [InlineData("git gc --prune=now")]
        public void AllowedCommands_HaveNoDenialReason(string command)
        {
            Assert.Null(CommandPolicy.GetDenialReason(command));
        }

        [Theory]
        [InlineData("g`it push")]
        [InlineData("echo \"$(git push)\"")]
        public void ShellSpecificEscapingAndSubstitution_AreDenied(string command)
        {
            Assert.False(string.IsNullOrWhiteSpace(CommandPolicy.GetDenialReason(command)));
        }

        [Theory]
        [InlineData("git \u2018push\u2019")]
        [InlineData("git \u201Cpush\u201D")]
        public void TypographicQuotes_AreDenied(string command)
        {
            Assert.False(string.IsNullOrWhiteSpace(CommandPolicy.GetDenialReason(command)));
        }
    }
}
