using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public class ModelSelectorTests
    {
        private readonly ImplementationOptions _options = new();

        [Theory]
        [InlineData(TaskComplexity.Low, "claude-sonnet-5.5", "medium")]
        [InlineData(TaskComplexity.Medium, "claude-sonnet-5.5", "medium")]
        [InlineData(TaskComplexity.High, "claude-opus-5.5", "high")]
        public void Select_MapsComplexity(TaskComplexity complexity, string model, string effort)
        {
            AgentModel selected = ModelSelector.Select(_options, [new PlanTask { Complexity = complexity }], null, null, null, out string? error);
            Assert.Null(error);
            Assert.Equal(model, selected.Model);
            Assert.Equal(effort, selected.ReasoningEffort);
        }

        [Fact]
        public void Select_UsesHighestComplexityAcrossTasks()
        {
            AgentModel selected = ModelSelector.Select(_options,
                [new PlanTask { Complexity = TaskComplexity.Low }, new PlanTask { Complexity = TaskComplexity.High }, new PlanTask { Complexity = TaskComplexity.Medium }],
                null, null, null, out string? error);
            Assert.Null(error);
            Assert.Equal("claude-opus-5.5", selected.Model);
            Assert.Equal("high", selected.ReasoningEffort);
        }

        [Fact]
        public void Select_AppliesComplexityOverrideInsteadOfTaskComplexity()
        {
            AgentModel selected = ModelSelector.Select(_options, [new PlanTask { Complexity = TaskComplexity.High }], TaskComplexity.Low, null, null, out string? error);
            Assert.Null(error);
            Assert.Equal("claude-sonnet-5.5", selected.Model);
            Assert.Equal("medium", selected.ReasoningEffort);
        }

        [Fact]
        public void Select_AppliesModelAndEffortOverrides()
        {
            AgentModel selected = ModelSelector.Select(_options, [new PlanTask { Complexity = TaskComplexity.Low }], null, "claude-opus-5.5", "high", out string? error);
            Assert.Null(error);
            Assert.Equal("claude-opus-5.5", selected.Model);
            Assert.Equal("high", selected.ReasoningEffort);
        }

        [Fact]
        public void Select_ReportsUnknownModel()
        {
            AgentModel selected = ModelSelector.Select(_options, [new PlanTask { Complexity = TaskComplexity.Low }], null, "unknown-model", null, out string? error);
            Assert.NotNull(error);
            Assert.Contains("unknown-model", error);
            Assert.Equal("claude-sonnet-5.5", selected.Model);
            Assert.Equal("medium", selected.ReasoningEffort);
        }
    }
}
