using System.Collections.Concurrent;
using System.Diagnostics;
using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;

namespace CodeAssistant.WebApp.Tests;

internal sealed class ImplementationGitFixture : IDisposable
{
    private const string TemplatePrefix = "ImplementationTemplates-";
    private static readonly string TemplateRoot = Path.Combine(Path.GetTempPath(), TemplatePrefix + Guid.NewGuid().ToString("N"));
    private static readonly string EmptyDirectory = Path.Combine(TemplateRoot, "empty");
    private static readonly IReadOnlyDictionary<string, string> Environment = new Dictionary<string, string>
    {
        ["GIT_CONFIG_NOSYSTEM"] = "1",
        ["GIT_CONFIG_GLOBAL"] = Path.Combine(TemplateRoot, "no-global-config"),
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["LC_ALL"] = "C",
    };
    private static readonly ConcurrentDictionary<string, Lazy<string>> Templates = new();
    private static readonly FileStream TemplateLock;
    private static int _templateCount;

    static ImplementationGitFixture()
    {
        SweepStaleTemplateRoots();
        // The lock exists before the root and is held for the whole run, so a concurrent sweep never deletes a live root.
        TemplateLock = OpenLock(TemplateRoot + ".lock", FileMode.CreateNew);
        Directory.CreateDirectory(EmptyDirectory);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteTemplates();
    }

    private readonly string _parent = Path.Combine(Path.GetTempPath(), "ImplementationTests-" + Guid.NewGuid().ToString("N"));
    public string Root { get; }
    public ImplementationOptions Options { get; }
    public ImplementationRequest Request { get; }
    public IReadOnlyDictionary<string, string> GitEnvironment => Environment;

    public ImplementationGitFixture(params PlanTask[] tasks) : this(true, tasks) { }

    public ImplementationGitFixture(bool commitPlan, params PlanTask[] tasks) : this(commitPlan, DefaultPhases(tasks)) { }

    public static ImplementationGitFixture WithPhases(params PlanPhase[] phases) => new(true, phases.Length > 0 ? [.. phases] : DefaultPhases([]));

    private static List<PlanPhase> DefaultPhases(PlanTask[] tasks) =>
        [new PlanPhase { Tasks = tasks.Length > 0 ? [.. tasks] : [new() { Id = "T1", Title = "One" }, new() { Id = "T2", Title = "Two" }] }];

    private ImplementationGitFixture(bool commitPlan, List<PlanPhase> phases)
    {
        Root = Path.Combine(_parent, "Repo");
        try
        {
            string key = commitPlan + "|" + FeaturePlanJson.Serialize(new FeaturePlan { Phases = phases });
            string template = Templates.GetOrAdd(key, _ => new Lazy<string>(() => BuildTemplate(commitPlan, phases), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
            CopyDirectory(template, Root);
            Request = new ImplementationRequest { RepositoryRoot = Root, PlanMarkdownPath = Path.Combine(Root, "Plans", "feature.plan.md") };
            Options = new ImplementationOptions { WorktreesRoot = Path.Combine(_parent, "worktrees"), GitEnvironment = GitEnvironment };
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public Task<ImplementationWorkspace> OpenAsync() => ImplementationWorkspace.OpenAsync(Request, Options, CreateGitClient(), CancellationToken.None);
    public GitClient CreateGitClient() => new(GitEnvironment);
    public FeaturePlan ReadPlan(ImplementationWorkspace workspace) => FeaturePlanJson.Deserialize(File.ReadAllText(Path.Combine(workspace.WorktreePath, workspace.PlanJsonRelativePath)));

    public string Git(string directory, params string[] args) => RunGit(directory, args);

    public void Dispose() => DeleteDirectory(_parent);

    private static string BuildTemplate(bool commitPlan, List<PlanPhase> phases)
    {
        string root = Path.Combine(TemplateRoot, Interlocked.Increment(ref _templateCount).ToString(), "Repo");
        Directory.CreateDirectory(root);
        RunGit(root, "init", "-b", "main", "--template=" + EmptyDirectory);
        RunGit(root, "config", "--local", "user.name", "Test User");
        RunGit(root, "config", "--local", "user.email", "test@example.com");
        RunGit(root, "config", "--local", "commit.gpgsign", "false");
        RunGit(root, "config", "--local", "core.hooksPath", EmptyDirectory);
        RunGit(root, "config", "--local", "core.excludesFile", Path.Combine(EmptyDirectory, "ignore"));
        RunGit(root, "config", "--local", "core.attributesFile", Path.Combine(EmptyDirectory, "attributes"));
        RunGit(root, "config", "--local", "core.autocrlf", "false");
        RunGit(root, "config", "--local", "rerere.enabled", "false");
        File.WriteAllText(Path.Combine(root, "task.txt"), "initial\n");
        File.WriteAllText(Path.Combine(root, "other.txt"), "initial\n");
        RunGit(root, "add", ".");
        RunGit(root, "commit", "-m", "initial");
        Directory.CreateDirectory(Path.Combine(root, "Plans"));
        var plan = new FeaturePlan { Title = "Test plan", RepositoryRoot = root, Phases = phases };
        File.WriteAllText(Path.Combine(root, "Plans", "feature.plan.md"), "# Test plan\n");
        File.WriteAllText(Path.Combine(root, "Plans", "feature.plan.json"), FeaturePlanJson.Serialize(plan));
        if (commitPlan)
        {
            RunGit(root, "add", "Plans");
            RunGit(root, "commit", "-m", "save plan");
        }
        // Read-only git objects slow down copies and the final cleanup.
        ClearAttributes(Path.GetDirectoryName(root)!);
        return root;
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, directory)));
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)));
    }

    private static string RunGit(string directory, params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var pair in Environment) info.Environment[pair.Key] = pair.Value;
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Unable to start git.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30000)) { process.Kill(entireProcessTree: true); throw new TimeoutException("git timed out: " + string.Join(" ", args)); }
        string output = stdout.GetAwaiter().GetResult(), error = stderr.GetAwaiter().GetResult();
        if (process.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {output}{error}");
        return output;
    }

    private static void DeleteTemplates()
    {
        try
        {
            DeleteDirectory(TemplateRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        finally
        {
            TemplateLock.Dispose();
        }
    }

    private static void SweepStaleTemplateRoots()
    {
        string temp = Path.GetTempPath();
        try
        {
            foreach (string root in Directory.EnumerateDirectories(temp, TemplatePrefix + "*"))
            {
                try
                {
                    string lockPath = root + ".lock";
                    // A missing lock means the owning run has ended; an unopenable lock means it is still live.
                    using FileStream? stale = File.Exists(lockPath) ? OpenLock(lockPath, FileMode.Open) : null;
                    DeleteDirectory(root);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            foreach (string lockPath in Directory.EnumerateFiles(temp, TemplatePrefix + "*.lock"))
            {
                try
                {
                    if (!Directory.Exists(lockPath[..^".lock".Length])) OpenLock(lockPath, FileMode.Open).Dispose();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static FileStream OpenLock(string path, FileMode mode) =>
        new(path, mode, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

    private static void DeleteDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        ClearAttributes(path);
        Directory.Delete(path, recursive: true);
    }

    private static void ClearAttributes(string path)
    {
        foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            if ((File.GetAttributes(file) & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, FileAttributes.Normal);
    }
}
