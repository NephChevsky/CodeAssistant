using System.Collections.Concurrent;
using CodeAssistant.Lib.Models;
using CodeAssistant.Lib.Planning;
using CodeAssistant.WebApp.Models;
using CodeAssistant.WebApp.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public class PlanningRunTests
    {
        [Fact]
        public async Task Start_SendsUsageBeforeCompletion()
        {
            RecordingClient client = new();
            PlanningRun run = PlanningRun.Start(new FakeFeaturePlanner(), new FeatureRequest(), client, NullLogger.Instance);
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            try
            {
                while (!client.Events.Any(e => e.Method == "PlanCompleted"))
                {
                    await Task.Delay(10, timeout.Token);
                }
            }
            finally
            {
                await run.DisposeAsync();
            }

            Assert.Collection(client.Events,
                usage =>
                {
                    Assert.Equal("PlanUsage", usage.Method);
                    Assert.Equal(new object?[] { 0.01m, 0.03m }, usage.Args);
                },
                completed => Assert.Equal("PlanCompleted", completed.Method));
        }

        [Fact]
        public async Task Start_SendsReasoningAndToolStartedInOrderBeforeCompletion()
        {
            RecordingClient client = new();
            PlanningRun run = PlanningRun.Start(new ActivityFeaturePlanner(), new FeatureRequest(), client, NullLogger.Instance);
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            try
            {
                await WaitForEventAsync(client, "PlanCompleted", timeout.Token);
            }
            finally
            {
                await run.DisposeAsync();
            }

            Assert.Collection(client.Events,
                reasoning =>
                {
                    Assert.Equal("PlanReasoning", reasoning.Method);
                    Assert.Equal(new object?[] { "x" }, reasoning.Args);
                },
                started =>
                {
                    Assert.Equal("PlanToolStarted", started.Method);
                    Assert.Equal(new object?[] { "submit_plan" }, started.Args);
                },
                completed => Assert.Equal("PlanCompleted", completed.Method));
        }

        [Fact]
        public async Task ReviewPlanAsync_SendsMarkdownAndPlans()
        {
            RecordingClient client = new();
            ReviewingFeaturePlanner planner = new();
            PlanningRun run = PlanningRun.Start(planner, new FeatureRequest(), client, NullLogger.Instance);
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            try
            {
                (string Method, object?[] Args) review = await WaitForEventAsync(client, "PlanReview", timeout.Token);
                Assert.Equal(2, review.Args.Length);
                Assert.Equal("md", review.Args[0]);
                Assert.Same(planner.Plans, review.Args[1]);

                run.Review(true, null);
                await WaitForEventAsync(client, "PlanCompleted", timeout.Token);
            }
            finally
            {
                await run.DisposeAsync();
            }
        }

        [Fact]
        public async Task PlanCompleted_ForwardsSavedPaths()
        {
            RecordingClient client = new();
            PlanningRun run = PlanningRun.Start(new SavedFeaturePlanner(), new FeatureRequest(), client, NullLogger.Instance);
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            try
            {
                (string Method, object?[] Args) completed = await WaitForEventAsync(client, "PlanCompleted", timeout.Token);
                List<SavedPlan> saved = Assert.IsType<List<SavedPlan>>(Assert.Single(completed.Args));
                Assert.Equal(
                    [new SavedPlan("a.md", "a.json"), new SavedPlan("b.md", "b.json")],
                    saved);
                Assert.Equal(new[] { "MarkdownPath", "JsonPath" }, typeof(SavedPlan).GetProperties().Select(property => property.Name));
            }
            finally
            {
                await run.DisposeAsync();
            }
        }

        private sealed class SavedFeaturePlanner : IFeaturePlanner
        {
            public Task<FeaturePlanResult> PlanAsync(FeatureRequest request, IPlanningInteraction interaction, CancellationToken cancellationToken = default)
            {
                FeaturePlan plan = new() { Title = "Plan" };
                return Task.FromResult(new FeaturePlanResult(
                    [new PlanFile(plan, "a.md", "a.json"), new PlanFile(plan, "b.md", "b.json")], "s"));
            }
        }

        private static async Task<(string Method, object?[] Args)> WaitForEventAsync(RecordingClient client, string method, CancellationToken cancellationToken)
        {
            while (true)
            {
                foreach ((string Method, object?[] Args) recorded in client.Events)
                {
                    if (recorded.Method == method)
                    {
                        return recorded;
                    }
                }

                await Task.Delay(10, cancellationToken);
            }
        }

        private sealed class ReviewingFeaturePlanner : IFeaturePlanner
        {
            public IReadOnlyList<FeaturePlan> Plans { get; } = [new FeaturePlan { Title = "Plan" }];

            public async Task<FeaturePlanResult> PlanAsync(FeatureRequest request, IPlanningInteraction interaction, CancellationToken cancellationToken = default)
            {
                PlanReview review = await interaction.ReviewPlanAsync(Plans, "md", cancellationToken);
                Assert.True(review.Approved);
                return new FeaturePlanResult([], "s");
            }
        }

        private sealed class ActivityFeaturePlanner : IFeaturePlanner
        {
            public Task<FeaturePlanResult> PlanAsync(FeatureRequest request, IPlanningInteraction interaction, CancellationToken cancellationToken = default)
            {
                interaction.OnReasoning("x");
                interaction.OnToolStarted("submit_plan");
                return Task.FromResult(new FeaturePlanResult([], "s"));
            }
        }

        private sealed class FakeFeaturePlanner : IFeaturePlanner
        {
            public Task<FeaturePlanResult> PlanAsync(FeatureRequest request, IPlanningInteraction interaction, CancellationToken cancellationToken = default)
            {
                interaction.OnUsage(0.01m, 0.03m);
                return Task.FromResult(new FeaturePlanResult([], "s"));
            }
        }

        private sealed class RecordingClient : IClientProxy
        {
            public ConcurrentQueue<(string Method, object?[] Args)> Events { get; } = new();

            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                Events.Enqueue((method, args));
                return Task.CompletedTask;
            }
        }
    }
}
