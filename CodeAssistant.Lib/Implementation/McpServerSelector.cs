using LLMLib;

namespace CodeAssistant.Lib.Implementation
{
    internal static class McpServerSelector
    {
        public static void Validate(IEnumerable<McpServerOptions> servers)
        {
            HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
            int index = 0;
            foreach (McpServerOptions server in servers)
            {
                string label = string.IsNullOrWhiteSpace(server.Name) ? $"#{index}" : $"'{server.Name}'";
                index++;

                if (string.IsNullOrWhiteSpace(server.Name))
                    throw Invalid(label, "Name is blank.");
                if (!server.Name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_'))
                    throw Invalid(label, "Name may only contain letters, digits, '-' and '_'.");
                if (!names.Add(server.Name))
                    throw Invalid(label, "Name is duplicated.");
                if (server.Repositories is null || server.Repositories.Count == 0)
                    throw Invalid(label, "Repositories is empty.");
                if (server.Repositories.Any(string.IsNullOrWhiteSpace))
                    throw Invalid(label, "Repositories contains a blank entry.");
                if (server.Roles is null || server.Roles.Count == 0)
                    throw Invalid(label, "Roles is empty.");
                if (server.Roles.Any(r => !Enum.IsDefined(r)))
                    throw Invalid(label, "Roles contains an unknown role.");
                if (!Enum.IsDefined(server.Type))
                    throw Invalid(label, "Type is unknown.");

                if (server.Type == LLMMcpServerType.Local)
                {
                    if (string.IsNullOrWhiteSpace(server.Command))
                        throw Invalid(label, "Command is required for a Local server.");
                }
                else if (!Uri.TryCreate(server.Url, UriKind.Absolute, out Uri? uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    throw Invalid(label, $"Url must be an absolute http or https URL for a {server.Type} server.");
                }
            }
        }

        public static IReadOnlyList<LLMMcpServer>? Select(IEnumerable<McpServerOptions> servers, string repositoryName, AgentRole role)
        {
            List<LLMMcpServer> result = servers
                .Where(s => s.Roles.Contains(role)
                    && s.Repositories.Any(r => r == "*" || string.Equals(r, repositoryName, StringComparison.OrdinalIgnoreCase)))
                .Select(s => new LLMMcpServer
                {
                    Name = s.Name,
                    Type = s.Type,
                    Command = s.Command,
                    Args = s.Args,
                    Env = s.Env,
                    WorkingDirectory = s.WorkingDirectory,
                    Url = s.Url,
                    Headers = s.Headers,
                    Timeout = s.Timeout,
                })
                .ToList();
            return result.Count == 0 ? null : result;
        }

        private static InvalidOperationException Invalid(string label, string problem)
            => new($"Invalid Implementation:McpServers entry {label}: {problem}");
    }
}
