using CodeAssistant.Lib.Prompts;

namespace CodeAssistant.Lib.Implementation
{
    /// <summary>Renders overridable implementation templates.</summary>
    internal sealed class ImplementationPrompts
    {
        private readonly PromptLibrary _library;
        public ImplementationPrompts(PromptLibrary library) => _library = library;
        public string OrchestratorSystem() => _library.Render(PromptNames.ImplementationOrchestratorSystem);
        public string OrchestratorStart(string planTitle, string repositoryName, string worktreePath, string planJson, string resumeNote) =>
            _library.Render(PromptNames.ImplementationOrchestratorStart, new Dictionary<string, string>
            {
                ["planTitle"] = planTitle, ["repositoryName"] = repositoryName, ["worktreePath"] = worktreePath,
                ["planJson"] = planJson, ["resumeNote"] = resumeNote,
            });
        public string OrchestratorReminder() => _library.Render(PromptNames.ImplementationOrchestratorReminder);
        public string OrchestratorFinalFeedback(string feedback) => _library.Render(PromptNames.ImplementationOrchestratorFinalFeedback, new Dictionary<string, string> { ["feedback"] = feedback });
        public string ImplementerSystem() => _library.Render(PromptNames.ImplementationImplementerSystem);
        public string ImplementerTask(string taskDetails, string acceptanceCriteria, string planContext, string previousReview, string instructions) =>
            _library.Render(PromptNames.ImplementationImplementerTask, new Dictionary<string, string>
            {
                ["taskDetails"] = taskDetails, ["acceptanceCriteria"] = acceptanceCriteria, ["planContext"] = planContext,
                ["previousReview"] = previousReview, ["instructions"] = instructions,
            });
        public string ImplementerReminder() => _library.Render(PromptNames.ImplementationImplementerReminder);
        public string ReviewerSystem() => _library.Render(PromptNames.ImplementationReviewerSystem);
        public string ReviewerTask(string taskDetails, string acceptanceCriteria, string implementerReport, string diff) =>
            _library.Render(PromptNames.ImplementationReviewerTask, new Dictionary<string, string>
            {
                ["taskDetails"] = taskDetails, ["acceptanceCriteria"] = acceptanceCriteria,
                ["implementerReport"] = implementerReport, ["diff"] = diff,
            });
        public string ReviewerReminder() => _library.Render(PromptNames.ImplementationReviewerReminder);
        public string ReporterSystem() => _library.Render(PromptNames.ImplementationReporterSystem);
        public string ReporterTask(string planTitle, string repositoryName, string planJson, string runSummary, string diffStat, string roots, string sessions) =>
            _library.Render(PromptNames.ImplementationReporterTask, new Dictionary<string, string>
            {
                ["planTitle"] = planTitle, ["repositoryName"] = repositoryName, ["planJson"] = planJson,
                ["runSummary"] = runSummary, ["diffStat"] = diffStat, ["roots"] = roots, ["sessions"] = sessions,
            });
        public string ReporterReminder() => _library.Render(PromptNames.ImplementationReporterReminder);
    }
}
