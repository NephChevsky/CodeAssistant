using CodeAssistant.Lib.Models;
using CodeAssistant.Lib.Validation;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public sealed class FeaturePlanValidatorTests
    {
        [Fact]
        public void Validate_ValidBaseline_ReturnsNoErrors()
        {
            Assert.Empty(FeaturePlanValidator.Validate(BuildPlan()));
        }

        [Fact]
        public void Validate_DependsOnEarlierPhaseTask_ReturnsNoErrors()
        {
            FeaturePlan plan = BuildPlan();
            plan.Phases[1].Tasks[0].DependsOn.Add("T1.1");

            Assert.Empty(FeaturePlanValidator.Validate(plan));
        }

        [Fact]
        public void Validate_ParallelWithinSamePhase_ReturnsNoErrors()
        {
            FeaturePlan plan = BuildPlan();
            plan.Phases[0].Tasks[1].ParallelWith.Add("T1.1");

            Assert.Empty(FeaturePlanValidator.Validate(plan));
        }

        [Fact]
        public void Validate_DependsOnLaterPhaseTask_ReturnsErrorNamingBothTasks()
        {
            FeaturePlan plan = BuildPlan();
            plan.Phases[0].Tasks[0].DependsOn.Add("T2.1");

            string error = Assert.Single(FeaturePlanValidator.Validate(plan));
            Assert.Contains("T1.1", error);
            Assert.Contains("T2.1", error);
            Assert.Contains("later phase", error);
        }

        [Fact]
        public void Validate_ParallelWithAcrossPhases_ReturnsErrorNamingBothTasks()
        {
            FeaturePlan plan = BuildPlan();
            plan.Phases[0].Tasks[0].ParallelWith.Add("T2.1");

            string error = Assert.Single(FeaturePlanValidator.Validate(plan));
            Assert.Contains("T1.1", error);
            Assert.Contains("T2.1", error);
        }

        private static FeaturePlan BuildPlan() => new()
        {
            Title = "Sample feature",
            Summary = "Does something useful.",
            Phases =
            [
                new PlanPhase { Name = "Phase 1", Tasks = [BuildTask("T1.1"), BuildTask("T1.2")] },
                new PlanPhase { Name = "Phase 2", Tasks = [BuildTask("T2.1")] },
            ],
            AcceptanceCriteria =
            [
                new AcceptanceCriterion
                {
                    Id = "AC-01",
                    Description = "Given X, when Y, then Z.",
                    Tests =
                    [
                        new AcceptanceTest
                        {
                            Id = "AT-01.1",
                            Kind = AcceptanceTestKind.Unit,
                            Description = "Unit test.",
                            HowToRun = "dotnet test",
                            ExpectedResult = "Passes.",
                        },
                    ],
                },
            ],
        };

        private static PlanTask BuildTask(string id) => new()
        {
            Id = id,
            Title = "Task " + id,
            Description = "Do " + id,
            AcceptanceCriterionIds = ["AC-01"],
        };
    }
}
