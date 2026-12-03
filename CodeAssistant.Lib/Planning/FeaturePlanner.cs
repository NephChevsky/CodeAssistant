using System.Text;
using CodeAssistant.Lib.Agents;
using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using CodeAssistant.Lib.Prompts;
using CodeAssistant.Lib.Rendering;
using CodeAssistant.Lib.Tools;
using LLMLib;
using Microsoft.Extensions.AI;

namespace CodeAssistant.Lib.Planning
{
    /// <summary>
    /// Drives a planning agent through Discovery, Alignment, Design and Refinement in a single LLM session.
    /// A phase ends only when the agent declares it complete (completion tool or submit_plan) and the user agrees.
        /// Approved plans are saved as .plan.md/.plan.json and committed (only those two files) on the checked-out branch; a failed commit is reported on the <see cref="PlanFile"/> and never fails planning.
    /// </summary>
    public sealed class FeaturePlanner : IFeaturePlanner
    {
        private const int MaxSlugLength = 60;
        private const string MarkdownExtension = ".plan.md";
        private const string JsonExtension = ".plan.json";

        private readonly ILLMService _llm;
        private readonly PlannerOptions _options;
        private readonly PromptLibrary _promptLibrary;

        public FeaturePlanner(ILLMService llm, PlannerOptions options, PromptLibrary promptLibrary)
        {
            _llm = llm;
            _options = options;
            _promptLibrary = promptLibrary;
        }

        public async Task<FeaturePlanResult> PlanAsync(FeatureRequest request, IPlanningInteraction interaction, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(request.Description);

            PlannerPrompts plannerPrompts = new(_promptLibrary);
            RepositorySandbox sandbox = new(request.RepositoryRoot ?? _options.RepositoryRoot, _options.ExcludedDirectories);
            bool multiRepository = request.MultiRepository && sandbox.Root is not null;
            PlanningCostTracker tracker = new();
            AgentConversation? conversation = null;
            PlannerInteractionTools interactionTools = new(interaction, sandbox, () => conversation!.Flush(), cancellationToken, multiRepository);
            List<AIFunction> tools =
            [
                .. ReadOnlyRepositoryTools.Create(sandbox, _options, (name, summary) =>
                {
                    conversation!.Flush();
                    interaction.OnToolInvoked(name, summary);
                }),
                .. interactionTools.CreateFunctions(),
            ];

            await using ILLMSession session = await _llm.CreateSessionAsync(new LLMSessionOptions
            {
                SystemMessage = plannerPrompts.SystemMessage(),
                Model = request.Model ?? _options.Model,
                ReasoningEffort = request.ReasoningEffort ?? _options.ReasoningEffort,
                Tools = tools,
            }, cancellationToken);

            conversation = new AgentConversation(session, interaction.OnAssistantMessage, (responseCost, sessionCost) =>
            {
                tracker.Update(sessionCost);
                interaction.OnUsage(responseCost, sessionCost);
            }, interaction.OnReasoning, interaction.OnToolStarted);

            await RunPhaseAsync(conversation, PlanningPhase.Discovery, plannerPrompts.Discovery(request.Description), plannerPrompts, interactionTools, interaction, tracker, cancellationToken);
            await RunPhaseAsync(conversation, PlanningPhase.Alignment, plannerPrompts.Alignment(), plannerPrompts, interactionTools, interaction, tracker, cancellationToken);

            tracker.Phase = PlanningPhase.Design;
            interaction.OnPhaseChanged(PlanningPhase.Design);
            interactionTools.Phase = PlanningPhase.Design;
            List<FeaturePlan> plans = [.. await conversation.AwaitCompletionAsync(plannerPrompts.Design(), interactionTools.TakeSubmittedPlans, plannerPrompts.SubmitReminder(), _options.MaxCompletionReminders, cancellationToken)];

            tracker.Phase = PlanningPhase.Refinement;
            interaction.OnPhaseChanged(PlanningPhase.Refinement);
            interactionTools.Phase = PlanningPhase.Refinement;
            string markdown;
            while (true)
            {
                markdown = string.Join("\n\n---\n\n", plans.Select(FeaturePlanMarkdownRenderer.Render));
                PlanReview review = await interaction.ReviewPlanAsync(plans, markdown, cancellationToken);
                if (review.Approved)
                {
                    break;
                }

                IReadOnlyList<FeaturePlan> revised = await conversation.AwaitCompletionAsync(plannerPrompts.Revision(GetFeedback(review)), interactionTools.TakeSubmittedPlans, plannerPrompts.SubmitReminder(), _options.MaxCompletionReminders, cancellationToken);
                foreach (FeaturePlan plan in revised)
                {
                    int index = plans.FindIndex(p => string.Equals(p.RepositoryRoot, plan.RepositoryRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
                    if (index >= 0)
                    {
                        plans[index] = plan;
                    }
                    else
                    {
                        plans.Add(plan);
                    }
                }
            }

            List<PlanFile> files = [];
            foreach (FeaturePlan plan in plans)
            {
                List<string> others = [.. plans.Where(p => !ReferenceEquals(p, plan)).Select(p => p.RepositoryRoot)];
                plan.Costs = new PlanCostReport { Planning = tracker.Build(request.Model ?? _options.Model, request.ReasoningEffort ?? _options.ReasoningEffort, others, session.SessionId) };
                (string markdownPath, string jsonPath) = GetPlanPaths(_options.GetPlansOutputDirectory(plan.RepositoryRoot), plan.Title, DateTime.Now);
                Directory.CreateDirectory(Path.GetDirectoryName(markdownPath)!);
                await File.WriteAllTextAsync(markdownPath, FeaturePlanMarkdownRenderer.Render(plan), cancellationToken);
                await File.WriteAllTextAsync(jsonPath, FeaturePlanJson.Serialize(plan), cancellationToken);
                (string? hash, string? error) = await CommitPlanAsync(plan, markdownPath, jsonPath, cancellationToken);
                files.Add(new PlanFile(plan, markdownPath, jsonPath, hash, error));
            }

            interaction.OnPhaseChanged(PlanningPhase.Completed);
            return new FeaturePlanResult(files, session.SessionId);
        }

        /// <summary>
        /// Commits exactly the two plan files on the branch checked out in the enclosing git repository (other changes are untouched).
        /// Never throws for git problems: returns the short hash, or an error explaining why nothing was committed.
        /// </summary>
        private async Task<(string? Hash, string? Error)> CommitPlanAsync(FeaturePlan plan, string markdownPath, string jsonPath, CancellationToken cancellationToken)
        {
            string plansDirectory = Path.GetDirectoryName(markdownPath)!;
            string? root = GitRepository.FindRoot(plansDirectory);
            if (root is null)
            {
                return (null, $"Not committed: '{plansDirectory}' is not inside a git repository.");
            }

            try
            {
                GitClient git = new(_options.GitEnvironment);
                string? branch = await git.GetCurrentBranchAsync(root);
                if (branch is null)
                {
                    return (null, $"Not committed: no branch is checked out in '{root}' (detached HEAD).");
                }

                string markdownRelative = Path.GetRelativePath(root, markdownPath).Replace('\\', '/');
                string jsonRelative = Path.GetRelativePath(root, jsonPath).Replace('\\', '/');
                cancellationToken.ThrowIfCancellationRequested();
                string? hash = await git.CommitAsync(root, [markdownRelative, jsonRelative], $"Add plan: {plan.Title}");
                return hash is null
                    ? (null, "Not committed: git found no changes to commit (are the plan files ignored?).")
                    : (hash, null);
            }
            catch (GitException ex)
            {
                return (null, $"Not committed: {ex.Message} {ex.Output.Trim()}".Trim());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return (null, "Not committed: " + ex.Message);
            }
        }

        /// <summary>Builds unique <c>yyyyMMdd-slug.plan.md</c> / <c>.plan.json</c> paths that are guaranteed to be directly inside <paramref name="outputDirectory"/>.</summary>
        internal static (string MarkdownPath, string JsonPath) GetPlanPaths(string outputDirectory, string title, DateTime date)
        {
            string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputDirectory));
            string baseName = $"{date:yyyyMMdd}-{Slugify(title)}";
            string basePath = Path.Combine(directory, baseName);
            for (int i = 2; File.Exists(basePath + MarkdownExtension) || File.Exists(basePath + JsonExtension); i++)
            {
                basePath = Path.Combine(directory, $"{baseName}-{i}");
            }

            string fullBasePath = Path.GetFullPath(basePath);
            if (!string.Equals(Path.GetDirectoryName(fullBasePath), directory, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Plan path '{fullBasePath}' escapes the output directory.");
            }

            return (fullBasePath + MarkdownExtension, fullBasePath + JsonExtension);
        }

        /// <summary>Lowercase ASCII letters and digits separated by single dashes; "plan" when nothing remains.</summary>
        internal static string Slugify(string title)
        {
            StringBuilder slug = new();
            foreach (char c in title.ToLowerInvariant())
            {
                if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
                {
                    slug.Append(c);
                }
                else if (slug.Length > 0 && slug[^1] != '-')
                {
                    slug.Append('-');
                }

                if (slug.Length >= MaxSlugLength)
                {
                    break;
                }
            }

            string result = slug.ToString().Trim('-');
            return result.Length == 0 ? "plan" : result;
        }

        /// <summary>Runs a reviewed phase: the agent works until it declares the phase complete, then the user approves or sends it back with feedback.</summary>
        private async Task RunPhaseAsync(AgentConversation conversation, PlanningPhase phase, string prompt, PlannerPrompts plannerPrompts, PlannerInteractionTools interactionTools, IPlanningInteraction interaction, PlanningCostTracker tracker, CancellationToken cancellationToken)
        {
            tracker.Phase = phase;
            interaction.OnPhaseChanged(phase);
            interactionTools.Phase = phase;
            string reminder = plannerPrompts.CompletionReminder(phase);
            while (true)
            {
                string summary = await conversation.AwaitCompletionAsync(prompt, interactionTools.TakePhaseSummary, reminder, _options.MaxCompletionReminders, cancellationToken);
                PlanReview review = await interaction.ReviewPhaseAsync(phase, summary, cancellationToken);
                if (review.Approved)
                {
                    return;
                }

                prompt = plannerPrompts.PhaseFeedback(phase, GetFeedback(review));
            }
        }

        private static string GetFeedback(PlanReview review)
        {
            return string.IsNullOrWhiteSpace(review.Feedback) ? "Improve it." : review.Feedback;
        }

    }
}
