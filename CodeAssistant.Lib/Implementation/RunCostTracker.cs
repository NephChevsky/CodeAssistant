namespace CodeAssistant.Lib.Implementation
{
    /// <summary>Tracks the latest cumulative cost for every session in a run.</summary>
    internal sealed class RunCostTracker
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, decimal> _costs = new(StringComparer.Ordinal);
        private readonly Action<decimal> _onUsage;

        public RunCostTracker(Action<decimal> onUsage) => _onUsage = onUsage;

        public void Update(string sessionKey, decimal sessionCost)
        {
            lock (_lock)
            {
                _costs[sessionKey] = sessionCost;
                _onUsage(_costs.Values.Sum());
            }
        }
    }
}
