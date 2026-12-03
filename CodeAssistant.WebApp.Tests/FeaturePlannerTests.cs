using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAssistant.Lib.Models;
using CodeAssistant.Lib.Planning;
using CodeAssistant.Lib.Prompts;
using CodeAssistant.Lib.Rendering;
using CodeAssistant.Lib.Tools;
using LLMLib;
using LLMLib.DTO;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeAssistant.WebApp.Tests;

public sealed class FeaturePlannerTests
{
    private const string Model = "claude-opus-5.5";
    private const string Effort = "high";
    private const string DiscoveryFeedback = "Also inspect the settings";
    private const string PlanFeedback = "Split the widget task";

    [Fact]
    public Task Plan_SavesPerPhaseCostsInJsonOnly() => RunSingleRepositoryAsync(agentCosts: false);

    [Fact]
    public Task Plan_DiscardsCostsSubmittedByTheAgent() => RunSingleRepositoryAsync(agentCosts: true);

    [Fact]
    public async Task Plan_DeliversReasoningToInteractionButNotToPlanFiles()
    {
        using var sandbox = new TempDirectory();
        string root = sandbox.CreateGitRepository("Repo");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var llm = new ScriptedPlannerService(
        [
            new([0.1m], (s, ct) => s.Invoke(PlannerInteractionTools.CompleteDiscoveryName, ct, ("summary", "Findings"))),
            new([0.2m], (s, ct) => s.Invoke(PlannerInteractionTools.CompleteAlignmentName, ct, ("decisions", new[] { "Keep it simple" }))),
            new([0.3m], (s, ct) => s.Invoke(PlannerInteractionTools.SubmitPlanName, ct, ("plan", CreatePlan(root))), Reasoning: "secret-thought"),
        ]);
        var interaction = new ScriptedInteraction(discoveryFeedback: false, planFeedback: false);

        FeaturePlanResult result = await CreatePlanner(llm, sandbox).PlanAsync(new FeatureRequest
        {
            Description = "Add a widget",
            RepositoryRoot = root,
            Model = Model,
            ReasoningEffort = Effort,
        }, interaction, timeout.Token);

        Assert.Equal("secret-thought", string.Concat(interaction.Reasoning));
        PlanFile file = Assert.Single(result.Plans);
        Assert.DoesNotContain("secret-thought", File.ReadAllText(file.MarkdownPath));
        Assert.DoesNotContain("secret-thought", File.ReadAllText(file.JsonPath));
    }

    [Fact]
    public void SubmitPlanSchema_HasNoCostsProperty()
    {
        var tools = new PlannerInteractionTools(new ScriptedInteraction(false, false), new RepositorySandbox(null, []), () => { }, CancellationToken.None);
        AIFunction submit = Assert.Single(tools.CreateFunctions(), f => f.Name == PlannerInteractionTools.SubmitPlanName);

        JsonElement planProperties = submit.JsonSchema.GetProperty("properties").GetProperty("plan").GetProperty("properties");
        Assert.True(planProperties.TryGetProperty("acceptanceCriteria", out _));
        Assert.False(planProperties.TryGetProperty("costs", out _));
        Assert.DoesNotContain("\"costs\"", submit.JsonSchema.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Plan_MultiRepository_SavesSharedFullCostInEachPlan()
    {
        using var sandbox = new TempDirectory();
        string first = sandbox.CreateGitRepository("First");
        string second = sandbox.CreateGitRepository("Second");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var llm = new ScriptedPlannerService(
        [
            new([0.05m, 0.10m], (s, ct) => s.Invoke(PlannerInteractionTools.CompleteDiscoveryName, ct, ("summary", "Two repositories"))),
            new([0.30m], (s, ct) => s.Invoke(PlannerInteractionTools.CompleteAlignmentName, ct, ("decisions", new[] { "Change both repositories" }))),
            new([0.50m, 0.70m], async (s, ct) =>
            {
                Assert.StartsWith("Plan accepted.", await s.Invoke(PlannerInteractionTools.SubmitPlanName, ct, ("plan", CreatePlan(first))));
                Assert.StartsWith("Plan accepted.", await s.Invoke(PlannerInteractionTools.SubmitPlanName, ct, ("plan", CreatePlan(second))));
            }),
        ]);
        var interaction = new ScriptedInteraction(discoveryFeedback: false, planFeedback: false);

        FeaturePlanResult result = await CreatePlanner(llm, sandbox).PlanAsync(new FeatureRequest
        {
            Description = "Add a widget everywhere",
            RepositoryRoot = sandbox.Path,
            MultiRepository = true,
            Model = Model,
            ReasoningEffort = Effort,
        }, interaction, timeout.Token);

        llm.AssertAllTurnsPlayed();
        Assert.Equal(2, result.Plans.Count);
        PlanningCost firstCost = ReadPlanningCost(result.Plans[0], first);
        PlanningCost secondCost = ReadPlanningCost(result.Plans[1], second);
        foreach ((PlanningCost cost, string other) in new[] { (firstCost, second), (secondCost, first) })
        {
            Assert.Equal(0.70m, cost.Total);
            Assert.True(cost.Shared);
            Assert.Equal(new[] { other }, cost.SharedWith);
            Assert.Equal(new[] { 0.10m, 0.20m, 0.40m, 0m }, cost.Phases.Select(p => p.Cost));
        }

        Assert.Equal(firstCost.Total, secondCost.Total);
        foreach ((PlanFile plan, string repo) in new[] { (result.Plans[0], first), (result.Plans[1], second) })
        {
            Assert.Null(plan.CommitError);
            Assert.Equal(sandbox.Git(repo, "rev-parse", "--short", "HEAD").Trim(), plan.CommitHash);
        }
    }

    private static async Task RunSingleRepositoryAsync(bool agentCosts)
    {
        using var sandbox = new TempDirectory();
        string root = sandbox.CreateGitRepository("Repo");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var llm = new ScriptedPlannerService(
        [
            new([0.04m, 0.10m], (s, ct) => s.Invoke(PlannerInteractionTools.CompleteDiscoveryName, ct, ("summary", "First findings"))),
            new([0.25m], async (s, ct) =>
            {
                Assert.Contains(DiscoveryFeedback, s.LastPrompt);
                await s.Invoke(PlannerInteractionTools.CompleteDiscoveryName, ct, ("summary", "Findings with settings"));
            }),
            new([0.45m], (s, ct) => s.Invoke(PlannerInteractionTools.CompleteAlignmentName, ct, ("decisions", new[] { "Keep it simple" }))),
            new([0.60m, 0.80m], (s, ct) => s.Invoke(PlannerInteractionTools.SubmitPlanName, ct, ("plan", CreatePlan(root, agentCosts)))),
            new([1.30m], async (s, ct) =>
            {
                Assert.Contains(PlanFeedback, s.LastPrompt);
                await s.Invoke(PlannerInteractionTools.SubmitPlanName, ct, ("plan", CreatePlan(root, agentCosts)));
            }),
        ]);
        var interaction = new ScriptedInteraction(discoveryFeedback: true, planFeedback: true);

        FeaturePlanResult result = await CreatePlanner(llm, sandbox).PlanAsync(new FeatureRequest
        {
            Description = "Add a widget",
            RepositoryRoot = root,
            Model = Model,
            ReasoningEffort = Effort,
        }, interaction, timeout.Token);

        llm.AssertAllTurnsPlayed();
        Assert.Equal(2, interaction.DiscoveryReviews);
        Assert.Equal(2, interaction.PlanReviews);
        PlanFile file = Assert.Single(result.Plans);

        using (JsonDocument json = JsonDocument.Parse(File.ReadAllText(file.JsonPath)))
        {
            JsonElement phases = json.RootElement.GetProperty("costs").GetProperty("planning").GetProperty("phases");
            Assert.Equal(4, phases.GetArrayLength());
        }

        PlanningCost cost = ReadPlanningCost(file, root);
        Assert.Equal(
            new[] { (PlanningPhase.Discovery, 0.25m), (PlanningPhase.Alignment, 0.20m), (PlanningPhase.Design, 0.35m), (PlanningPhase.Refinement, 0.50m) },
            cost.Phases.Select(p => (p.Phase, p.Cost)));
        Assert.Equal(cost.Phases.Sum(p => p.Cost), cost.Total);
        Assert.Equal(1.30m, cost.Total);
        Assert.False(cost.Shared);
        Assert.Empty(cost.SharedWith);
        Assert.Equal(Model, cost.Model);
        Assert.Equal(Effort, cost.ReasoningEffort);
        Assert.Equal("planner-session", cost.SessionId);

        string markdown = File.ReadAllText(file.MarkdownPath);
        Assert.DoesNotContain("cost", markdown, StringComparison.OrdinalIgnoreCase);
        FeaturePlan saved = FeaturePlanJson.Deserialize(File.ReadAllText(file.JsonPath));
        saved.Costs = null;
        Assert.Equal(FeaturePlanMarkdownRenderer.Render(saved), markdown);
    }

    [Fact]
    public void Deserialize_PlanWithoutSessionIds_LeavesSessionIdsNull()
    {
        FeaturePlan plan = CreatePlan("repo");
        plan.Costs = new PlanCostReport
        {
            Planning = new PlanningCost { Total = 1m },
            Implementation = [new ImplementationRunCost { Sessions = [new AgentSessionCost { AgentId = "orchestrator" }] }],
        };
        JsonNode node = JsonNode.Parse(FeaturePlanJson.Serialize(plan))!;
        node["costs"]!["planning"]!.AsObject().Remove("sessionId");
        node["costs"]!["implementation"]![0]!["sessions"]![0]!.AsObject().Remove("sessionId");

        FeaturePlan loaded = FeaturePlanJson.Deserialize(node.ToJsonString());

        Assert.Null(loaded.Costs!.Planning!.SessionId);
        Assert.Null(Assert.Single(Assert.Single(loaded.Costs.Implementation).Sessions).SessionId);
    }

    private static PlanningCost ReadPlanningCost(PlanFile file, string repositoryRoot)
    {
        Assert.Equal(Path.Combine(repositoryRoot, "Plans"), Path.GetDirectoryName(file.JsonPath));
        FeaturePlan plan = FeaturePlanJson.Deserialize(File.ReadAllText(file.JsonPath));
        Assert.Equal(repositoryRoot, plan.RepositoryRoot);
        return Assert.IsType<PlanningCost>(plan.Costs?.Planning);
    }

    private static async Task<FeaturePlanResult> RunMinimalPlanAsync(TempDirectory sandbox, string root, PlannerOptions? options = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var llm = new ScriptedPlannerService(
        [
            new([0.1m], (s, ct) => s.Invoke(PlannerInteractionTools.CompleteDiscoveryName, ct, ("summary", "Findings"))),
            new([0.2m], (s, ct) => s.Invoke(PlannerInteractionTools.CompleteAlignmentName, ct, ("decisions", new[] { "Keep it simple" }))),
            new([0.3m], (s, ct) => s.Invoke(PlannerInteractionTools.SubmitPlanName, ct, ("plan", CreatePlan(root)))),
        ]);
        return await CreatePlanner(llm, sandbox, options).PlanAsync(new FeatureRequest
        {
            Description = "Add a widget",
            RepositoryRoot = root,
            Model = Model,
            ReasoningEffort = Effort,
        }, new ScriptedInteraction(discoveryFeedback: false, planFeedback: false), timeout.Token);
    }

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    [Fact]
    public async Task Plan_CommitsOnlyPlanFilesOnCurrentBranch()
    {
        using var sandbox = new TempDirectory();
        string root = sandbox.CreateGitRepository("Repo");
        File.WriteAllText(Path.Combine(root, "staged.txt"), "staged\n");
        sandbox.Git(root, "add", "staged.txt");

        PlanFile file = Assert.Single((await RunMinimalPlanAsync(sandbox, root)).Plans);

        Assert.Null(file.CommitError);
        Assert.Equal(sandbox.Git(root, "rev-parse", "--short", "HEAD").Trim(), file.CommitHash);
        Assert.Equal("Add plan: Widget feature", sandbox.Git(root, "log", "-1", "--format=%s").Trim());
        string[] committed = Lines(sandbox.Git(root, "show", "--name-only", "--format=", "HEAD"));
        Assert.Equal(2, committed.Length);
        Assert.Contains(committed, p => p == "Plans/" + Path.GetFileName(file.MarkdownPath) && p.EndsWith(".plan.md"));
        Assert.Contains(committed, p => p == "Plans/" + Path.GetFileName(file.JsonPath) && p.EndsWith(".plan.json"));
        Assert.Equal(new[] { "?? readme.txt", "A  staged.txt" }, Lines(sandbox.Git(root, "status", "--porcelain")).Order().ToArray());
        Assert.Equal("main", sandbox.Git(root, "symbolic-ref", "--short", "HEAD").Trim());
    }

    [Fact]
    public async Task Plan_DetachedHead_SavesWithoutCommitting()
    {
        using var sandbox = new TempDirectory();
        string root = sandbox.CreateGitRepository("Repo");
        sandbox.Git(root, "add", "readme.txt");
        sandbox.Git(root, "-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "-q", "-m", "Initial");
        sandbox.Git(root, "checkout", "-q", "--detach");
        string head = sandbox.Git(root, "rev-parse", "HEAD");

        PlanFile file = Assert.Single((await RunMinimalPlanAsync(sandbox, root)).Plans);

        Assert.True(File.Exists(file.MarkdownPath));
        Assert.True(File.Exists(file.JsonPath));
        Assert.Null(file.CommitHash);
        Assert.Contains("detached", file.CommitError);
        Assert.Equal(head, sandbox.Git(root, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task Plan_CommitFailure_SavesAndReportsError()
    {
        using var sandbox = new TempDirectory();
        string root = sandbox.CreateGitRepository("Repo");
        string lockFile = Path.Combine(root, ".git", "index.lock");
        File.WriteAllText(lockFile, "");
        try
        {
            PlanFile file = Assert.Single((await RunMinimalPlanAsync(sandbox, root)).Plans);

            Assert.True(File.Exists(file.MarkdownPath));
            Assert.True(File.Exists(file.JsonPath));
            Assert.Null(file.CommitHash);
            Assert.Contains("index.lock", file.CommitError);
            Assert.Contains("?? Plans/", sandbox.Git(root, "status", "--porcelain"));
        }
        finally
        {
            File.Delete(lockFile);
        }
    }

    [Fact]
    public async Task Plan_OutsideGitRepository_SavesAndReportsError()
    {
        using var sandbox = new TempDirectory();
        string root = sandbox.CreateGitRepository("Repo");
        string output = Path.Combine(sandbox.Path, "NotGit");
        Directory.CreateDirectory(output);
        var options = new PlannerOptions { GitEnvironment = sandbox.GitEnvironment, PlansOutputDirectory = output };

        PlanFile file = Assert.Single((await RunMinimalPlanAsync(sandbox, root, options)).Plans);

        Assert.Equal(output, Path.GetDirectoryName(file.MarkdownPath));
        Assert.True(File.Exists(file.MarkdownPath));
        Assert.True(File.Exists(file.JsonPath));
        Assert.Null(file.CommitHash);
        Assert.Contains("not inside a git repository", file.CommitError);
    }

    private static FeaturePlanner CreatePlanner(ILLMService llm, TempDirectory sandbox, PlannerOptions? options = null) =>
        new(llm, options ?? new PlannerOptions { GitEnvironment = sandbox.GitEnvironment }, new PromptLibrary(Path.Combine(Path.GetTempPath(), "missing-prompts-" + Guid.NewGuid().ToString("N"))));


    private static FeaturePlan CreatePlan(string repositoryRoot, bool agentCosts = false) => new()
    {
        Title = "Widget feature",
        RepositoryRoot = repositoryRoot,
        Summary = "Add a widget.",
        Phases =
        [
            new PlanPhase
            {
                Name = "Widget",
                Goal = "Ship the widget",
                Tasks = [new PlanTask { Id = "T1.1", Title = "Create widget", Description = "Write the widget", AcceptanceCriterionIds = ["AC-01"], Files = ["widget.txt"] }],
            },
        ],
        AcceptanceCriteria =
        [
            new AcceptanceCriterion
            {
                Id = "AC-01",
                Description = "The widget exists",
                Tests = [new AcceptanceTest { Id = "AT-01.1", Kind = AcceptanceTestKind.Manual, Description = "Open the widget", HowToRun = "Open widget.txt", ExpectedResult = "It is there" }],
            },
        ],
        RelevantFiles = [new RelevantFile { Path = "widget.txt", Change = FileChangeKind.Create, Purpose = "The widget" }],
        Costs = agentCosts
            ? new PlanCostReport
            {
                Planning = new PlanningCost
                {
                    Total = 999m,
                    Phases = [new PlanningPhaseCost { Phase = PlanningPhase.Discovery, Cost = 999m }],
                    Model = "agent-model",
                    Shared = true,
                    SharedWith = ["elsewhere"],
                },
            }
            : null,
    };

    private sealed class ScriptedInteraction(bool discoveryFeedback, bool planFeedback) : IPlanningInteraction
    {
        public int DiscoveryReviews { get; private set; }
        public int PlanReviews { get; private set; }
        public void OnPhaseChanged(PlanningPhase phase) { }
        public void OnAssistantMessage(string markdown) { }
        public void OnUsage(decimal responseCost, decimal sessionCost) { }
        public void OnToolInvoked(string toolName, string summary) { }
        public List<string> Reasoning { get; } = [];
        public void OnReasoning(string text) => Reasoning.Add(text);
        public void OnToolStarted(string toolName) { }
        public Task<string> AskUserAsync(PlannerQuestion question, CancellationToken cancellationToken) => throw new InvalidOperationException("Unexpected user question.");

        public Task<PlanReview> ReviewPhaseAsync(PlanningPhase phase, string markdown, CancellationToken cancellationToken)
        {
            if (phase == PlanningPhase.Discovery && ++DiscoveryReviews == 1 && discoveryFeedback)
                return Task.FromResult(new PlanReview(false, DiscoveryFeedback));
            return Task.FromResult(new PlanReview(true));
        }

        public Task<PlanReview> ReviewPlanAsync(IReadOnlyList<FeaturePlan> plans, string markdown, CancellationToken cancellationToken)
        {
            Assert.DoesNotContain("cost", markdown, StringComparison.OrdinalIgnoreCase);
            return Task.FromResult(++PlanReviews == 1 && planFeedback ? new PlanReview(false, PlanFeedback) : new PlanReview(true));
        }
    }

    private sealed record Turn(decimal[] CumulativeCosts, Func<ScriptedSession, CancellationToken, Task> Act, string? Reasoning = null);

    private sealed class ScriptedPlannerService(IReadOnlyList<Turn> turns) : ILLMService
    {
        private ScriptedSession? _session;

        public void AssertAllTurnsPlayed() => Assert.Equal(turns.Count, _session?.Turns);

        public Task<ILLMSession> CreateSessionAsync(LLMSessionOptions? options = null, CancellationToken cancellationToken = default)
        {
            Assert.NotNull(options);
            Assert.Null(_session);
            _session = new ScriptedSession(options, turns);
            return Task.FromResult<ILLMSession>(_session);
        }
        public Task<ILLMSession?> OpenSessionAsync(string sessionId, LLMSessionOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatSessionInfo>> GetSessionsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ScriptedSession(LLMSessionOptions options, IReadOnlyList<Turn> turns) : ILLMSession
    {
        private decimal _sessionCost;
        public int Turns { get; private set; }
        public string LastPrompt { get; private set; } = "";
        public string SessionId => "planner-session";
        public decimal SessionCost => _sessionCost;

        public async IAsyncEnumerable<LLMStreamItem> AskStreamingAsync(string prompt, IReadOnlyList<ChatAttachment>? attachments = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.True(Turns < turns.Count, "Unexpected extra turn: " + prompt);
            Turn turn = turns[Turns++];
            LastPrompt = prompt;
            if (turn.Reasoning is not null) yield return new LLMReasoningChunk(turn.Reasoning);
            foreach (decimal cumulative in turn.CumulativeCosts)
            {
                decimal response = cumulative - _sessionCost;
                _sessionCost = cumulative;
                yield return new LLMUsageUpdate(response, cumulative);
            }

            await turn.Act(this, cancellationToken);
            yield return new LLMTextChunk("script turn complete");
        }

        public async Task<string> Invoke(string name, CancellationToken cancellationToken, params (string Name, object Value)[] values)
        {
            AIFunction function = Assert.Single(options.Tools!.OfType<AIFunction>(), tool => tool.Name == name);
            var arguments = new AIFunctionArguments();
            foreach (var (key, value) in values) arguments[key] = JsonSerializer.SerializeToElement(value, value.GetType(), FeaturePlanJson.Options);
            object? result = await function.InvokeAsync(arguments, cancellationToken);
            string text = result is JsonElement json ? Assert.IsType<string>(json.GetString()) : Assert.IsType<string>(result);
            Assert.DoesNotContain("invalid", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Rejected", text);
            return text;
        }

        public Task<IReadOnlyList<ChatMessageInfo>> GetMessagesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "FeaturePlannerTests-" + Guid.NewGuid().ToString("N"))));

        public TempDirectory() => Directory.CreateDirectory(Path);

        public IReadOnlyDictionary<string, string> GitEnvironment => new Dictionary<string, string>
        {
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_CONFIG_GLOBAL"] = System.IO.Path.Combine(Path, "no-global-config"),
            ["GIT_TERMINAL_PROMPT"] = "0",
        };

        public string Git(string dir, params string[] args)
        {
            var info = new ProcessStartInfo("git") { WorkingDirectory = dir, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach ((string key, string value) in GitEnvironment) info.Environment[key] = value;
            foreach (string arg in args) info.ArgumentList.Add(arg);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Unable to start git.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30000)) { process.Kill(entireProcessTree: true); throw new TimeoutException($"git {args[0]} timed out."); }
            if (process.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {stdout.GetAwaiter().GetResult()}{stderr.GetAwaiter().GetResult()}");
            return stdout.GetAwaiter().GetResult();
        }

        public string CreateGitRepository(string name)
        {
            string root = System.IO.Path.Combine(Path, name);
            Directory.CreateDirectory(root);
            Git(root, "init", "-q", "-b", "main");
            File.WriteAllText(System.IO.Path.Combine(root, "readme.txt"), "repository\n");
            return root;
        }

        public void Dispose()
        {
            if (!Directory.Exists(Path)) return;
            foreach (string file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(Path, recursive: true);
        }
    }
}
