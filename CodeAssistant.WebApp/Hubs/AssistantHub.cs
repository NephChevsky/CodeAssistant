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
    /// PlanUsage events report current turn and session costs until PlanCompleted, PlanFailed or PlanCancelled.
    /// Plans browser: <see cref="ListPlans"/> then <see cref="GetPlan"/> read the plans saved in the DevFolder repositories.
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

        public AssistantHub(ILLMService llm, PromptLibrary prompts, IFeaturePlanner planner, AssistantConnections connections, IHubContext<AssistantHub> hubContext, ILogger<PlanningRun> planningLogger, IConfiguration configuration, PlanLibrary plans)
        {
            _llm = llm;
            _prompts = prompts;
            _planner = planner;
            _connections = connections;
            _hubContext = hubContext;
            _planningLogger = planningLogger;
            _configuration = configuration;
            _plans = plans;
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
