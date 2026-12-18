using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAssistant.Lib;
using CodeAssistant.Lib.Prompts;
using CodeAssistant.WebApp.Hubs;
using CodeAssistant.WebApp.Services;
using CopilotLib;

namespace CodeAssistant.WebApp
{
    public static class Program
    {
        public static void Main(string[] args)
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

            // User secrets (Development only) or the ConnectionStrings__Copilot environment variable.
            if (string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("Copilot")))
            {
                throw new InvalidOperationException(
                    "No GitHub token configured. Set the ConnectionStrings__Copilot environment variable, or in Development run: " +
                    "dotnet user-secrets set ConnectionStrings:Copilot \"YOUR_TOKEN\" --project CodeAssistant.WebApp");
            }

            builder.Services.AddCopilotLib();
            builder.Services.AddCodeAssistantLib(configureImplementation: options =>
            {
                string? worktreesRoot = builder.Configuration["Implementation:WorktreesRoot"];
                if (!string.IsNullOrWhiteSpace(worktreesRoot)) options.WorktreesRoot = worktreesRoot;

                string? devFolder = builder.Configuration["DevFolder"];
                if (!string.IsNullOrWhiteSpace(devFolder)) options.CodeAssistantRepositoryPath = Path.Combine(devFolder.Trim(), "CodeAssistant");

                options.McpServers = McpServerConfiguration.Read(builder.Configuration);
            });
            builder.Services.AddSingleton<AssistantConnections>();
            builder.Services.AddSingleton<PlanLibrary>();
            builder.Services.AddSingleton<ImplementationRegistry>();
            builder.Services.AddSignalR(options => options.EnableDetailedErrors = true)
                .AddJsonProtocol(options => options.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));

            WebApplication app = builder.Build();
            app.Services.GetRequiredService<PromptLibrary>().Extract();

            // Local-only app without authentication: reject requests made by other sites, including WebSocket upgrades that CORS does not cover.
            app.Use(async (HttpContext context, RequestDelegate next) =>
            {
                string? origin = context.Request.Headers.Origin;
                if (!string.IsNullOrEmpty(origin) && !(Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri) && uri.IsLoopback))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                await next(context);
            });

            app.UseDefaultFiles();
            app.UseStaticFiles();
            app.MapHub<AssistantHub>("/hubs/assistant");
            app.MapFallbackToFile("index.html");

            app.Run();
        }
    }
}
