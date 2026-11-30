using CodeAssistant.Lib.Models;
using CodeAssistant.Lib.Rendering;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public class FeaturePlanMarkdownRendererTests
    {
        [Fact]
        public void Render_OmitsPhasesAndTasks()
        {
            FeaturePlan plan = new()
            {
                Title = "Example",
                Summary = "Short summary.",
                Phases = [new PlanPhase { Name = "Build it", Goal = "Reach the goal", Tasks = [new PlanTask { Id = "T1.1", Title = "Do the thing" }] }],
                AcceptanceCriteria =
                [
                    new AcceptanceCriterion
                    {
                        Id = "AC-01",
                        Description = "It works.",
                        Tests = [new AcceptanceTest { Id = "AT-01.1", Kind = AcceptanceTestKind.Unit, Description = "Check it", HowToRun = "dotnet test", ExpectedResult = "Green" }],
                    },
                ],
            };

            string markdown = FeaturePlanMarkdownRenderer.Render(plan);

            Assert.DoesNotContain("## Phases & tasks", markdown);
            Assert.DoesNotContain("Build it", markdown);
            Assert.DoesNotContain("Reach the goal", markdown);
            Assert.DoesNotContain("T1.1", markdown);
            Assert.DoesNotContain("Do the thing", markdown);
            Assert.Contains("## TL;DR", markdown);
            Assert.Contains("## Acceptance criteria", markdown);
            Assert.Contains("AC-01", markdown);
            Assert.Contains("AT-01.1", markdown);
        }
    }
}
