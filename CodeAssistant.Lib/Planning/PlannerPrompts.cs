using CodeAssistant.Lib.Models;
using CodeAssistant.Lib.Prompts;
using CodeAssistant.Lib.Tools;

namespace CodeAssistant.Lib.Planning
{
    /// <summary>Renders planner prompts from the overridable prompt library.</summary>
    internal sealed class PlannerPrompts
    {
        private readonly PromptLibrary _promptLibrary;

        public PlannerPrompts(PromptLibrary promptLibrary)
        {
            _promptLibrary = promptLibrary;
        }

        public string SystemMessage()
        {
            return _promptLibrary.Render(PromptNames.PlannerSystem);
        }

        public string Discovery(string featureDescription)
        {
            return _promptLibrary.Render(PromptNames.PlannerDiscovery, new Dictionary<string, string>
            {
                ["featureDescription"] = featureDescription
            });
        }

        public string Alignment()
        {
            return _promptLibrary.Render(PromptNames.PlannerAlignment);
        }

        /// <summary>Renders the reminder with the phase's completion tool.</summary>
        public string CompletionReminder(PlanningPhase phase)
        {
            return _promptLibrary.Render(PromptNames.PlannerCompletionReminder, new Dictionary<string, string>
            {
                ["phase"] = phase.ToString(),
                ["completionTool"] = PlannerInteractionTools.CompletionToolName(phase)
            });
        }

        /// <summary>Renders phase feedback with the phase's completion tool.</summary>
        public string PhaseFeedback(PlanningPhase phase, string feedback)
        {
            return _promptLibrary.Render(PromptNames.PlannerPhaseFeedback, new Dictionary<string, string>
            {
                ["phase"] = phase.ToString(),
                ["feedback"] = feedback,
                ["completionTool"] = PlannerInteractionTools.CompletionToolName(phase)
            });
        }

        public string Design()
        {
            return _promptLibrary.Render(PromptNames.PlannerDesign);
        }

        public string SubmitReminder()
        {
            return _promptLibrary.Render(PromptNames.PlannerSubmitReminder);
        }

        public string Revision(string feedback)
        {
            return _promptLibrary.Render(PromptNames.PlannerRevision, new Dictionary<string, string>
            {
                ["feedback"] = feedback
            });
        }
    }
}
