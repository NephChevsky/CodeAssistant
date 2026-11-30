using System.ComponentModel;
using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using Microsoft.Extensions.AI;

namespace CodeAssistant.Lib.Tools
{
    /// <summary>Completion tools for a single implementation task.</summary>
    internal sealed class ImplementerTools
    {
        public const string CompleteTaskName = "complete_task";

        private readonly string _taskId;
        private readonly FileClaims _claims;
        private readonly Action<string, string>? _onInvoked;
        private readonly object _reportLock = new();
        private TaskReport? _report;

        public ImplementerTools(string taskId, FileClaims claims, Action<string, string>? onInvoked = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
            _taskId = taskId;
            _claims = claims;
            _onInvoked = onInvoked;
        }

        public IReadOnlyList<AIFunction> CreateFunctions()
        {
            return
            [
                AIFunctionFactory.Create(
                    CompleteTask,
                    CompleteTaskName,
                    "Record the completed task. Build and run relevant tests; report each command and its outcome, or report 'none' with a reason if not applicable.",
                    FeaturePlanJson.Options),
            ];
        }

        /// <summary>Returns the last completion report once, or null when none is waiting.</summary>
        public TaskReport? TakeReport()
        {
            lock (_reportLock)
            {
                TaskReport? report = _report;
                _report = null;
                return report;
            }
        }

        /// <summary>A subsequent valid call replaces any report not yet taken.</summary>
        public string CompleteTask(
            [Description("Concise summary of the completed task.")] string summary,
            [Description("Commands run, with each outcome including its exit code and pass/fail result. Build and run the relevant tests; if a command is not applicable, report 'none' with a reason in its outcome.")] CommandReport[] commands,
            [Description("Open questions, or an empty list when there are none.")] string[]? openQuestions = null,
            [Description("Additional notes, if any.")] string? notes = null)
        {
            List<string> errors = [];
            if (string.IsNullOrWhiteSpace(summary))
            {
                errors.Add("summary is required.");
            }

            if (commands is not { Length: > 0 })
            {
                errors.Add("at least one command report is required.");
            }

            if (errors.Count > 0)
            {
                _onInvoked?.Invoke(CompleteTaskName, $"{errors.Count} validation error(s)");
                return "Rejected. Fix these errors and call complete_task again. Build and run the relevant tests; if a command is not applicable, report 'none' with a reason in its outcome:\n- " + string.Join("\n- ", errors);
            }

            TaskReport report = new(
                _taskId,
                Completed: true,
                summary.Trim(),
                commands.ToArray(),
                _claims.GetFiles(_taskId).ToArray(),
                openQuestions?.ToArray() ?? [],
                notes);
            lock (_reportLock)
            {
                _report = report;
            }

            _onInvoked?.Invoke(CompleteTaskName, $"recorded completion with {commands.Length} command report(s)");
            return "Recorded. Stop here.";
        }
    }
}
