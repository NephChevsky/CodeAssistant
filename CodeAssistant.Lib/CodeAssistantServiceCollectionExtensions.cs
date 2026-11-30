using CodeAssistant.Lib.Planning;
using CodeAssistant.Lib.Prompts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodeAssistant.Lib
{
    public static class CodeAssistantServiceCollectionExtensions
    {
        /// <summary>Registers <see cref="IFeaturePlanner"/> and <see cref="PromptLibrary"/>. An <c>LLMLib.ILLMService</c> must be registered separately.</summary>
        public static IServiceCollection AddCodeAssistantLib(this IServiceCollection services, Action<PlannerOptions>? configure = null)
        {
            PlannerOptions options = new();
            configure?.Invoke(options);
            services.AddSingleton(options);
            services.AddSingleton(sp => new PromptLibrary(PromptLibrary.DefaultDirectory, sp.GetService<ILogger<PromptLibrary>>()));
            services.AddSingleton<IFeaturePlanner, FeaturePlanner>();
            return services;
        }
    }
}
