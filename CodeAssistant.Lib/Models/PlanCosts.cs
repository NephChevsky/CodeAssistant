using CodeAssistant.Lib.Implementation;

namespace CodeAssistant.Lib.Models
{
    /// <summary>App-owned cost data of a plan (US dollars); hidden from agents.</summary>
    public class PlanCostReport
    {
        public PlanningCost? Planning { get; set; }

        public List<ImplementationRunCost> Implementation { get; set; } = [];
    }

    public class PlanningCost
    {
        public decimal Total { get; set; }

        public List<PlanningPhaseCost> Phases { get; set; } = [];

        public string? Model { get; set; }

        public string? ReasoningEffort { get; set; }

        public bool Shared { get; set; }

        /// <summary>Repository roots of the other plans from the same planning session.</summary>
        public List<string> SharedWith { get; set; } = [];

        public DateTimeOffset CompletedAt { get; set; }

        public string? SessionId { get; set; }
    }

    public class PlanningPhaseCost
    {
        public PlanningPhase Phase { get; set; }

        public decimal Cost { get; set; }
    }

    public enum ImplementationRunOutcome
    {
        InProgress,
        Completed,
        Stopped,
        MergeFailed,
        Failed,
        Cancelled,
    }

    public class ImplementationRunCost
    {
        public DateTimeOffset StartedAt { get; set; }

        public DateTimeOffset? FinishedAt { get; set; }

        public ImplementationRunOutcome Outcome { get; set; }

        public decimal Total { get; set; }

        public List<AgentSessionCost> Sessions { get; set; } = [];
    }

    public class AgentSessionCost
    {
        public string AgentId { get; set; } = string.Empty;

        public AgentRole Role { get; set; }

        public List<string> TaskIds { get; set; } = [];

        public string Model { get; set; } = string.Empty;

        public string ReasoningEffort { get; set; } = string.Empty;

        public decimal Cost { get; set; }

        public string? SessionId { get; set; }
    }

    public static class PlanCosts
    {
        /// <summary>Planning total plus the run totals, or null when there is no report.</summary>
        public static decimal? Total(PlanCostReport? report)
        {
            if (report == null)
            {
                return null;
            }

            decimal total = report.Planning?.Total ?? 0m;
            if (report.Implementation != null)
            {
                foreach (ImplementationRunCost? run in report.Implementation)
                {
                    total += run?.Total ?? 0m;
                }
            }

            return total;
        }
    }
}
