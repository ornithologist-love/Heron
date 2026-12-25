using System.ComponentModel;
using System.Text.Json.Serialization;
using Heron.Pregel;

namespace Heron.AI.Workflow;

public sealed record AgentMessage(string Agent, string Text)
{
    public string? Error { get; init; }
    public int? Seat { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentExecutionReceipt? Execution { get; init; }
}

// Safe identity supplied by the host, not a model's self-report or a transport configuration.
public sealed record AgentExecutionReceipt(string ID, string Provider,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Executor,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Protocol);

// Only an explicitly classified local failure can cross the barrier as a reply.
public sealed class AgentTaskException(string code, string safeMessage) : Exception(safeMessage)
{
    public string Code { get; } = code;
}
public sealed record AgentWorkflowResult(string Owner, IReadOnlyList<AgentMessage> Messages);
public sealed record AgentTurn(string Agent, string Task, IReadOnlyList<AgentMessage> History, PregelNodeContext Context)
{
    public int? SpeakerSeat { get; init; }
    internal string Assignment { get; init; } = Task;
    internal int Seat { get; init; } = 1;
    internal int Round { get; init; } = 1;
    internal int Rounds { get; init; } = 1;
    internal AgentExecutionReceipt? Execution { get; init; }
}
public delegate Task<string> AgentHandler(AgentTurn turn, CancellationToken token);

/// <summary>One manager invocation. Register only Functions with the model and drain spawns before leaving the node.</summary>
public sealed class AgentWorkflowTools : IAsyncDisposable
{
    public const int MaxGroupChatRounds = 6;
    public const int MaxPendingSpawns = 4;
    public const int MaxSpawnsPerTurn = 16;

    private enum Operation { Spawn, Fanout, GroupChat, Handoff }
    private sealed record Plan(Operation Kind, string Owner, string[] Agents, string Task, int Rounds, string[]? Tasks = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentExecutionReceipt? Execution = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentExecutionReceipt[]? Targets = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Worker = null);
    private readonly PregelNodeContext _context;
    private readonly string _owner;
    private readonly IReadOnlyDictionary<string, AgentHandler> _agents;
    private readonly Func<string> _callId;
    private readonly Action? _endTurn;
    private readonly Dictionary<string, Task<AgentWorkflowResult>> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _spawnStops = new(StringComparer.Ordinal);
    private readonly HashSet<string> _graphs;
    private readonly HashSet<string> _workers;
    private readonly HashSet<string> _spawned = new(StringComparer.Ordinal);
    private bool _closed;

    /// <param name="context">The manager node executing the tool calls.</param>
    /// <param name="owner">Current task owner.</param>
    /// <param name="agents">Host-approved handlers, keyed by exact name.</param>
    /// <param name="callId">Stable tool call identity supplied by the host, never a model argument.</param>
    /// <param name="endTurn">Signals the host to stop inference when ownership transfers.</param>
    /// <param name="graphs">Deterministic graph delegates cannot take ownership or join a conversation.</param>
    /// <param name="workers">Agents that cannot take ownership of the parent session.</param>
    public AgentWorkflowTools(PregelNodeContext context, string owner, IReadOnlyDictionary<string, AgentHandler> agents,
        Func<string> callId, Action? endTurn = null, IEnumerable<string>? graphs = null, IEnumerable<string>? workers = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        _graphs = new(graphs ?? [], StringComparer.Ordinal);
        _workers = new(workers ?? [], StringComparer.Ordinal);
        _context = context;
        _owner = owner;
        _agents = new Dictionary<string, AgentHandler>(agents, StringComparer.Ordinal);
        _callId = callId;
        _endTurn = endTurn;
        Functions = [Spawn, Wait, Fanout, GroupChat, Handoff];
    }

    public IReadOnlyList<Delegate> Functions { get; }

    /// <summary>Expose task-first calls when the host has selected a default worker.</summary>
    public IReadOnlyList<Delegate> WithDefaultWorker(string worker)
    {
        if (!_agents.ContainsKey(worker)) throw new ArgumentException("Unknown worker.", nameof(worker));
        var calls = new TaskCalls(this, worker);
        return [calls.Spawn, Wait, calls.Fanout, GroupChat, Handoff];
    }

    private sealed class TaskCalls(AgentWorkflowTools workflow, string worker)
    {
        [Description("Start one independent task. Omit agent to use the default worker. Pass the returned ID to Wait.")]
        public string Spawn(string task, CancellationToken cancellationToken, string? agent = null) =>
            workflow.Spawn(agent ?? worker, task, cancellationToken);

        [Description("Run independent tasks in parallel, one string per worker in tasks. Results follow input order. Optionally specify one agent per task in agents. For one shared assignment use task instead of tasks.")]
        public Task<AgentWorkflowResult> Fanout(CancellationToken cancellationToken, string[]? tasks = null,
            string[]? agents = null, string? task = null)
        {
            if (tasks == null && task != null && agents != null)
                return workflow.Fanout(agents, task, cancellationToken);
            if (task != null || tasks is not { Length: >= 1 and <= 16 } ||
                tasks.Any(string.IsNullOrWhiteSpace) || agents != null && agents.Length != tasks.Length)
                throw new ArgumentException("Supply 1–16 tasks and optionally one agent per task.");
            agents ??= Enumerable.Repeat(worker, tasks.Length).ToArray();
            var plan = workflow.Create(Operation.Fanout, agents, tasks[0]) with { Tasks = tasks.ToArray() };
            return workflow.ExecuteAsync(workflow._callId(), plan, cancellationToken);
        }
    }
    /// <summary>When set, the host should forward this result and stop the current manager turn.</summary>
    public AgentWorkflowResult? Transfer { get; private set; }

    internal string[] PendingTaskIds()
    {
        lock (_pending) return _pending.Keys.Order(StringComparer.Ordinal).ToArray();
    }

    [Description("Start an approved agent. Wait collects the result and releases one concurrency slot, not the turn quota.")]
    public string Spawn(string agent, string task, CancellationToken cancellationToken) => SpawnOn(agent, task, null, cancellationToken);

    internal string SpawnOn(string agent, string task, AgentExecutionReceipt? execution, CancellationToken cancellationToken, string? worker = null)
    {
        var plan = Create(Operation.Spawn, [agent], task) with { Execution = execution, Worker = execution == null ? null : worker };
        var id = _callId();
        lock (_pending)
        {
            EnsureOpen();
            cancellationToken.ThrowIfCancellationRequested();
            // Count uncollected handles, not scheduler timing. The same replay must admit the same calls.
            if (_spawned.Count >= MaxSpawnsPerTurn)
                throw new InvalidOperationException("Spawn turn limit reached. Finish with the available results.");
            if (_pending.Count >= MaxPendingSpawns)
                throw new InvalidOperationException("Spawn concurrency limit reached. Wait for an outstanding task first.");
            if (!_spawned.Add(id)) throw new InvalidOperationException("Duplicate spawn ID.");
            // Even a synchronous handler must not block the tool that returns the task ID.
            var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _spawnStops.Add(id, stop);
            _pending.Add(id, Task.Run(() => ExecuteAsync(id, plan, stop.Token), stop.Token));
        }
        return id;
    }

    [Description("Wait for a task started by Spawn in this turn.")]
    public async Task<AgentWorkflowResult> Wait(string taskId, CancellationToken cancellationToken)
    {
        Task<AgentWorkflowResult> task;
        lock (_pending)
        {
            if (!_pending.TryGetValue(taskId, out task!))
                throw new ArgumentException("Unknown spawn task.", nameof(taskId));
        }
        try { return await task.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            CancellationTokenSource stop;
            lock (_pending) stop = _spawnStops[taskId];
            await stop.CancelAsync().ConfigureAwait(false);
            try { await task.ConfigureAwait(false); } catch (OperationCanceledException) { }
            throw;
        }
        finally { if (task.IsCompleted) lock (_pending) _pending.Remove(taskId); }
    }

    [Description("Run approved agents in parallel. Roles may repeat: put numbered assignments in task, one per array position. Returns replies in participant order.")]
    public Task<AgentWorkflowResult> Fanout(string[] agents, string task, CancellationToken cancellationToken) =>
        ExecuteAsync(_callId(), Create(Operation.Fanout, agents, task), cancellationToken);

    internal Task<AgentWorkflowResult> FanoutOn(string[] agents, string? task, string[]? tasks, AgentExecutionReceipt[]? targets,
        CancellationToken token)
    {
        if (tasks != null && (task != null || tasks.Length != agents.Length || tasks.Any(string.IsNullOrWhiteSpace)))
            throw new ArgumentException("Supply one shared task or one task per participant.");
        var plan = Create(Operation.Fanout, agents, task ?? tasks?.FirstOrDefault() ?? "") with { Tasks = tasks, Targets = targets };
        return ExecuteAsync(_callId(), plan, token);
    }

    [Description("Discuss in participant order for 1 to 6 rounds, at most 64 turns. Roles may repeat with numbered assignments in topic. Each speaker sees earlier replies.")]
    public Task<AgentWorkflowResult> GroupChat(string[] agents, string topic, int rounds, CancellationToken cancellationToken) =>
        ExecuteAsync(_callId(), Create(Operation.GroupChat, agents, topic, rounds), cancellationToken);

    internal Task<AgentWorkflowResult> GroupChatOn(string[] agents, string topic, int rounds, AgentExecutionReceipt[]? targets,
        CancellationToken token) => ExecuteAsync(_callId(), Create(Operation.GroupChat, agents, topic, rounds) with { Targets = targets }, token);

    [Description("Transfer this task to another approved owner. Ends your turn.")]
    public async Task<AgentWorkflowResult> Handoff(string agent, string task, CancellationToken cancellationToken)
    {
        var plan = Create(Operation.Handoff, [agent], task);
        lock (_pending)
        {
            EnsureOpen();
            if (_pending.Count != 0) throw new InvalidOperationException("Wait for spawned tasks before handoff.");
            _closed = true;
        }
        var result = await ExecuteAsync(_callId(), plan, cancellationToken).ConfigureAwait(false);
        if (result.Messages.Any(m => m.Error != null))
        {
            lock (_pending) _closed = false;
            return result;
        }
        Transfer = result;
        _endTurn?.Invoke();
        return result;
    }

    private void EnsureOpen()
    {
        if (_closed) throw new InvalidOperationException("This manager turn has ended.");
    }

    private Plan Create(Operation kind, string[] agents, string task, int rounds = 1)
    {
        lock (_pending) EnsureOpen();
        ArgumentException.ThrowIfNullOrWhiteSpace(task);
        ArgumentNullException.ThrowIfNull(agents);
        if (agents.Length is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(agents));
        if (rounds is < 1 or > MaxGroupChatRounds || agents.Length * rounds > 64)
            throw new ArgumentOutOfRangeException(nameof(rounds), $"A discussion allows 1 to {MaxGroupChatRounds} rounds and at most 64 turns.");
        var names = agents.ToArray();
        if (names.Any(name => string.IsNullOrWhiteSpace(name) || !_agents.ContainsKey(name)))
            throw new ArgumentException("Participants must be approved agents.", nameof(agents));
        if (names.Where(_graphs.Contains).Distinct().Count() != names.Count(_graphs.Contains))
            throw new ArgumentException("Graph participants must be distinct.", nameof(agents));
        if (kind is Operation.Handoff or Operation.GroupChat && names.Any(_graphs.Contains))
            throw new ArgumentException("Graph agents support Spawn and Fanout only.");
        if (kind == Operation.Handoff && _workers.Contains(names[0]))
            throw new ArgumentException("This agent cannot take ownership.", nameof(agents));
        if (kind == Operation.Handoff && names[0] == _owner)
            throw new ArgumentException("Handoff requires a different owner.", nameof(agents));
        return new(kind, _owner, names, task, rounds);
    }

    private Task<AgentWorkflowResult> ExecuteAsync(string id, Plan request, CancellationToken token) =>
        _context.RunChildAsync<Plan, AgentWorkflowResult>(id, "agent-workflow:v1",
            _ => ValueTask.FromResult(request), (builder, saved) =>
            {
                if (saved with { Agents = request.Agents, Tasks = request.Tasks, Targets = request.Targets } != request ||
                    !saved.Agents.SequenceEqual(request.Agents) || !(saved.Tasks ?? []).SequenceEqual(request.Tasks ?? []) ||
                    !(saved.Targets ?? []).SequenceEqual(request.Targets ?? []))
                    throw new PregelException("agent_call_mismatch", "A tool call ID was reused with different arguments.");
                return Build(builder, saved);
            }, token).AsTask();

    private PregelVariable<AgentWorkflowResult> Build(PregelGraphBuilder graph, Plan plan)
    {
        var history = graph.TopicChannel<AgentMessage>("messages", accumulate: true);
        var owner = plan.Kind == Operation.Handoff ? plan.Agents[0] : plan.Owner;
        var output = graph.Output("result", new AgentWorkflowResult(owner, []));
        var start = graph.Node("start", (_, _) => ValueTask.CompletedTask);
        graph.SetEntry(start);
        var join = graph.Node("collect", (context, _) =>
        {
            var replies = context.Read(history);
            context.Write(output, new AgentWorkflowResult(replies.Any(m => m.Error != null) ? plan.Owner : owner, replies));
            return ValueTask.CompletedTask;
        });

        // All fanout branches have exactly one step, so the next BSP barrier joins all replies.
        var previous = start;
        var numbered = plan.Targets != null || plan.Agents.Distinct().Count() != plan.Agents.Length;
        for (var i = 0; i < plan.Rounds * plan.Agents.Length; i++)
        {
            var name = plan.Agents[i % plan.Agents.Length];
            var handler = _agents[name];
            var seat = i % plan.Agents.Length + 1;
            var round = i / plan.Agents.Length + 1;
            var task = plan.Tasks?[i] ?? plan.Task;
            var assignment = plan.Tasks != null ? task : numbered
                ? $"You are participant {seat} of {plan.Agents.Length}. If there are numbered assignments, take assignment {seat}.\n{plan.Task}"
                : plan.Task;
            if (plan.Kind == Operation.GroupChat) assignment = $"Round {round} of {plan.Rounds}. " + assignment;
            var speaker = graph.Node($"turn-{i:D3}", async (context, token) =>
            {
                var turn = new AgentTurn(name, assignment, context.Read(history), context)
                {
                    SpeakerSeat = plan.Kind == Operation.GroupChat ? seat : null,
                    Seat = seat, Round = round, Rounds = plan.Rounds, Assignment = task,
                    Execution = plan.Targets?[seat - 1] ?? plan.Execution
                };
                AgentMessage reply;
                try { reply = new(name, await handler(turn, token).ConfigureAwait(false)) { Execution = turn.Execution }; }
                catch (AgentTaskException error) when (!token.IsCancellationRequested)
                {
                    reply = new(name, error.Message) { Error = error.Code };
                }
                token.ThrowIfCancellationRequested();
                context.Write(history, numbered ? reply with { Seat = seat } : reply);
            });
            graph.AddEdge(previous, speaker);
            if (plan.Kind == Operation.Fanout) graph.AddEdge(speaker, join);
            else previous = speaker;
        }
        if (plan.Kind != Operation.Fanout) graph.AddEdge(previous, join);
        return output;
    }

    public async ValueTask DisposeAsync()
    {
        Task<AgentWorkflowResult>[] remaining;
        CancellationTokenSource[] stops;
        lock (_pending)
        {
            _closed = true;
            remaining = _pending.Values.ToArray();
            stops = _spawnStops.Values.ToArray();
        }
        foreach (var stop in stops)
        {
            try { await stop.CancelAsync().ConfigureAwait(false); } catch { }
        }
        try { await Task.WhenAll(remaining).ConfigureAwait(false); }
        catch when (remaining.Length > 0) { }
        finally { foreach (var stop in stops) stop.Dispose(); }
    }
}
