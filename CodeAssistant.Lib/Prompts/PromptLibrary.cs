using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeAssistant.Lib.Tools;
using Microsoft.Extensions.Logging;

namespace CodeAssistant.Lib.Prompts
{
    /// <summary>Extracts bundled prompts without overwriting user modifications.</summary>
    public sealed class PromptLibrary
    {
        private const string ResourcePrefix = "CodeAssistant.Lib.Prompts.";
        private const string ManifestName = ".prompts-manifest.json";
        private static readonly UTF8Encoding Utf8 = new(false);
        private static readonly Regex TokenPattern = new(@"\{\{(\w+)\}\}", RegexOptions.CultureInvariant);
        private readonly IReadOnlyDictionary<string, string> embeddedTemplates;
        private readonly ILogger<PromptLibrary>? logger;

        public static string DefaultDirectory => Path.Combine(AppContext.BaseDirectory, "Prompts");

        public PromptLibrary(string directory, ILogger<PromptLibrary>? logger = null)
            : this(directory, LoadEmbeddedTemplates(), logger)
        {
        }

        internal PromptLibrary(string directory, IReadOnlyDictionary<string, string> embeddedTemplates, ILogger<PromptLibrary>? logger = null)
        {
            Directory = directory;
            this.embeddedTemplates = embeddedTemplates;
            this.logger = logger;
        }

        public string Directory { get; }

        /// <summary>Creates missing templates and updates only files last written by the application.</summary>
        public void Extract()
        {
            try
            {
                System.IO.Directory.CreateDirectory(Directory);
                string manifestPath = Path.Combine(Directory, ManifestName);
                Dictionary<string, string> manifest = ReadManifest(manifestPath);
                foreach (KeyValuePair<string, string> template in embeddedTemplates)
                {
                    try
                    {
                        string path = Path.Combine(Directory, template.Key);
                        byte[] embeddedBytes = Utf8.GetBytes(template.Value);
                        string embeddedHash = Hash(embeddedBytes);
                        byte[]? currentBytes;
                        try
                        {
                            currentBytes = File.ReadAllBytes(path);
                        }
                        catch (FileNotFoundException)
                        {
                            currentBytes = null;
                        }
                        catch (DirectoryNotFoundException)
                        {
                            currentBytes = null;
                        }

                        if (currentBytes == null)
                        {
                            File.WriteAllBytes(path, embeddedBytes);
                            manifest[template.Key] = embeddedHash;
                        }
                        else
                        {
                            string currentHash = Hash(currentBytes);
                            if (string.Equals(currentHash, embeddedHash, StringComparison.OrdinalIgnoreCase))
                            {
                                manifest[template.Key] = embeddedHash;
                            }
                            else if (manifest.TryGetValue(template.Key, out string? previousHash) &&
                                     string.Equals(currentHash, previousHash, StringComparison.OrdinalIgnoreCase))
                            {
                                File.WriteAllBytes(path, embeddedBytes);
                                manifest[template.Key] = embeddedHash;
                            }
                        }
                    }
                    catch (Exception ex) when (IsFileError(ex))
                    {
                        logger?.LogWarning(ex, "Could not extract prompt {PromptName}.", template.Key);
                    }
                }

                File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, PromptManifestJsonContext.Default.DictionaryStringString), Utf8);
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                logger?.LogWarning(ex, "Could not extract prompts into {PromptDirectory}.", Directory);
            }
        }

        /// <summary>Renders a fresh disk override, falling back to the bundled template when needed.</summary>
        public string Render(string name, IReadOnlyDictionary<string, string>? values = null)
        {
            if (!embeddedTemplates.TryGetValue(name, out string? embedded))
            {
                throw new InvalidOperationException($"Unknown prompt template '{name}'.");
            }

            Dictionary<string, string> substitutions = new(StringComparer.Ordinal)
            {
                [ReadOnlyRepositoryTools.ListDirName] = ReadOnlyRepositoryTools.ListDirName,
                [ReadOnlyRepositoryTools.ReadFileName] = ReadOnlyRepositoryTools.ReadFileName,
                [ReadOnlyRepositoryTools.GrepSearchName] = ReadOnlyRepositoryTools.GrepSearchName,
                [ReadOnlyRepositoryTools.FileSearchName] = ReadOnlyRepositoryTools.FileSearchName,
                [PlannerInteractionTools.AskUserName] = PlannerInteractionTools.AskUserName,
                [PlannerInteractionTools.CompleteDiscoveryName] = PlannerInteractionTools.CompleteDiscoveryName,
                [PlannerInteractionTools.CompleteAlignmentName] = PlannerInteractionTools.CompleteAlignmentName,
                [PlannerInteractionTools.SubmitPlanName] = PlannerInteractionTools.SubmitPlanName,
                [WritableRepositoryTools.WriteFileName] = WritableRepositoryTools.WriteFileName,
                [WritableRepositoryTools.EditFileName] = WritableRepositoryTools.EditFileName,
                [WritableRepositoryTools.DeleteFileName] = WritableRepositoryTools.DeleteFileName,
                [WritableRepositoryTools.RunCommandName] = WritableRepositoryTools.RunCommandName,
                [WritableRepositoryTools.GitDiffName] = WritableRepositoryTools.GitDiffName,
                [OrchestratorTools.SpawnImplementerName] = OrchestratorTools.SpawnImplementerName,
                [OrchestratorTools.SpawnReviewerName] = OrchestratorTools.SpawnReviewerName,
                [OrchestratorTools.SkipTaskName] = OrchestratorTools.SkipTaskName,
                [OrchestratorTools.StopRunName] = OrchestratorTools.StopRunName,
                [OrchestratorTools.CompleteRunName] = OrchestratorTools.CompleteRunName,
                [ImplementerTools.CompleteTaskName] = ImplementerTools.CompleteTaskName,
                [ReviewerTools.SubmitReviewName] = ReviewerTools.SubmitReviewName,
                [ReporterTools.SubmitReportName] = ReporterTools.SubmitReportName
            };
            if (values != null)
            {
                foreach (KeyValuePair<string, string> value in values)
                {
                    substitutions[value.Key] = value.Value;
                }
            }

            string? embeddedUnknown = FindUnknownToken(embedded, substitutions);
            if (embeddedUnknown != null)
            {
                throw new InvalidOperationException($"Embedded prompt '{name}' contains unknown placeholder '{{{{{embeddedUnknown}}}}}'.");
            }

            string text = embedded;
            try
            {
                string diskText = File.ReadAllText(Path.Combine(Directory, name), Utf8);
                if (string.IsNullOrWhiteSpace(diskText))
                {
                    logger?.LogWarning("Prompt {PromptName} is empty or whitespace; using embedded template.", name);
                }
                else
                {
                    string? unknown = FindUnknownToken(diskText, substitutions);
                    if (unknown != null)
                    {
                        logger?.LogWarning("Prompt {PromptName} contains unknown placeholder {Placeholder}; using embedded template.", name, unknown);
                    }
                    else
                    {
                        text = diskText;
                    }
                }
            }
            catch (FileNotFoundException)
            {
                // A missing override is normal before extraction.
            }
            catch (DirectoryNotFoundException)
            {
                // A missing directory is normal before extraction.
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                logger?.LogWarning(ex, "Could not read prompt {PromptName}; using embedded template.", name);
            }

            return TokenPattern.Replace(text.TrimEnd(), match => substitutions[match.Groups[1].Value]);
        }

        private static string? FindUnknownToken(string text, IReadOnlyDictionary<string, string> substitutions)
        {
            foreach (Match match in TokenPattern.Matches(text))
            {
                string token = match.Groups[1].Value;
                if (!substitutions.ContainsKey(token))
                {
                    return token;
                }
            }
            return null;
        }
        private Dictionary<string, string> ReadManifest(string path)
        {
            try
            {
                string json = File.ReadAllText(path, Utf8);
                Dictionary<string, string>? manifest = JsonSerializer.Deserialize(json, PromptManifestJsonContext.Default.DictionaryStringString);
                if (manifest == null)
                {
                    logger?.LogWarning("Prompt manifest {ManifestPath} is corrupt.", path);
                    return [];
                }
                return manifest;
            }
            catch (FileNotFoundException)
            {
                return [];
            }
            catch (DirectoryNotFoundException)
            {
                return [];
            }
            catch (JsonException ex)
            {
                logger?.LogWarning(ex, "Prompt manifest {ManifestPath} is corrupt.", path);
                return [];
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                logger?.LogWarning(ex, "Could not read prompt manifest {ManifestPath}.", path);
                return [];
            }
        }

        private static bool IsFileError(Exception ex) =>
            ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException;

        private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

        private static IReadOnlyDictionary<string, string> LoadEmbeddedTemplates()
        {
            Dictionary<string, string> templates = [];
            System.Reflection.Assembly assembly = typeof(PromptLibrary).Assembly;
            foreach (string resourceName in assembly.GetManifestResourceNames())
            {
                if (resourceName.StartsWith(ResourcePrefix, StringComparison.Ordinal))
                {
                    using Stream stream = assembly.GetManifestResourceStream(resourceName)!;
                    using StreamReader reader = new(stream, Utf8);
                    templates.Add(resourceName[ResourcePrefix.Length..], reader.ReadToEnd());
                }
            }
            return templates;
        }
    }
}