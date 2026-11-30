using System.ComponentModel;
using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using Microsoft.Extensions.AI;

namespace CodeAssistant.Lib.Tools
{
    /// <summary>Review submission tools for one implementation task.</summary>
    internal sealed class ReviewerTools
    {
        public const string SubmitReviewName = "submit_review";

        private readonly string _taskId;
        private readonly Action<string, string>? _onInvoked;
        private readonly object _reviewLock = new();
        private ReviewReport? _review;

        public ReviewerTools(string taskId, Action<string, string>? onInvoked = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
            _taskId = taskId;
            _onInvoked = onInvoked;
        }

        public IReadOnlyList<AIFunction> CreateFunctions()
        {
            return
            [
                AIFunctionFactory.Create(
                    SubmitReview,
                    SubmitReviewName,
                    "Submit an approve or reject verdict. Rejections need a finding; always describe what you checked or ran in verification.",
                    FeaturePlanJson.Options),
            ];
        }

        /// <summary>Returns the last review once, or null when none is waiting.</summary>
        public ReviewReport? TakeReview()
        {
            lock (_reviewLock)
            {
                ReviewReport? review = _review;
                _review = null;
                return review;
            }
        }

        /// <summary>A subsequent valid call replaces any review not yet taken.</summary>
        public string SubmitReview(
            [Description("Verdict: approve or reject, case-insensitively.")] string verdict,
            [Description("Review findings. A reject verdict requires at least one non-empty finding.")] string[]? findings,
            [Description("What you checked or ran to verify the task; required for either verdict.")] string verification)
        {
            List<string> errors = [];
            ReviewVerdict parsedVerdict;
            if (string.Equals(verdict?.Trim(), "approve", StringComparison.OrdinalIgnoreCase))
            {
                parsedVerdict = ReviewVerdict.Approve;
            }
            else if (string.Equals(verdict?.Trim(), "reject", StringComparison.OrdinalIgnoreCase))
            {
                parsedVerdict = ReviewVerdict.Reject;
            }
            else
            {
                errors.Add("verdict must be 'approve' or 'reject'.");
                parsedVerdict = default;
            }

            string[] meaningfulFindings = (findings ?? []).Where(finding => !string.IsNullOrWhiteSpace(finding)).Select(finding => finding.Trim()).ToArray();
            if (parsedVerdict == ReviewVerdict.Reject && meaningfulFindings.Length == 0)
            {
                errors.Add("a rejected review must include at least one non-empty finding.");
            }

            if (string.IsNullOrWhiteSpace(verification))
            {
                errors.Add("verification is required and must describe what you checked or ran.");
            }

            if (errors.Count > 0)
            {
                _onInvoked?.Invoke(SubmitReviewName, $"{errors.Count} validation error(s)");
                return "Rejected. Fix these errors and call submit_review again:\n- " + string.Join("\n- ", errors);
            }

            ReviewReport review = new(_taskId, parsedVerdict, meaningfulFindings, verification.Trim());
            lock (_reviewLock)
            {
                _review = review;
            }

            _onInvoked?.Invoke(SubmitReviewName, $"recorded {parsedVerdict.ToString().ToLowerInvariant()} review with {meaningfulFindings.Length} finding(s)");
            return "Recorded. Stop here.";
        }
    }
}
