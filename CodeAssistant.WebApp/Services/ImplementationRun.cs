using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using CodeAssistant.Lib.Implementation;
using CodeAssistant.Lib.Models;
using CodeAssistant.WebApp.Hubs;
using CodeAssistant.WebApp.Models;
using Microsoft.AspNetCore.SignalR;

namespace CodeAssistant.WebApp.Services
{
    /// <summary>A server-owned implementation run with a replayable, ordered event stream.</summary>
    public sealed class ImplementationRun : IImplementationInteraction, IAsyncDisposable
    {
        private readonly object _gate = new();
        private readonly IClientProxy _client;
        private readonly ILogger _logger;
        private readonly Channel<RunEvent> _events;
        private readonly LinkedList<(RunEvent Event, long TextChars)> _log = [];
        private readonly Queue<LinkedListNode<(RunEvent Event, long TextChars)>> _droppable = [];
        private static readonly JsonSerializerOptions EventJsonOptions = new()
        {
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        };
        private readonly int _maxRunEvents;
        private readonly int _maxEventTextChars;
        private readonly int _maxRunEventTextChars;
        private readonly string _budgetMessage;
        private readonly long _reservedTextChars;
        private long _logTextChars;
        private readonly CancellationTokenSource _sendCancellation = new();
        private readonly Action<ImplementationRun>? _onFinished;
        private long _sequence;
        private readonly Dictionary<string, PlanTaskStatus> _tasks;
        private readonly Dictionary<string, TaskCompletionSource<string>> _questions = [];
        private readonly CancellationTokenSource _cancellation = new();
        private readonly Task _pump;
        private TaskCompletionSource<PlanReview>? _review;
        private RunReview? _pendingReview;
        private bool _reportGenerating;
        private Task _report = Task.CompletedTask;
        private Task _run = Task.CompletedTask;
        private Task? _disposeTask;
        private bool _started;
        private bool _finished;
        private bool _budgetStopped;
        private DateTimeOffset? _finishedAt;
        private bool _disposed;
        private string _state = "preparing";
        private decimal _cost;

        public ImplementationRun(IHubContext<AssistantHub> hub, ILogger logger, string planId, string repository, string planFileName, string title, IReadOnlyList<PlanTask> tasks, ImplementationOptions? options = null, Action<ImplementationRun>? onFinished = null, string? sourceBranch = null, string? branch = null)
        {
            options ??= new ImplementationOptions();
            if (options.MaxRunEvents < 2) throw new ArgumentOutOfRangeException(nameof(options.MaxRunEvents), "At least two events are required for failure state and termination.");
            _maxRunEvents = options.MaxRunEvents;
            _maxRunEventTextChars = options.MaxRunEventTextChars;
            _budgetMessage = $"Run stopped: event log limit reached ({_maxRunEvents} events / {_maxRunEventTextChars} chars)";
            _reservedTextChars = 2L * "failed".Length + _budgetMessage.Length;
            if (_maxRunEventTextChars < _reservedTextChars) throw new ArgumentOutOfRangeException(nameof(options.MaxRunEventTextChars), "The text budget must fit failure state and termination.");
            _maxEventTextChars = Math.Max(0, options.MaxEventTextChars);
            _onFinished = onFinished;
            _events = Channel.CreateBounded<RunEvent>(new BoundedChannelOptions(_maxRunEvents) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
            _client = hub.Clients.Group($"run:{RunId}");
            _logger = logger;
            PlanId = planId;
            Repository = repository;
            PlanFileName = planFileName;
            Title = title;
            SourceBranch = sourceBranch;
            Branch = branch;
            StartedAt = DateTimeOffset.UtcNow;
            _tasks = tasks.ToDictionary(task => task.Id, task => task.Status);
            _pump = PumpAsync();
        }

        public string RunId { get; } = Guid.NewGuid().ToString("N");
        public string PlanId { get; }
        public string Repository { get; }
        public string PlanFileName { get; }
        public string Title { get; }
        public string? SourceBranch { get; }
        public string? Branch { get; }
        public DateTimeOffset StartedAt { get; }
        public DateTimeOffset? FinishedAt { get { lock (_gate) return _finishedAt; } }

        public void Start(IImplementationRunner runner, ImplementationRequest request)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_started || _finished || _budgetStopped) throw new InvalidOperationException("This run has already started or finished.");
                _started = true;
                _run = Task.Run(() => RunAsync(runner, request));
            }
        }

        /// <summary>Returns current summary without copying replay events.</summary>
        public RunSummary Summary()
        {
            lock (_gate) return SummaryLocked();
        }

        private RunSummary SummaryLocked() => new(RunId, PlanId, Repository, PlanFileName, Title, _state, StartedAt, _cost,
            _tasks.Count, _tasks.Values.Count(status => status == PlanTaskStatus.Done), !_finished, false);

        public RunSnapshot Snapshot()
        {
            lock (_gate) return new RunSnapshot(SummaryLocked(), _log.Select(entry => entry.Event).ToArray(), _reportGenerating);
        }

        /// <summary>Starts the report generator of the pending final review in the background; report events follow <c>reportStarted</c>.</summary>
        public void GenerateReport()
        {
            lock (_gate)
            {
                if (_disposed || _finished || _budgetStopped || _review is not { } pending || pending.Task.IsCompleted || _pendingReview is null)
                    throw new HubException("No run is awaiting final review.");
                if (_pendingReview.GenerateReportAsync is not { } generator) throw new HubException("Reports are not available.");
                if (_reportGenerating) throw new HubException("A report is already being generated.");
                if (!AppendLocked("reportStarted", new { })) return;
                _reportGenerating = true;
                CancellationToken cancellationToken = _cancellation.Token;
                _report = Task.Run(() => GenerateReportAsync(generator, cancellationToken));
            }
        }

        private async Task GenerateReportAsync(Func<CancellationToken, Task<RunReport>> generator, CancellationToken cancellationToken)
        {
            try
            {
                RunReport report = await generator(cancellationToken);
                // The timeline gets a truncated copy; the full report is in the saved file.
                Append("report", new { verdict = report.Verdict, markdown = Truncate(report.Markdown), filePath = report.FilePath });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Run report generation failed.");
                Append("reportFailed", new { message = Truncate(ex.Message) });
            }
            finally
            {
                lock (_gate) _reportGenerating = false;
            }
        }

        public void OnStateChanged(RunState state)
        {
            lock (_gate)
            {
                if (_finished || _disposed || _budgetStopped) return;
                _state = CamelCase(state);
                AppendLocked("state", new { state = _state });
            }
        }

        public void OnAgentStarted(AgentInfo agent) => Append("agentStarted", agent);
        public void OnAgentFinished(string agentId, string summary) => Append("agentFinished", new { agentId, summary = Truncate(summary) });
        public void OnAgentMessage(string agentId, string markdown) => Append("message", new { agentId, markdown = Truncate(markdown) });
        public void OnToolInvoked(string agentId, string toolName, string summary) => Append("tool", new { agentId, toolName, summary = Truncate(summary) });

        public void OnAgentReasoning(string agentId, string text) => Append("reasoning", new { agentId, text = Truncate(text) });
        public void OnAgentToolStarted(string agentId, string toolName) => Append("toolStarted", new { agentId, toolName });

        public void OnUsage(decimal runCost)
        {
            lock (_gate)
            {
                if (_finished || _disposed || _budgetStopped) return;
                _cost = runCost;
                AppendLocked("usage", new { cost = runCost });
            }
        }

        public void OnTaskStatusChanged(string taskId, PlanTaskStatus status)
        {
            lock (_gate)
            {
                if (_finished || _disposed || _budgetStopped) return;
                if (AppendLocked("taskStatus", new { taskId, status = CamelCase(status) }))
                    _tasks[taskId] = status;
            }
        }

        public async Task<string> AskUserAsync(PlannerQuestion question, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string id = Guid.NewGuid().ToString("N");
            TaskCompletionSource<string> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                ThrowIfUnavailable();
                _questions.Add(id, pending);
                AppendLocked("question", new PendingQuestion(id, Truncate(question.Question), question.Choices.Select(Truncate).ToArray(), question.AllowFreeform));
            }
            try
            {
                return await pending.Task.WaitAsync(cancellationToken);
            }
            finally
            {
                lock (_gate) { _questions.Remove(id); }
            }
        }

        public async Task<PlanReview> ReviewRunAsync(RunReview review, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TaskCompletionSource<PlanReview> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                ThrowIfUnavailable();
                if (_review is not null) throw new InvalidOperationException("A review is already pending.");
                _review = pending;
                _pendingReview = review;
                string markdown = $"{review.Summary}\n\nBranch: `{review.Branch}`\n\nWorktree: `{review.WorktreePath}`";
                JsonSerializerOptions jsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
                jsonOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
                JsonNode? plan = JsonSerializer.SerializeToNode(review.Plan, jsonOptions);
                TruncatePlanText(plan);
                AppendLocked("finalReview", new { summary = Truncate(review.Summary), diffStat = Truncate(review.DiffStat), plan, review.Branch, review.WorktreePath, markdown = Truncate(markdown) });
            }
            try
            {
                return await pending.Task.WaitAsync(cancellationToken);
            }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_review, pending))
                    {
                        _review = null;
                        _pendingReview = null;
                    }
                }
            }
        }

        public void Answer(string questionId, string answer)
        {
            lock (_gate)
            {
                if (!_questions.Remove(questionId, out TaskCompletionSource<string>? pending) || pending.Task.IsCompleted)
                    throw new HubException("This question is no longer pending.");
                if (AppendLocked("questionAnswered", new { id = questionId, answer = Truncate(answer) })) pending.TrySetResult(answer);
                else pending.TrySetCanceled();
            }
        }

        public void Review(bool approved, string? feedback)
        {
            if (!approved && string.IsNullOrWhiteSpace(feedback)) throw new HubException("Explain what should change.");
            lock (_gate)
            {
                if (_review is not { } pending || pending.Task.IsCompleted) throw new HubException("Nothing is waiting for review.");
                if (_reportGenerating) throw new HubException("A report is being generated.");
                _review = null;
                _pendingReview = null;
                if (AppendLocked("reviewed", new { approved, feedback = feedback is null ? null : Truncate(feedback) })) pending.TrySetResult(new PlanReview(approved, feedback));
                else pending.TrySetCanceled();
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (_gate)
            {
                if (_disposeTask is not null) return new ValueTask(_disposeTask);
                _disposed = true;
                CancelPendingLocked();
                if (!_started)
                {
                    _finished = true;
                    _events.Writer.TryComplete();
                }
                _disposeTask = Task.Run(DisposeCoreAsync);
                return new ValueTask(_disposeTask);
            }
        }

        private async Task DisposeCoreAsync()
        {
            await _cancellation.CancelAsync();
            await _sendCancellation.CancelAsync();
            await _run;
            await _report;
            await _pump;
            _cancellation.Dispose();
            _sendCancellation.Dispose();
        }

        private async Task RunAsync(IImplementationRunner runner, ImplementationRequest request)
        {
            string outcome;
            string message;
            try
            {
                ImplementationResult result = await runner.RunAsync(request, this, _cancellation.Token);
                outcome = CamelCase(result.Outcome);
                message = result.Message;
            }
            catch (OperationCanceledException)
            {
                outcome = "cancelled";
                message = "Implementation cancelled.";
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Implementation run failed.");
                outcome = "failed";
                message = ex.Message;
            }
            lock (_gate)
            {
                if (!_budgetStopped)
                {
                    _state = outcome;
                    CancelPendingLocked();
                    AppendLocked("finished", new { outcome, message = Truncate(message) }, terminal: true);
                }
                _finished = true;
                _finishedAt = DateTimeOffset.UtcNow;
                _events.Writer.TryComplete();
            }
            _onFinished?.Invoke(this);
        }

        private void CancelPendingLocked()
        {
            foreach (TaskCompletionSource<string> pending in _questions.Values) pending.TrySetCanceled();
            _questions.Clear();
            _review?.TrySetCanceled();
            _pendingReview = null;
            _review = null;
        }

        private void ThrowIfUnavailable()
        {
            if (_disposed || _finished || _budgetStopped) throw new OperationCanceledException("The run is no longer active.");
        }

        private void Append(string type, object? data)
        {
            lock (_gate)
            {
                if (!_finished && !_disposed && !_budgetStopped) AppendLocked(type, data);
            }
        }

        // Reserve room for a failed state and terminal event. Evict verbose events first;
        // if critical events cannot fit, stop rather than exceed either hard budget.
        private bool AppendLocked(string type, object? data, bool terminal = false)
        {
            long textChars = CountText(JsonSerializer.SerializeToElement(data, EventJsonOptions));
            RunEvent item = new(++_sequence, type, data);
            LinkedListNode<(RunEvent Event, long TextChars)> node = _log.AddLast((item, textChars));
            _logTextChars += textChars;
            bool droppable = type is "message" or "tool" or "usage" or "reasoning" or "toolStarted";
            if (droppable) _droppable.Enqueue(node);
            int countLimit = terminal ? _maxRunEvents : _maxRunEvents - 2;
            long textLimit = terminal ? _maxRunEventTextChars : _maxRunEventTextChars - _reservedTextChars;
            while ((_log.Count > countLimit || _logTextChars > textLimit) && _droppable.TryDequeue(out var oldest))
            {
                _logTextChars -= oldest.Value.TextChars;
                _log.Remove(oldest);
            }
            if (_log.Count > countLimit || _logTextChars > textLimit)
            {
                _logTextChars -= node.Value.TextChars;
                _log.Remove(node);
                StopForBudgetLocked();
                return false;
            }
            // Never wait on a slow client; replay retains events that did not fit in the send queue.
            _events.Writer.TryWrite(item);
            return true;
        }

        private void StopForBudgetLocked()
        {
            _budgetStopped = true;
            _state = "failed";
            CancelPendingLocked();
            _ = _cancellation.CancelAsync();
            AddReservedEventLocked("state", new { state = "failed" }, "failed".Length);
            AddReservedEventLocked("finished", new { outcome = "failed", message = _budgetMessage }, "failed".Length + _budgetMessage.Length);
            _events.Writer.TryComplete();
            if (!_started)
            {
                _finished = true;
                _finishedAt = DateTimeOffset.UtcNow;
            }
        }

        private void AddReservedEventLocked(string type, object data, long textChars)
        {
            RunEvent item = new(++_sequence, type, data);
            _log.AddLast((item, textChars));
            _logTextChars += textChars;
            _events.Writer.TryWrite(item);
        }

        private static long CountText(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.String => element.GetString()!.Length,
            JsonValueKind.Array => element.EnumerateArray().Sum(CountText),
            JsonValueKind.Object => element.EnumerateObject().Sum(property => CountText(property.Value)),
            _ => 0,
        };

        private async Task PumpAsync()
        {
            await foreach (RunEvent item in _events.Reader.ReadAllAsync())
            {
                try
                {
                    await _client.SendCoreAsync("RunEvent", [RunId, item], _sendCancellation.Token).WaitAsync(_sendCancellation.Token);
                }
                catch (OperationCanceledException) when (_sendCancellation.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not send RunEvent to the client.");
                }
            }
        }

        private string Truncate(string text)
        {
            if (text.Length <= _maxEventTextChars) return text;
            int length = _maxEventTextChars;
            if (length > 0 && char.IsHighSurrogate(text[length - 1]) && char.IsLowSurrogate(text[length])) length--;
            return $"{text[..length]}\u2026 (truncated {text.Length - length} characters)";
        }

        // Clone the review plan before limiting display text: the runner retains its original plan.
        private void TruncatePlanText(JsonNode? node, bool textArray = false)
        {
            if (node is JsonObject obj)
            {
                foreach (string key in obj.Select(pair => pair.Key).ToArray())
                {
                    bool text = key is "title" or "summary" or "description" or "goal" or "name" or "purpose" or "howToRun" or "expectedResult";
                    bool array = key is "findings" or "decisions" or "outOfScope" or "furtherConsiderations";
                    if (text && obj[key] is JsonValue value && value.TryGetValue(out string? str) && str is not null) obj[key] = Truncate(str);
                    else TruncatePlanText(obj[key], array);
                }
            }
            else if (node is JsonArray items)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    if (textArray && items[i] is JsonValue value && value.TryGetValue(out string? str) && str is not null) items[i] = Truncate(str);
                    else TruncatePlanText(items[i]);
                }
            }
        }

        private static string CamelCase<T>(T value) where T : Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());
    }
}
