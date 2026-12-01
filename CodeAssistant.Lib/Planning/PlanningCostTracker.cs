using CodeAssistant.Lib.Models;

namespace CodeAssistant.Lib.Planning
{
    /// <summary>Accumulates the cumulative session cost of a planning session into per-phase costs.</summary>
    internal sealed class PlanningCostTracker
    {
        private static readonly PlanningPhase[] TrackedPhases = [PlanningPhase.Discovery, PlanningPhase.Alignment, PlanningPhase.Design, PlanningPhase.Refinement];

        private readonly object _lock = new();
        private readonly Dictionary<PlanningPhase, decimal> _costs = TrackedPhases.ToDictionary(p => p, _ => 0m);
        private PlanningPhase _phase = PlanningPhase.Discovery;
        private decimal _lastSessionCost;

        public PlanningPhase Phase
        {
            set
            {
                lock (_lock)
                {
                    _phase = value;
                }
            }
        }

        public void Update(decimal sessionCost)
        {
            lock (_lock)
            {
                decimal delta = sessionCost - _lastSessionCost;
                _lastSessionCost = sessionCost;
                if (delta > 0 && _costs.ContainsKey(_phase))
                {
                    _costs[_phase] += delta;
                }
            }
        }

        public PlanningCost Build(string? model, string? effort, IReadOnlyList<string> sharedWith, string? sessionId)
        {
            lock (_lock)
            {
                List<PlanningPhaseCost> phases = [.. TrackedPhases.Select(p => new PlanningPhaseCost { Phase = p, Cost = _costs[p] })];
                return new PlanningCost
                {
                    Total = phases.Sum(p => p.Cost),
                    Phases = phases,
                    Model = model,
                    ReasoningEffort = effort,
                    Shared = sharedWith.Count > 0,
                    SharedWith = [.. sharedWith],
                    CompletedAt = DateTimeOffset.Now,
                    SessionId = sessionId,
                };
            }
        }
    }
}
