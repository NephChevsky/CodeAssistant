using CodeAssistant.Lib.Models;

namespace CodeAssistant.Lib.Implementation
{
    public static class ModelSelector
    {
        public static AgentModel Select(
            ImplementationOptions options,
            IEnumerable<PlanTask> tasks,
            TaskComplexity? complexityOverride,
            string? modelOverride,
            string? effortOverride,
            out string? error)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(tasks);

            error = null;
            int complexityValue = complexityOverride.HasValue
                ? (int)complexityOverride.Value
                : tasks.Select(task => (int)task.Complexity)
                    .DefaultIfEmpty((int)TaskComplexity.Medium)
                    .Max();
            TaskComplexity complexity = (TaskComplexity)complexityValue;

            if (options.ComplexityModels is null || !options.ComplexityModels.TryGetValue(complexity, out AgentModel? configuredModel) || configuredModel is null)
            {
                error = $"No model configuration is defined for task complexity '{complexity}'.";
                return new AgentModel
                {
                    Model = options.OrchestratorModel,
                    ReasoningEffort = options.OrchestratorReasoningEffort,
                };
            }

            string model = configuredModel.Model;
            string reasoningEffort = configuredModel.ReasoningEffort;
            List<string> errors = [];

            if (modelOverride is not null)
            {
                string? allowedModel = options.AllowedModels.FirstOrDefault(allowed =>
                    string.Equals(allowed, modelOverride, StringComparison.OrdinalIgnoreCase));
                if (allowedModel is not null)
                {
                    model = allowedModel;
                }
                else
                {
                    errors.Add($"Model '{modelOverride}' is not allowed. Allowed models: {string.Join(", ", options.AllowedModels)}.");
                }
            }

            if (effortOverride is not null)
            {
                string? allowedEffort = options.AllowedReasoningEfforts.FirstOrDefault(allowed =>
                    string.Equals(allowed, effortOverride, StringComparison.OrdinalIgnoreCase));
                if (allowedEffort is not null)
                {
                    reasoningEffort = allowedEffort;
                }
                else
                {
                    errors.Add($"Reasoning effort '{effortOverride}' is not allowed. Allowed reasoning efforts: {string.Join(", ", options.AllowedReasoningEfforts)}.");
                }
            }

            if (errors.Count > 0)
            {
                error = string.Join(" ", errors);
            }

            return new AgentModel
            {
                Model = model,
                ReasoningEffort = reasoningEffort,
            };
        }
    }
}
