using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Prompts;
using CodeAssistant.Lib.Tools;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public sealed class PromptLibraryTests : IDisposable
    {
        private const string ResourcePrefix = "CodeAssistant.Lib.Prompts.";
        private const string ManifestName = ".prompts-manifest.json";
        private readonly string _root = Path.Combine(Path.GetTempPath(), "PromptLibraryTests-" + Guid.NewGuid().ToString("N"));

        public PromptLibraryTests()
        {
            Directory.CreateDirectory(_root);
        }

        public void Dispose()
        {
            Directory.Delete(_root, recursive: true);
        }

        [Fact]
        public void Extract_RealResources_MatchesPromptNamesAndWritesContentAndHashes()
        {
            string directory = Path.Combine(_root, "missing");
            Assembly assembly = typeof(PromptLibrary).Assembly;
            string[] resourceNames = assembly.GetManifestResourceNames()
                .Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal))
                .OrderBy(name => name, StringComparer.Ordinal).ToArray();
            string[] promptNames = typeof(PromptNames).GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(field => field.IsLiteral && field.FieldType == typeof(string))
                .Select(field => (string)field.GetRawConstantValue()!)
                .OrderBy(name => name, StringComparer.Ordinal).ToArray();
            Assert.Equal(23, promptNames.Length);
            Assert.Equal(promptNames, resourceNames.Select(name => name[ResourcePrefix.Length..]).ToArray());
            Assert.False(Directory.Exists(directory));

            PromptLibrary library = new(directory);
            library.Extract();

            Assert.Equal(directory, library.Directory);
            string[] fileNames = Directory.GetFiles(directory).Select(Path.GetFileName).OrderBy(name => name, StringComparer.Ordinal).ToArray()!;
            Assert.Equal(promptNames.Append(ManifestName).OrderBy(name => name, StringComparer.Ordinal).ToArray(), fileNames);
            Dictionary<string, string> manifest = ReadManifest(directory);
            Assert.Equal(promptNames, manifest.Keys.OrderBy(name => name, StringComparer.Ordinal).ToArray());
            foreach (string resourceName in resourceNames)
            {
                string name = resourceName[ResourcePrefix.Length..];
                using Stream resource = assembly.GetManifestResourceStream(resourceName)!;
                using MemoryStream bytes = new();
                resource.CopyTo(bytes);
                byte[] embedded = bytes.ToArray();
                Assert.Equal(embedded, File.ReadAllBytes(Path.Combine(directory, name)));
                Assert.Equal(Convert.ToHexString(SHA256.HashData(embedded)), manifest[name]);
            }
        }

        [Fact]
        public void ImplementationTemplates_RenderAllValuesAndToolNames()
        {
            ImplementationPrompts prompts = new(new PromptLibrary(_root));
            Dictionary<string, string> rendered = new()
            {
                [PromptNames.ImplementationOrchestratorSystem] = prompts.OrchestratorSystem(),
                [PromptNames.ImplementationOrchestratorStart] = prompts.OrchestratorStart("title-value", "repo-value", "worktree-value", "json-value", "resume-value"),
                [PromptNames.ImplementationOrchestratorReminder] = prompts.OrchestratorReminder(),
                [PromptNames.ImplementationOrchestratorFinalFeedback] = prompts.OrchestratorFinalFeedback("feedback-value"),
                [PromptNames.ImplementationImplementerSystem] = prompts.ImplementerSystem(),
                [PromptNames.ImplementationImplementerTask] = prompts.ImplementerTask("task-value", "criteria-value", "context-value", "previous-value", "instructions-value"),
                [PromptNames.ImplementationImplementerReminder] = prompts.ImplementerReminder(),
                [PromptNames.ImplementationReviewerSystem] = prompts.ReviewerSystem(),
                [PromptNames.ImplementationReviewerTask] = prompts.ReviewerTask("task-value", "criteria-value", "report-value", "diff-value"),
                [PromptNames.ImplementationReviewerReminder] = prompts.ReviewerReminder(),
                [PromptNames.ImplementationReporterSystem] = prompts.ReporterSystem(),
                [PromptNames.ImplementationReporterTask] = prompts.ReporterTask("title-value", "repo-value", "json-value", "summary-value", "stat-value", "roots-value", "sessions-value"),
                [PromptNames.ImplementationReporterReminder] = prompts.ReporterReminder(),
            };
            Dictionary<string, string> substitutions = new()
            {
                ["planTitle"] = "title-value", ["repositoryName"] = "repo-value", ["worktreePath"] = "worktree-value",
                ["planJson"] = "json-value", ["resumeNote"] = "resume-value", ["feedback"] = "feedback-value",
                ["taskDetails"] = "task-value", ["acceptanceCriteria"] = "criteria-value", ["planContext"] = "context-value",
                ["previousReview"] = "previous-value", ["instructions"] = "instructions-value", ["implementerReport"] = "report-value", ["diff"] = "diff-value",
                ["write_file"] = WritableRepositoryTools.WriteFileName, ["edit_file"] = WritableRepositoryTools.EditFileName,
                ["delete_file"] = WritableRepositoryTools.DeleteFileName, ["run_command"] = WritableRepositoryTools.RunCommandName,
                ["git_diff"] = WritableRepositoryTools.GitDiffName, ["spawn_implementer"] = OrchestratorTools.SpawnImplementerName,
                ["spawn_reviewer"] = OrchestratorTools.SpawnReviewerName, ["skip_task"] = OrchestratorTools.SkipTaskName,
                ["stop_run"] = OrchestratorTools.StopRunName, ["complete_run"] = OrchestratorTools.CompleteRunName,
                ["ask_user"] = PlannerInteractionTools.AskUserName, ["complete_task"] = ImplementerTools.CompleteTaskName,
                ["submit_review"] = ReviewerTools.SubmitReviewName, ["submit_report"] = ReporterTools.SubmitReportName,
                ["runSummary"] = "summary-value", ["diffStat"] = "stat-value", ["roots"] = "roots-value", ["sessions"] = "sessions-value",
                ["read_file"] = ReadOnlyRepositoryTools.ReadFileName, ["list_dir"] = ReadOnlyRepositoryTools.ListDirName,
                ["grep_search"] = ReadOnlyRepositoryTools.GrepSearchName, ["file_search"] = ReadOnlyRepositoryTools.FileSearchName,
            };
            Assembly assembly = typeof(PromptLibrary).Assembly;
            string[] resourceNames = assembly.GetManifestResourceNames()
                .Where(name => name.StartsWith(ResourcePrefix + "Implementation.", StringComparison.Ordinal))
                .Select(name => name[ResourcePrefix.Length..]).OrderBy(name => name, StringComparer.Ordinal).ToArray();
            Assert.Equal(13, resourceNames.Length);
            Assert.Equal(resourceNames, rendered.Keys.OrderBy(name => name, StringComparer.Ordinal));
            foreach (string name in resourceNames)
            {
                using StreamReader reader = new(assembly.GetManifestResourceStream(ResourcePrefix + name)!);
                string expected = reader.ReadToEnd().TrimEnd();
                foreach (var substitution in substitutions)
                    expected = expected.Replace("{{" + substitution.Key + "}}", substitution.Value, StringComparison.Ordinal);
                Assert.DoesNotContain("{{", expected);
                Assert.DoesNotContain("{{", rendered[name]);
                Assert.Equal(expected, rendered[name]);
            }
        }

        [Fact]
        public void ImplementationSystemPrompt_DescribesCentralPlanStorage()
        {
            ImplementationPrompts prompts = new(new PromptLibrary(_root));

            string prompt = prompts.ImplementerSystem();

            Assert.Contains("Approved plan files are stored centrally, outside this task worktree.", prompt);
            Assert.Contains("Do not create or modify a Plans/ directory in the task worktree.", prompt);
            Assert.DoesNotContain("Plans/ is read-only", prompt);
        }

        [Fact]
        public void Render_ReadsEachDiskEditWithoutCaching()
        {
            const string name = "sample.md";
            Dictionary<string, string> templates = new() { [name] = "embedded" };
            PromptLibrary library = new(_root, templates);
            library.Extract();
            string path = Path.Combine(_root, name);
            Assert.Equal("embedded", File.ReadAllText(path));
            File.WriteAllText(path, "first edit");
            Assert.Equal("first edit", library.Render(name));
            File.WriteAllText(path, "second edit");
            Assert.Equal("second edit", library.Render(name));
        }

        [Fact]
        public void Extract_UpdatesOnlyTrackedUnmodifiedOrMissingFiles()
        {
            const string unchanged = "unchanged.md";
            const string modified = "modified.md";
            const string deleted = "deleted.md";
            const string untracked = "untracked.md";
            Dictionary<string, string> v1 = new()
            {
                [unchanged] = "unchanged v1", [modified] = "modified v1",
                [deleted] = "deleted v1", [untracked] = "untracked v1"
            };
            Dictionary<string, string> v2 = new()
            {
                [unchanged] = "unchanged v2", [modified] = "modified v2",
                [deleted] = "deleted v2", [untracked] = "untracked v2"
            };
            File.WriteAllText(Path.Combine(_root, untracked), "existing user file");
            new PromptLibrary(_root, v1).Extract();
            Dictionary<string, string> initialManifest = ReadManifest(_root);
            Assert.Equal(3, initialManifest.Count);
            Assert.DoesNotContain(untracked, initialManifest.Keys);
            Assert.Equal(v1[unchanged], File.ReadAllText(Path.Combine(_root, unchanged)));
            Assert.Equal(v1[modified], File.ReadAllText(Path.Combine(_root, modified)));
            Assert.Equal(v1[deleted], File.ReadAllText(Path.Combine(_root, deleted)));
            Assert.Equal("existing user file", File.ReadAllText(Path.Combine(_root, untracked)));
            File.WriteAllText(Path.Combine(_root, modified), "user modification");
            File.Delete(Path.Combine(_root, deleted));
            Assert.False(File.Exists(Path.Combine(_root, deleted)));

            new PromptLibrary(_root, v2).Extract();

            Assert.NotEqual(v1[unchanged], v2[unchanged]);
            Assert.Equal(v2[unchanged], File.ReadAllText(Path.Combine(_root, unchanged)));
            Assert.Equal("user modification", File.ReadAllText(Path.Combine(_root, modified)));
            Assert.Equal(v2[deleted], File.ReadAllText(Path.Combine(_root, deleted)));
            Assert.Equal("existing user file", File.ReadAllText(Path.Combine(_root, untracked)));
            Dictionary<string, string> manifest = ReadManifest(_root);
            Assert.Equal(3, manifest.Count);
            Assert.DoesNotContain(untracked, manifest.Keys);
            Assert.Equal(Hash(v2[unchanged]), manifest[unchanged]);
            Assert.Equal(Hash(v1[modified]), manifest[modified]);
            Assert.Equal(Hash(v2[deleted]), manifest[deleted]);
            Assert.NotEqual(initialManifest[unchanged], manifest[unchanged]);
        }

        [Fact]
        public void Extract_CorruptManifestKeepsModifiedFile()
        {
            const string name = "sample.md";
            Dictionary<string, string> v1 = new() { [name] = "original v1" };
            Dictionary<string, string> v2 = new() { [name] = "new v2" };
            new PromptLibrary(_root, v1).Extract();
            Assert.Equal("original v1", File.ReadAllText(Path.Combine(_root, name)));
            File.WriteAllText(Path.Combine(_root, name), "user modification");
            File.WriteAllText(Path.Combine(_root, ManifestName), "{ corrupt json");
            CapturingLogger logger = new();

            new PromptLibrary(_root, v2, logger).Extract();

            Assert.Equal("user modification", File.ReadAllText(Path.Combine(_root, name)));
            Assert.DoesNotContain(name, ReadManifest(_root).Keys);
            LogEntry warning = Assert.Single(logger.Entries);
            Assert.Equal(LogLevel.Warning, warning.Level);
            Assert.Contains(ManifestName, warning.Message);
        }

        [Theory]
        [InlineData("")]
        [InlineData("custom {{unknownToken}}")]
        public void Render_InvalidOverrideFallsBackAndLogsOneNamedWarning(string diskContent)
        {
            const string name = "sample.md";
            Dictionary<string, string> templates = new() { [name] = "embedded {{value}}" };
            CapturingLogger logger = new();
            PromptLibrary library = new(_root, templates, logger);
            File.WriteAllText(Path.Combine(_root, name), diskContent);
            Assert.Equal(diskContent, File.ReadAllText(Path.Combine(_root, name)));

            string result = library.Render(name, new Dictionary<string, string> { ["value"] = "rendered" });

            Assert.Equal("embedded rendered", result);
            LogEntry warning = Assert.Single(logger.Entries);
            Assert.Equal(LogLevel.Warning, warning.Level);
            Assert.Contains(name, warning.Message);
            if (diskContent.Length > 0)
            {
                Assert.Contains("unknownToken", warning.Message);
            }
        }

        [Fact]
        public void Render_DiscoveryInsertsTokenLikeValueLiterally()
        {
            PromptLibrary library = new(Path.Combine(_root, "missing"));
            Dictionary<string, string> values = new()
            {
                ["featureDescription"] = "Description containing {{phase}} literally",
                ["phase"] = "SHOULD NOT BE SUBSTITUTED"
            };

            string result = library.Render(PromptNames.PlannerDiscovery, values);

            Assert.Contains("Description containing {{phase}} literally", result);
            Assert.DoesNotContain("SHOULD NOT BE SUBSTITUTED", result);
        }

        [Fact]
        public void Extract_DirectoryIsAFile_LogsWarningAndRenderUsesEmbeddedTemplates()
        {
            string path = Path.Combine(_root, "not-a-directory");
            File.WriteAllText(path, "existing file");
            Dictionary<string, string> templates = new() { ["one.md"] = "embedded one", ["two.md"] = "embedded {{value}}" };
            CapturingLogger logger = new();
            PromptLibrary library = new(path, templates, logger);

            library.Extract();

            Assert.Equal("existing file", File.ReadAllText(path));
            Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains(path, StringComparison.Ordinal));
            Assert.Equal("embedded one", library.Render("one.md"));
            Assert.Equal("embedded rendered", library.Render("two.md", new Dictionary<string, string> { ["value"] = "rendered" }));
        }

        private static Dictionary<string, string> ReadManifest(string directory)
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(directory, ManifestName)))!;
        }

        private static string Hash(string content)
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        }

        private sealed record LogEntry(LogLevel Level, string Message);

        private sealed class CapturingLogger : ILogger<PromptLibrary>
        {
            public List<LogEntry> Entries { get; } = [];

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                Entries.Add(new LogEntry(logLevel, formatter(state, exception)));
            }
        }
    }
}
