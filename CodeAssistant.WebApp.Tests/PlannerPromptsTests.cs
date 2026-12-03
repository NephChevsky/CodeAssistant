using CodeAssistant.Lib.Chat;
using CodeAssistant.Lib.Models;
using CodeAssistant.Lib.Planning;
using CodeAssistant.Lib.Prompts;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public sealed class PlannerPromptsTests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "PlannerPromptsTests-" + Guid.NewGuid().ToString("N"));

        public PlannerPromptsTests()
        {
            Directory.CreateDirectory(_directory);
        }

        public void Dispose()
        {
            Directory.Delete(_directory, recursive: true);
        }

        [Fact]
        public void Render_EmbeddedPlannerTemplates_ResolvesPlaceholdersAndFeedback()
        {
            Assert.Empty(Directory.GetFiles(_directory));
            PlannerPrompts prompts = new(new PromptLibrary(_directory));
            const string featureDescription = "Feature description for embedded prompt test.";
            const string feedback = "Please clarify the user decision.";
            const string revisionFeedback = "Please revise the plan scope.";

            string systemMessage = prompts.SystemMessage();
            string discovery = prompts.Discovery(featureDescription);
            string alignment = prompts.Alignment();
            string completionReminder = prompts.CompletionReminder(PlanningPhase.Alignment);
            string phaseFeedback = prompts.PhaseFeedback(PlanningPhase.Alignment, feedback);
            string design = prompts.Design();
            string submitReminder = prompts.SubmitReminder();
            string revision = prompts.Revision(revisionFeedback);

            string[] renderedPrompts = [systemMessage, discovery, alignment, completionReminder, phaseFeedback, design, submitReminder, revision];
            foreach (string renderedPrompt in renderedPrompts)
            {
                Assert.DoesNotContain("{{", renderedPrompt);
            }

            string[] systemToolNames = ["list_dir", "file_search", "grep_search", "read_file", "ask_user", "complete_discovery", "complete_alignment", "submit_plan"];
            foreach (string toolName in systemToolNames)
            {
                Assert.Contains(toolName, systemMessage);
            }

            Assert.Contains(featureDescription, discovery);
            Assert.Contains("complete_discovery", discovery);
            Assert.Contains("ask_user", alignment);
            Assert.Contains("complete_alignment", alignment);
 Assert.Contains("plain", systemMessage, StringComparison.OrdinalIgnoreCase);
 Assert.Contains("plain", alignment, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(nameof(PlanningPhase.Alignment), completionReminder);
            Assert.Contains("complete_alignment", completionReminder);
            Assert.Contains(nameof(PlanningPhase.Alignment), phaseFeedback);
            Assert.Contains(feedback, phaseFeedback);
            Assert.Contains("complete_alignment", phaseFeedback);
            Assert.Contains("submit_plan", design);
            Assert.Contains("submit_plan", submitReminder);
            Assert.Contains(revisionFeedback, revision);
            Assert.Contains("submit_plan", revision);
        }

        [Fact]
        public void ChatAssistant_SystemMessage_RendersBothModesFromEmbeddedTemplates()
        {
            Assert.Empty(Directory.GetFiles(_directory));
            PromptLibrary prompts = new(_directory);
            string fileAccess = prompts.Render(PromptNames.ChatFileAccess);
            string production = prompts.Render(PromptNames.ChatProduction);

            string standardMessage = ChatAssistant.SystemMessage(prompts, productionMode: false);
            string productionMessage = ChatAssistant.SystemMessage(prompts, productionMode: true);

            Assert.Equal(fileAccess, standardMessage);
            Assert.Equal(production + "\n\n" + fileAccess, productionMessage);
            Assert.Contains("You can read any file on this machine", standardMessage);
            Assert.StartsWith("You are running in a production environment.", productionMessage);
            Assert.DoesNotContain("{{", standardMessage);
            Assert.DoesNotContain("{{", productionMessage);
        }
    }
}
