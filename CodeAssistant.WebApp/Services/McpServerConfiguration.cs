using CodeAssistant.Lib.Implementation;

namespace CodeAssistant.WebApp.Services
{
    internal static class McpServerConfiguration
    {
        public const string SectionName = "Implementation:McpServers";

        public static List<McpServerOptions> Read(IConfiguration configuration)
        {
            try
            {
                IConfigurationSection section = configuration.GetSection(SectionName);
                List<McpServerOptions> servers = section.Get<List<McpServerOptions>>() ?? [];

                // The binder silently drops list items and elements it cannot convert (e.g. an unknown role or type), so compare against the raw entries.
                IConfigurationSection[] entries = section.GetChildren().ToArray();
                if (entries.Length != servers.Count)
                {
                    throw new InvalidOperationException("an entry could not be bound (check role and type values).");
                }

                for (int i = 0; i < entries.Length; i++)
                {
                    string name = entries[i]["Name"] ?? $"#{i}";
                    if (entries[i].GetSection("Roles").GetChildren().Count() != servers[i].Roles.Count)
                    {
                        throw new InvalidOperationException($"entry '{name}' has an unknown role.");
                    }
                }

                return servers;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Invalid {SectionName} configuration: {ex.Message}", ex);
            }
        }
    }
}
