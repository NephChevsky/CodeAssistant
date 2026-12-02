using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using CodeAssistant.Lib.Planning;
using CodeAssistant.Lib.Prompts;
using CodeAssistant.WebApp.Models;
using CodeAssistant.WebApp.Services;
using LLMLib;
using Microsoft.AspNetCore.SignalR;

namespace CodeAssistant.WebApp.Hubs
{
    /// <summary>
    /// Chat: <see cref="StartChat"/> then <see cref="SendMessage"/> (streamed text, tool, and usage chunks).
    /// Planning: <see cref="StartPlan"/>, then answer the PlanQuestion events and the PhaseReview(phase, markdown) / PlanReview(markdown, plans) events (with <see cref="ReviewPlan"/>)
    /// PlanReasoning(text) events stream the model's reasoning and PlanToolStarted(toolName) events report a tool that is starting.
    /// PlanUsage events report current turn and session costs until PlanCompleted, PlanFailed or PlanCancelled.
    /// Plans browser: <see cref="ListPlans"/> then <see cref="GetPlan"/> read the plans saved in the DevFolder repositories.
    /// Implementation: <see cref="StartImplementation"/> starts a connection-independent run; <see cref="AttachRun"/> joins its live event group and replays its snapshot.
    /// <see cref="GenerateRunReport"/> starts a run report at final review (reportStarted, then report or reportFailed events).
    /// Branches: <see cref="ListBranches"/> and <see cref="CompareBranches"/> compare local branches; <see cref="GetRunBranches"/> returns a run's source branch, run branch and whether it exists.
    /// </summary>
    public sealed class AssistantHub : Hub
    {
        private readonly ILLMService _llm;
        private readonly PromptLibrary _prompts;
        private readonly IFeaturePlanner _planner;
        private readonly AssistantConnections _connections;
        private readonly IHubContext<AssistantHub> _hubContext;
        private readonly ILogger<PlanningRun> _planningLogger;
        private readonly IConfiguration _configuration;
        private readonly PlanLibrary _plans;
        private readonly ImplementationRegistry _runs;
        private readonly BranchComparer _branches;

        public AssistantHub(ILLMService llm, PromptLibrary prompts, IFeaturePlanner planner, AssistantConnections connections, IHubContext<AssistantHub> hubContext, ILogger<PlanningRun> planningLogger, IConfiguration configuration, PlanLibrary plans, ImplementationRegistry runs, BranchComparer branches)
        {
            _llm = llm;
            _prompts = prompts;
            _planner = planner;
            _connections = connections;
            _hubContext = hubContext;
            _planningLogger = planningLogger;
            _configuration = configuration;
            _plans = plans;
            _runs = runs;
            _branches = branches;
        }

        private ConnectionState State => _connections.Get(Context.ConnectionId);

        public async Task StartChat(ChatSettings settings)
        {
            ConnectionState state = State;
            await state.StopChatAsync();
            state.Chat = await ChatConversation.CreateAsync(_llm, _prompts, settings, Context.ConnectionAborted);
        }

        public IAsyncEnumerable<ChatChunk> SendMessage(string message, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                throw new HubException("The message is empty.");
            }

            ChatConversation chat = State.Chat ?? throw new HubException("Start a chat first.");
            return chat.SendAsync(message, cancellationToken);
        }

        /// <summary>Git repositories directly under the configured DevFolder (empty when it is not set or does not exist).</summary>
        public IReadOnlyList<RepositoryInfo> GetRepositories() => _plans.GetRepositories();

        /// <summary>Saved plans (Plans/*.plan.md) of every git repository under DevFolder, grouped by repository.</summary>
        public IReadOnlyList<RepositoryPlans> ListPlans() => _plans.ListPlans();

        /// <summary>The markdown and tasks of a saved plan, identified by its repository name and bare .plan.md file name.</summary>
        public PlanDocument GetPlan(string repository, string fileName)
        {
            try
            {
                return _plans.GetPlan(repository, fileName);
            }
            catch (ArgumentException ex)
            {
                throw new HubException(ex.Message);
            }
            catch (FileNotFoundException)
            {
                throw new HubException("Plan not found.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new HubException($"Could not read the plan: {ex.Message}");
            }
        }

        /// <summary>Starts a saved plan and joins its run event group.</summary>
        public async Task<string> StartImplementation(ImplementationSettings settings)
        {
            if (settings is null || string.IsNullOrWhiteSpace(settings.FileName)
                || settings.FileName.Contains("..", StringComparison.Ordinal)
                || settings.FileName.IndexOfAny(['/', '\\']) >= 0)
            {
                throw new HubException("Invalid plan file name.");
            }

            try
            {
                RepositoryInfo repository = _plans.GetRepositories().FirstOrDefault(repo =>
                    string.Equals(repo.Name, settings.Repository, StringComparison.OrdinalIgnoreCase))
                    ?? throw new HubException("Unknown repository.");
                PlanDocument plan = GetPlan(repository.Name, settings.FileName);
                if (plan.Plan is null || !plan.Plan.Phases.SelectMany(phase => phase.Tasks).Any())
                {
                    throw new HubException("Plan has no valid tasks.");
                }

                string? source = await TryGetCurrentBranchAsync(repository.Path);
                ImplementationRun run = _runs.Start(repository, plan.FileName, source);
                await Groups.AddToGroupAsync(Context.ConnectionId, $"run:{run.RunId}");
                return run.RunId;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                throw new HubException(ex.Message);
            }
        }

        public IReadOnlyList<RunSummary> ListRuns() => _runs.List();

        /// <summary>Local branches of a DevFolder repository and its checked-out branch (null when detached).</summary>
        public async Task<BranchListResult> ListBranches(string repository)
        {
            RepositoryInfo repo = FindRepository(repository);
            try
            {
                BranchList list = await _branches.ListBranchesAsync(repo.Path, Context.ConnectionAborted);
                return new BranchListResult(repo.Name, list.Branches, list.CurrentBranch);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                throw new HubException(ex.Message);
            }
        }

        /// <summary>Three-dot comparison (merge base of the branches to head) of two local branches.</summary>
        public async Task<BranchComparison> CompareBranches(string repository, string baseBranch, string headBranch)
        {
            RepositoryInfo repo = FindRepository(repository);
            try
            {
                return await _branches.CompareAsync(repo.Path, baseBranch, headBranch, Context.ConnectionAborted);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                throw new HubException(ex.Message);
            }
        }

        /// <summary>The run's repository, source branch (null when unknown), run branch and whether the run branch exists.</summary>
        public async Task<RunBranches> GetRunBranches(string runId)
        {
            ImplementationRun run = GetRun(runId);
            string branch = run.Branch ?? string.Empty;
            RepositoryInfo? repo = _plans.GetRepositories().FirstOrDefault(r =>
                string.Equals(r.Name, run.Repository, StringComparison.OrdinalIgnoreCase));
            bool exists = false;
            if (repo is not null)
            {
                try
                {
                    exists = await _branches.BranchExistsAsync(repo.Path, branch, Context.ConnectionAborted);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
                {
                }
            }

            return new RunBranches(run.Repository, run.SourceBranch, branch, exists);
        }

        private RepositoryInfo FindRepository(string name) =>
            _plans.GetRepositories().FirstOrDefault(repo => string.Equals(repo.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new HubException("Unknown repository.");

        private async Task<string?> TryGetCurrentBranchAsync(string path)
        {
            try
            {
                return await _branches.GetCurrentBranchAsync(path, Context.ConnectionAborted);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }

        public async Task<RunSnapshot> AttachRun(string runId)
        {
            ImplementationRun run = GetRun(runId);
            await Groups.AddToGroupAsync(Context.ConnectionId, $"run:{run.RunId}");
            return run.Snapshot();
        }

        public Task DetachRun(string runId)
        {
            ImplementationRun run = GetRun(runId);
            return Groups.RemoveFromGroupAsync(Context.ConnectionId, $"run:{run.RunId}");
        }

        public void AnswerRunQuestion(string runId, string questionId, string answer) => GetRun(runId).Answer(questionId, answer);

        public void ReviewRun(string runId, bool approved, string? feedback) => GetRun(runId).Review(approved, feedback);

        /// <summary>Starts the run report of a run awaiting final review; Approve and Request changes are rejected until it ends.</summary>
        public void GenerateRunReport(string runId) => GetRun(runId).GenerateReport();

        public Task CancelRun(string runId)
        {
            ImplementationRun run = GetRun(runId);
            return _runs.CancelAsync(run.RunId);
        }

        private ImplementationRun GetRun(string runId) =>
            string.IsNullOrEmpty(runId) ? throw new HubException("Unknown run") : _runs.Get(runId) ?? throw new HubException("Unknown run");

        public async Task StartPlan(PlanSettings settings)
        {
            if (string.IsNullOrWhiteSpace(settings.Description))
            {
                throw new HubException("Describe the feature to plan.");
            }

            string? devFolder = _configuration["DevFolder"];
            string repositoryRoot = settings.RepositoryRoot?.Trim() ?? string.Empty;

            // No repository selected means multi-repository planning across the whole DevFolder.
            bool multiRepository = repositoryRoot.Length == 0;
            if (multiRepository)
            {
                repositoryRoot = devFolder?.Trim() ?? string.Empty;
            }

            if (repositoryRoot.Length == 0 || !Path.IsPathFullyQualified(repositoryRoot) || !Directory.Exists(repositoryRoot))
            {
                throw new HubException($"Repository '{repositoryRoot}' is not the absolute path of an existing directory.");
            }

            ConnectionState state = State;
            await state.StopPlanAsync();
            FeatureRequest request = new()
            {
                Description = settings.Description.Trim(),
                MultiRepository = multiRepository,
                RepositoryRoot = Path.GetFullPath(repositoryRoot),
                Model = settings.Model,
                ReasoningEffort = settings.ReasoningEffort,
            };
            state.Plan = PlanningRun.Start(_planner, request, _hubContext.Clients.Client(Context.ConnectionId), _planningLogger);
        }

        public void AnswerQuestion(string questionId, string answer)
        {
            PlanningRun plan = State.Plan ?? throw new HubException("No plan is in progress.");
            plan.Answer(questionId, answer);
        }

        public void ReviewPlan(bool approved, string? feedback)
        {
            PlanningRun plan = State.Plan ?? throw new HubException("No plan is in progress.");
            plan.Review(approved, feedback);
        }

        public Task CancelPlan()
        {
            return State.StopPlanAsync();
        }

        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            await _connections.RemoveAsync(Context.ConnectionId);
            await base.OnDisconnectedAsync(exception);
        }
    }
}
