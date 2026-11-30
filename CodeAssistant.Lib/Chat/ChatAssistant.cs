using CodeAssistant.Lib.Planning;
using CodeAssistant.Lib.Prompts;
using CodeAssistant.Lib.Tools;
using Microsoft.Extensions.AI;

namespace CodeAssistant.Lib.Chat
{
    /// <summary>System messages and tools of the free chat modes, which can read the whole file system but not modify it.</summary>
    public static class ChatAssistant
    {
        public static string SystemMessage(PromptLibrary prompts, bool productionMode)
        {
            string fileAccess = prompts.Render(PromptNames.ChatFileAccess);
            return productionMode ? prompts.Render(PromptNames.ChatProduction) + "\n\n" + fileAccess : fileAccess;
        }

        /// <summary>Read-only tools over the whole file system.</summary>
        public static IReadOnlyList<AIFunction> CreateTools(Action<string, string>? onInvoked = null)
        {
            return ReadOnlyRepositoryTools.Create(new RepositorySandbox(null, []), new PlannerOptions(), onInvoked);
        }
    }
}
