using CodeAssistant.Lib.Models;
using CodeAssistant.WebApp.Models;
using CodeAssistant.WebApp.Services;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public sealed class PlanLibraryTests : IDisposable
    {
        private readonly string _devFolder = Path.Combine(Path.GetTempPath(), "PlanLibraryTests-" + Guid.NewGuid().ToString("N"));
        private readonly PlanLibrary _library;
        private string PlansRoot => Path.Combine(_devFolder, "central-plans");
        private string PlansA => Path.Combine(PlansRoot, "A");

        public PlanLibraryTests()
        {
            string repoA = Path.Combine(_devFolder, "A");
            string plansA = PlansA;
            Directory.CreateDirectory(Path.Combine(repoA, ".git"));
            Directory.CreateDirectory(plansA);
            File.WriteAllText(Path.Combine(plansA, "20261125-first.plan.md"), "# Plan: First from markdown\n\nBody of the first plan.\n");
            File.WriteAllText(Path.Combine(plansA, "20261125-first.plan.json"), FeaturePlanJson.Serialize(new FeaturePlan
            {
                Title = "First plan",
                Phases =
                [
                    new PlanPhase
                    {
                        Name = "Phase 1",
                        Tasks =
                        [
                            new PlanTask { Id = "T1.1", Title = "Done task", Status = PlanTaskStatus.Done },
                            new PlanTask { Id = "T1.2", Title = "Open task" },
                        ],
                    },
                ],
            }));
            File.WriteAllText(Path.Combine(plansA, "20261126-second.plan.md"), "# Plan: Second plan\n");
            File.WriteAllText(Path.Combine(plansA, "20261127-broken.plan.md"), "No heading here\n");
            File.WriteAllText(Path.Combine(plansA, "20261127-broken.plan.json"), "{ not json");
            File.WriteAllText(Path.Combine(plansA, "notes.md"), "# Plan: Notes\n");
            File.WriteAllText(Path.Combine(repoA, "root.plan.md"), "# Plan: Root\n");

            Directory.CreateDirectory(Path.Combine(_devFolder, "B", ".git"));

            Directory.CreateDirectory(Path.Combine(_devFolder, "C", "Plans"));
            File.WriteAllText(Path.Combine(_devFolder, "C", "Plans", "20261125-c.plan.md"), "# Plan: C\n");

            _library = new PlanLibrary(_devFolder, plansRoot: PlansRoot);
        }

        public void Dispose()
        {
            Directory.Delete(_devFolder, recursive: true);
        }

        [Fact]
        public void GetPlan_LegacyTasksDefaultToMediumAndTodo()
        {
            string plans = PlansA;
            File.WriteAllText(Path.Combine(plans, "20261128-legacy.plan.md"), "# Plan: Legacy");
            File.WriteAllText(Path.Combine(plans, "20261128-legacy.plan.json"),
                """{"title":"Legacy","phases":[{"name":"Phase","tasks":[{"id":"T1","title":"Old"},{"id":"T2","status":"todo"}]}]}""");

            PlanDocument document = _library.GetPlan("A", "20261128-legacy.plan.md");
            Assert.Null(document.PlanError);
            Assert.NotNull(document.Plan);
            PlanTask[] tasks = document.Plan.Phases.SelectMany(phase => phase.Tasks).ToArray();
            Assert.Equal(2, tasks.Length);
            Assert.All(tasks, task =>
            {
                Assert.Equal(TaskComplexity.Medium, task.Complexity);
                Assert.Equal(PlanTaskStatus.Todo, task.Status);
            });
        }

        [Fact]
        public void FeaturePlanJson_RoundTripsCamelCaseComplexityAndStatus()
        {
            FeaturePlan plan = new() { Phases = [new PlanPhase { Tasks = [new PlanTask { Complexity = TaskComplexity.High, Status = PlanTaskStatus.InProgress }] }] };
            string json = FeaturePlanJson.Serialize(plan);
            using System.Text.Json.JsonDocument parsed = System.Text.Json.JsonDocument.Parse(json);
            System.Text.Json.JsonElement task = parsed.RootElement.GetProperty("phases")[0].GetProperty("tasks")[0];
            Assert.Equal("high", task.GetProperty("complexity").GetString());
            Assert.Equal("inProgress", task.GetProperty("status").GetString());
            PlanTask roundTrip = Assert.Single(Assert.Single(FeaturePlanJson.Deserialize(json).Phases).Tasks);
            Assert.Equal(TaskComplexity.High, roundTrip.Complexity);
            Assert.Equal(PlanTaskStatus.InProgress, roundTrip.Status);
        }

        [Fact]
        public void ListPlans_ReturnsPlansOfGitRepositoriesNewestFirst()
        {
            RepositoryPlans repository = Assert.Single(_library.ListPlans());
            Assert.Equal("A", repository.Name);
            Assert.Equal(Path.Combine(_devFolder, "A"), repository.Path);
            Assert.Collection(repository.Plans,
                broken => Assert.Equal(new PlanSummary("20261127-broken.plan.md", "20261127-broken", "2026-11-27", 0, 0, false), broken),
                second => Assert.Equal(new PlanSummary("20261126-second.plan.md", "Second plan", "2026-11-26", 0, 0, false), second),
                first => Assert.Equal(new PlanSummary("20261125-first.plan.md", "First plan", "2026-11-25", 2, 1, true), first));
        }

        [Fact]
        public void ListPlans_UsesCentralPlansAndIgnoresRepositoryPlans()
        {
            string name = "CentralTest-" + Guid.NewGuid().ToString("N");
            string repo = Path.Combine(_devFolder, name);
            string central = Path.Combine(PlansRoot, name);
            Directory.CreateDirectory(Path.Combine(repo, ".git"));
            Directory.CreateDirectory(Path.Combine(repo, "Plans"));
            Directory.CreateDirectory(central);
            try
            {
                File.WriteAllText(Path.Combine(repo, "Plans", "old.plan.md"), "# Plan: Old");
                File.WriteAllText(Path.Combine(central, "new.plan.md"), "# Plan: Central");
                RepositoryPlans group = Assert.Single(_library.ListPlans(), r => r.Name == name);
                Assert.Equal("new.plan.md", Assert.Single(group.Plans).FileName);
                Assert.Throws<FileNotFoundException>(() => _library.GetPlan(name, "old.plan.md"));
            }
            finally { Directory.Delete(central, recursive: true); }
        }

        [Fact]
        public void ListPlans_IsEmptyWithoutDevFolder()
        {
            Assert.Empty(new PlanLibrary((string?)null).ListPlans());
            Assert.Empty(new PlanLibrary(Path.Combine(_devFolder, "missing")).ListPlans());
        }

        [Fact]
        public void GetPlan_ReturnsMarkdownAndTasks()
        {
            PlanDocument document = _library.GetPlan("a", "20261125-first.plan.md");

            Assert.Equal("A", document.Repository);
            Assert.Equal("20261125-first.plan.md", document.FileName);
            Assert.Contains("Body of the first plan.", document.Markdown);
            Assert.Null(document.PlanError);
            Assert.NotNull(document.Plan);
            Assert.Equal(2, document.Plan.Phases.SelectMany(p => p.Tasks).Count());
        }

        [Fact]
        public void ListPlans_UsesCentralPlanEvenWhenWorktreeHasDifferentTasks()
        {
            string worktreesRoot = Path.Combine(_devFolder, "worktrees");
            string worktreePath = Path.Combine(worktreesRoot, "20261125-first", "A");
            string worktreePlans = Path.Combine(worktreePath, "Plans");
            Directory.CreateDirectory(worktreePlans);
            File.WriteAllText(Path.Combine(worktreePlans, "20261125-first.plan.json"), FeaturePlanJson.Serialize(new FeaturePlan
            {
                Title = "Worktree plan",
                Phases =
                [
                    new PlanPhase
                    {
                        Name = "Worktree phase",
                        Tasks =
                        [
                            new PlanTask { Id = "T2.1", Title = "Worktree done", Status = PlanTaskStatus.Done },
                            new PlanTask { Id = "T2.2", Title = "Another worktree done", Status = PlanTaskStatus.Done },
                            new PlanTask { Id = "T2.3", Title = "Worktree in progress", Status = PlanTaskStatus.InProgress },
                        ],
                    },
                ],
            }));
            PlanLibrary library = new(_devFolder, worktreesRoot, PlansRoot);

            PlanSummary summary = Assert.Single(Assert.Single(library.ListPlans()).Plans, p => p.FileName == "20261125-first.plan.md");
            Assert.True(summary.InWorktree);
            Assert.Equal("First plan", summary.Title);
            Assert.Equal(2, summary.TaskCount);
            Assert.Equal(1, summary.DoneCount);

            PlanDocument document = library.GetPlan("A", "20261125-first.plan.md");
            Assert.Contains("Body of the first plan.", document.Markdown);
            Assert.Equal(worktreePath, document.WorktreePath);
            Assert.Null(document.PlanError);
            Assert.NotNull(document.Plan);
            Assert.Equal(new[] { "T1.1", "T1.2" }, document.Plan.Phases.SelectMany(phase => phase.Tasks).Select(task => task.Id));
        }

        private static string FinishedPlanJson()
        {
            return FeaturePlanJson.Serialize(new FeaturePlan
            {
                Title = "Finished",
                Phases = [new PlanPhase { Name = "P", Tasks = [new PlanTask { Id = "T1.1", Status = PlanTaskStatus.Done }, new PlanTask { Id = "T1.2", Status = PlanTaskStatus.Skipped }] }],
            });
        }

        [Fact]
        public void ListPlans_PlanWithAllTasksDoneOrSkippedIsFinished()
        {
            string plans = PlansA;
            File.WriteAllText(Path.Combine(plans, "20261130-finished.plan.md"), "# Plan: Finished");
            File.WriteAllText(Path.Combine(plans, "20261130-finished.plan.json"), FinishedPlanJson());

            IReadOnlyList<PlanSummary> summaries = Assert.Single(_library.ListPlans()).Plans;
            Assert.True(Assert.Single(summaries, p => p.FileName == "20261130-finished.plan.md").Finished);
            Assert.False(Assert.Single(summaries, p => p.FileName == "20261125-first.plan.md").Finished);
            Assert.False(Assert.Single(summaries, p => p.FileName == "20261126-second.plan.md").Finished);
        }

        [Fact]
        public void ListPlans_FinishedPlanWithWorktreeIsNotFinished()
        {
            string plans = PlansA;
            File.WriteAllText(Path.Combine(plans, "20261130-finished.plan.md"), "# Plan: Finished");
            File.WriteAllText(Path.Combine(plans, "20261130-finished.plan.json"), FinishedPlanJson());
            string worktreesRoot = Path.Combine(_devFolder, "worktrees");
            string worktreePlans = Path.Combine(worktreesRoot, "20261130-finished", "A", "Plans");
            Directory.CreateDirectory(worktreePlans);
            File.WriteAllText(Path.Combine(worktreePlans, "20261130-finished.plan.json"), FinishedPlanJson());

            PlanSummary summary = Assert.Single(Assert.Single(new PlanLibrary(_devFolder, worktreesRoot, PlansRoot).ListPlans()).Plans, p => p.FileName == "20261130-finished.plan.md");
            Assert.True(summary.InWorktree);
            Assert.False(summary.Finished);
        }

        private static FeaturePlan CostedPlan(params ImplementationRunCost[] runs)
        {
            return new FeaturePlan
            {
                Title = "Costed",
                Phases = [new PlanPhase { Name = "P", Tasks = [new PlanTask { Id = "T1.1", Title = "Task" }] }],
                Costs = new PlanCostReport
                {
                    Planning = new PlanningCost { Total = 0.25m },
                    Implementation = [.. runs],
                },
            };
        }

        [Fact]
        public void ListPlans_SummarizesTotalCostOfPlanningAndRuns()
        {
            string plans = PlansA;
            File.WriteAllText(Path.Combine(plans, "20261129-costed.plan.md"), "# Plan: Costed");
            File.WriteAllText(Path.Combine(plans, "20261129-costed.plan.json"), FeaturePlanJson.Serialize(CostedPlan(new ImplementationRunCost { Total = 1.5m })));

            PlanSummary summary = Assert.Single(Assert.Single(_library.ListPlans()).Plans, p => p.FileName == "20261129-costed.plan.md");
            Assert.Equal(1.75m, summary.TotalCost);
            Assert.Equal(1, summary.TaskCount);
        }

        [Fact]
        public void ListPlans_PlanWithoutCostsHasNullTotalAndLoadsTasks()
        {
            PlanSummary summary = Assert.Single(Assert.Single(_library.ListPlans()).Plans, p => p.FileName == "20261125-first.plan.md");
            Assert.Null(summary.TotalCost);
            Assert.Equal(2, summary.TaskCount);
        }

        [Fact]
        public void ListPlans_CentralCostsTakePrecedence()
        {
            string plans = PlansA;
            File.WriteAllText(Path.Combine(plans, "20261129-costed.plan.md"), "# Plan: Costed");
            File.WriteAllText(Path.Combine(plans, "20261129-costed.plan.json"), FeaturePlanJson.Serialize(CostedPlan(new ImplementationRunCost { Total = 1m }, new ImplementationRunCost { Total = 2m })));
            string worktreesRoot = Path.Combine(_devFolder, "worktrees");
            string worktreePlans = Path.Combine(worktreesRoot, "20261129-costed", "A", "Plans");
            Directory.CreateDirectory(worktreePlans);
            File.WriteAllText(Path.Combine(worktreePlans, "20261129-costed.plan.json"),
                FeaturePlanJson.Serialize(CostedPlan()));

            PlanSummary summary = Assert.Single(Assert.Single(new PlanLibrary(_devFolder, worktreesRoot, PlansRoot).ListPlans()).Plans, p => p.FileName == "20261129-costed.plan.md");
            Assert.Equal(3.25m, summary.TotalCost);
        }

        [Fact]
        public void InvalidWorktreePlan_UsesCentralPlanAndReportsWorktree()
        {
            string worktreesRoot = Path.Combine(_devFolder, "worktrees");
            string worktreePlans = Path.Combine(worktreesRoot, "20261125-first", "A", "Plans");
            Directory.CreateDirectory(worktreePlans);
            File.WriteAllText(Path.Combine(worktreePlans, "20261125-first.plan.json"), "{ not json");
            PlanLibrary library = new(_devFolder, worktreesRoot, PlansRoot);

            PlanSummary summary = Assert.Single(Assert.Single(library.ListPlans()).Plans, p => p.FileName == "20261125-first.plan.md");
            Assert.True(summary.InWorktree);
            Assert.Equal("First plan", summary.Title);
            Assert.Equal(2, summary.TaskCount);
            Assert.Equal(1, summary.DoneCount);

            PlanDocument document = library.GetPlan("A", "20261125-first.plan.md");
            Assert.Equal(Path.Combine(worktreesRoot, "20261125-first", "A"), document.WorktreePath);
            Assert.NotNull(document.Plan);
            Assert.Equal(new[] { "T1.1", "T1.2" }, document.Plan.Phases.SelectMany(phase => phase.Tasks).Select(task => task.Id));
        }

        [Fact]
        public void InvalidCentralPlan_DoesNotLoadValidWorktreePlan()
        {
            string worktreesRoot = Path.Combine(_devFolder, "worktrees");
            string worktreePlans = Path.Combine(worktreesRoot, "20261127-broken", "A", "Plans");
            Directory.CreateDirectory(worktreePlans);
            File.WriteAllText(Path.Combine(worktreePlans, "20261127-broken.plan.json"), FinishedPlanJson());
            PlanLibrary library = new(_devFolder, worktreesRoot, PlansRoot);
            PlanSummary summary = Assert.Single(Assert.Single(library.ListPlans()).Plans, p => p.FileName == "20261127-broken.plan.md");
            Assert.True(summary.InWorktree);
            Assert.False(summary.HasTasks);
            PlanDocument document = library.GetPlan("A", "20261127-broken.plan.md");
            Assert.Null(document.Plan);
            Assert.NotNull(document.PlanError);
            Assert.Equal(Path.GetDirectoryName(worktreePlans), document.WorktreePath);
        }

        [Fact]
        public void PlanWithoutWorktree_HasNoWorktreeState()
        {
            PlanLibrary library = new(_devFolder, Path.Combine(_devFolder, "worktrees"), PlansRoot);

            PlanSummary summary = Assert.Single(Assert.Single(library.ListPlans()).Plans, p => p.FileName == "20261125-first.plan.md");
            Assert.False(summary.InWorktree);
            PlanDocument document = library.GetPlan("A", "20261125-first.plan.md");
            Assert.Null(document.WorktreePath);
        }

        [Theory]
        [InlineData("20261126-second.plan.md", "No task data (missing .plan.json).")]
        [InlineData("20261127-broken.plan.md", "Could not read the .plan.json:")]
        public void GetPlan_ReportsMissingOrInvalidJson(string fileName, string error)
        {
            PlanDocument document = _library.GetPlan("A", fileName);

            Assert.NotEmpty(document.Markdown);
            Assert.Null(document.Plan);
            Assert.NotNull(document.PlanError);
            Assert.StartsWith(error, document.PlanError);
        }

        [Theory]
        [InlineData("A", "..\\B\\x.plan.md")]
        [InlineData("A", "../B/x.plan.md")]
        [InlineData("A", "Plans/x.plan.md")]
        [InlineData("A", "Plans\\20261125-first.plan.md")]
        [InlineData("A", "..\\root.plan.md")]
        [InlineData("A", "notes.md")]
        [InlineData("A", "20261125-first.plan.json")]
        [InlineData("A", "")]
        [InlineData("C", "20261125-c.plan.md")]
        [InlineData("..", "A\\Plans\\20261125-first.plan.md")]
        public void GetPlan_RejectsInvalidInput(string repository, string fileName)
        {
            Assert.Throws<ArgumentException>(() => _library.GetPlan(repository, fileName));
        }

        [Fact]
        public void GetPlan_RejectsAbsolutePath()
        {
            Assert.Throws<ArgumentException>(() => _library.GetPlan("A", Path.Combine(_devFolder, "A", "Plans", "20261125-first.plan.md")));
        }

        [Fact]
        public void GetPlan_ThrowsWhenThePlanDoesNotExist()
        {
            Assert.Throws<FileNotFoundException>(() => _library.GetPlan("A", "20261128-missing.plan.md"));
        }
    }
}
