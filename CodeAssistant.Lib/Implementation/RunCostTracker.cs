using CodeAssistant.Lib.Models;

namespace CodeAssistant.Lib.Implementation
{
    /// <summary>Tracks the latest cumulative cost for every session in a run.</summary>
    internal sealed class RunCostTracker
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, AgentSessionCost> _sessions = new(StringComparer.Ordinal);
        private readonly List<AgentSessionCost> _order = [];
        private readonly Action<decimal> _onUsage;
        private readonly DateTimeOffset _startedAt;
        private ImplementationRunOutcome _outcome = ImplementationRunOutcome.InProgress;
        private DateTimeOffset? _finishedAt;

        public RunCostTracker(Action<decimal> onUsage, DateTimeOffset startedAt)
        {
            _onUsage = onUsage;
            _startedAt = startedAt;
        }

        public void Register(AgentInfo agent)
        {
            lock (_lock)
            {
                GetOrAdd(agent.Id, agent);
            }
        }

        public void AttachSession(string agentId, string sessionId)
        {
            lock (_lock)
            {
                GetOrAdd(agentId, null).SessionId = sessionId;
            }
        }

        public void Update(string sessionKey, decimal sessionCost)
        {
            lock (_lock)
            {
                GetOrAdd(sessionKey, null).Cost = sessionCost;
                _onUsage(_order.Sum(s => s.Cost));
            }
        }

        public void SetOutcome(ImplementationRunOutcome outcome)
        {
            lock (_lock)
            {
                _outcome = outcome;
                if (outcome != ImplementationRunOutcome.InProgress)
                {
                    _finishedAt = DateTimeOffset.Now;
                }
            }
        }

        public ImplementationRunCost Snapshot()
        {
            lock (_lock)
            {
                return new ImplementationRunCost
                {
                    StartedAt = _startedAt,
                    FinishedAt = _finishedAt,
                    Outcome = _outcome,
                    Total = _order.Sum(s => s.Cost),
                    Sessions = [.. _order.Select(s => new AgentSessionCost
                    {
                        AgentId = s.AgentId, Role = s.Role, TaskIds = [.. s.TaskIds], Model = s.Model,
                        ReasoningEffort = s.ReasoningEffort, Cost = s.Cost,
                        SessionId = s.SessionId,
                    })],
                };
            }
        }

        private AgentSessionCost GetOrAdd(string id, AgentInfo? agent)
        {
            if (!_sessions.TryGetValue(id, out AgentSessionCost? session))
            {
                session = new AgentSessionCost
                {
                    AgentId = id,
                    Role = agent?.Role ?? default,
                    TaskIds = [.. agent?.TaskIds ?? []],
                    Model = agent?.Model ?? string.Empty,
                    ReasoningEffort = agent?.ReasoningEffort ?? string.Empty,
                };
                _sessions[id] = session;
                _order.Add(session);
            }

            return session;
        }
    }
}
