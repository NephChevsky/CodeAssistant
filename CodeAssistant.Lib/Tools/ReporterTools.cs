using System.ComponentModel;
using CodeAssistant.Lib.Models;
using Microsoft.Extensions.AI;

namespace CodeAssistant.Lib.Tools
{
    /// <summary>Report submission tool for the reporter agent.</summary>
    internal sealed class ReporterTools
    {
        public const string SubmitReportName = "submit_report";
        public const string Acceptable = "acceptable";
        public const string NeedsChanges = "needs_changes";

        private readonly Action<string, string>? _onInvoked;
        private readonly object _reportLock = new();
        private (string Verdict, string Report)? _report;

        public ReporterTools(Action<string, string>? onInvoked = null)
        {
            _onInvoked = onInvoked;
        }

        public IReadOnlyList<AIFunction> CreateFunctions()
        {
            return
            [
                AIFunctionFactory.Create(
                    SubmitReport,
                    SubmitReportName,
                    "Submit the final report with a verdict (acceptable or needs_changes) and a Markdown report. Call it once, then stop.",
                    FeaturePlanJson.Options),
            ];
        }

        /// <summary>Returns the recorded report once, or null when none is waiting.</summary>
        public (string Verdict, string Report)? TakeReport()
        {
            lock (_reportLock)
            {
                (string Verdict, string Report)? report = _report;
                _report = null;
                return report;
            }
        }

        public string SubmitReport(
            [Description("Verdict: acceptable or needs_changes, case-insensitively.")] string verdict,
            [Description("The full report in Markdown. Must not be empty.")] string report)
        {
            string normalized = verdict?.Trim().ToLowerInvariant() ?? string.Empty;
            List<string> errors = [];
            if (normalized != Acceptable && normalized != NeedsChanges)
            {
                errors.Add("verdict must be 'acceptable' or 'needs_changes'.");
            }

            if (string.IsNullOrWhiteSpace(report))
            {
                errors.Add("report is required and must be non-empty Markdown.");
            }

            if (errors.Count > 0)
            {
                _onInvoked?.Invoke(SubmitReportName, $"{errors.Count} validation error(s)");
                return "Rejected. Fix these errors and call submit_report again:\n- " + string.Join("\n- ", errors);
            }

            lock (_reportLock)
            {
                _report = (normalized, report);
            }

            _onInvoked?.Invoke(SubmitReportName, $"recorded {normalized} report");
            return "Recorded. Stop here.";
        }
    }
}
