using System.Collections.Concurrent;
using System.Text.Json;
using Heron.AI.Workflow;
using Microsoft.Extensions.AI;

internal sealed partial class TurnRuntime
{
    private sealed record SpawnBinding(string? Worker, ChildSession? Previous, string? Checkpoint, AgentExecutionReceipt? Execution);
    private readonly ConcurrentDictionary<string, SpawnBinding> _bindings = new(StringComparer.Ordinal);
    private SpawnBinding? ActiveSpawn => CurrentCall is { Name: "Spawn" or "ContinueAgent" } call
        ? _bindings.GetValueOrDefault(call.CallId) : null;

    // A worker name is local to its parent. Never use a model-supplied string as a file name or CLI thread ID.
    private string WorkerRouteKey(string role, AgentExecutionReceipt? execution = null) => TurnStore.Hash(new
    {
        role, _catalog.Roles[role].Execution, workspace = direct?.Workspace ?? web?.Workspace,
        roots = direct?.AdditionalRoots,
        route = execution?.ID ?? WorkerRoute(role) ?? _catalog.Routes.GetValueOrDefault(role)?.ID ?? (browser as BrowserRun)?.Agent?.SessionKey ??
            TurnStore.Hash(new { direct?.Provider.ID, direct?.Provider.Endpoint, direct?.Provider.API, model = _catalog.Roles[role].Model ?? model })
    });

    // Unnamed continuations also bind to workspace, provider endpoint/model and native executor.
    // A role's optional model name alone is not a session format or a route identity.
    private string SessionRoute(string role) => WorkerRouteKey(role);

    private void SaveChild(string id, string role, JsonElement session)
    {
        var binding = ActiveSpawn;
        var previous = binding?.Previous;
        var worker = binding?.Worker;
        var execution = binding?.Execution;
        store.SaveChild(new(id, role, store.ID, worker == null ? SessionRoute(role) : WorkerRouteKey(role, execution),
            worker, previous?.Thread ?? previous?.ID ?? id, worker == null ? 0 : (previous?.Revision ?? 0) + 1, execution), session);
    }

    private AIFunction[] BindWorkers(AgentWorkflowTools tools, IReadOnlyDictionary<string, AgentHandler> roster,
        bool taskFirst, ref string instructions, out string? dynamicNote)
    {
        bool Persistent(string name) => roster.ContainsKey(name) &&
            _catalog.Roles.TryGetValue(name, out var definition) && definition.Lifetime == AgentLifetime.Persistent;
        var children = store.Previous.Children ?? [];
        var named = children.Where(c => c.Worker != null).ToDictionary(c => c.Worker!, StringComparer.Ordinal);
        var saved = children.Where(c => c.Worker == null && Persistent(c.Agent) && c.Route == SessionRoute(c.Agent))
            .ToDictionary(c => c.ID, StringComparer.Ordinal);
        var busy = new HashSet<string>(StringComparer.Ordinal);

        string Start(string agent, string task, string? worker, ChildSession? previous, CancellationToken token,
            AgentExecutionReceipt? execution = null)
        {
            var id = CurrentCall!.CallId;
            var checkpoint = worker == null ? null : TurnStore.Hash(new { turn = store.ID, worker, call = id });
            if (!_bindings.TryAdd(id, new(worker, previous, checkpoint, execution)))
                throw new InvalidOperationException("Duplicate spawn call.");
            try { return tools.SpawnOn(agent, task, execution, token, worker); }
            catch { _bindings.TryRemove(id, out _); throw; }
        }

        string Spawn(string task, CancellationToken cancellationToken, string? agent = null, string? worker = null, string? target = null)
        {
            var fallback = taskFirst ? "implementer" : null;
            AgentExecutionReceipt? Target(string name, string? id)
            {
                if (id == null) return null;
                if (!roster.ContainsKey(name) || !CanChooseTarget(name))
                    throw new ArgumentException("Choose an approved built-in role for an explicit execution target.");
                return DescribeTarget(RequireTarget(id));
            }
            if (worker == null)
            {
                var name = agent ?? fallback ?? throw new ArgumentException("Choose an agent.");
                return tools.SpawnOn(name, task, Target(name, target), cancellationToken);
            }
            if (worker.Length is < 1 or > 48 || worker.Any(c => !char.IsLetterOrDigit(c) && c is not ('-' or '_')))
                throw new ArgumentException("A worker name accepts 1–48 letters, digits, hyphens or underscores.");
            lock (busy)
            {
                var last = named.GetValueOrDefault(worker);
                agent ??= last?.Agent ?? fallback;
                if (agent == null || !Persistent(agent))
                    throw new ArgumentException("Choose an available persistent agent to name a worker.");
                var execution = Target(agent, target ?? last?.Execution?.ID);
                if (last != null && (last.Agent != agent || last.Execution != execution || last.Route != WorkerRouteKey(agent, execution)))
                    throw new ArgumentException("Worker role, workspace or executor changed. Pick a new name.");
                if (!busy.Add(worker)) throw new InvalidOperationException("Worker already in use. Wait for its task first.");
                try { return Start(agent, task, worker, last, cancellationToken, execution); }
                catch { busy.Remove(worker); throw; }
            }
        }

        // Only Wait publishes a new revision within a running turn. A replay reads the same immutable checkpoint,
        // even if Pregel already committed the child and skipped its handler.
        async Task<AgentWorkflowResult> Wait(string taskId, CancellationToken cancellationToken)
        {
            var pending = _bindings.GetValueOrDefault(taskId);
            AgentWorkflowResult? result = null;
            try { return result = await tools.Wait(taskId, cancellationToken); }
            finally
            {
                lock (busy)
                {
                    if (pending != null && _bindings.TryRemove(taskId, out var binding) && binding.Worker is { } worker)
                    {
                        busy.Remove(worker);
                        if (result != null && result.Messages.All(m => m.Error == null))
                            named[worker] = store.SavedChild(binding.Checkpoint!);
                    }
                }
            }
        }

        string ContinueAgent(string sessionId, string task, CancellationToken cancellationToken) =>
            saved.TryGetValue(sessionId, out var last) ? Start(last.Agent, task, null, last, cancellationToken)
                : throw new ArgumentException("Unknown child session.");

        string[] Participants(string[]? agents, int count)
        {
            if (count is < 1 or > 16 || agents != null && agents.Length != count)
                throw new ArgumentException("Supply 1–16 participants with matching arrays.");
            return agents ?? Enumerable.Repeat(taskFirst ? "implementer" : throw new ArgumentException("Choose approved agent roles."), count).ToArray();
        }

        AgentExecutionReceipt[]? RouteParticipants(string[] names, string[]? ids)
        {
            if (ids == null) return null;
            if (ids.Length != names.Length || names.Any(name => string.IsNullOrWhiteSpace(name) || !roster.ContainsKey(name) || !CanChooseTarget(name)))
                throw new ArgumentException("Specify one execution target per approved built-in role.");
            return ids.Select(id => DescribeTarget(RequireTarget(id))).ToArray();
        }

        Task<AgentWorkflowResult> Fanout(CancellationToken cancellationToken, string[]? tasks = null, string[]? agents = null,
            string? task = null, string[]? targets = null)
        {
            var names = Participants(agents, targets?.Length ?? tasks?.Length ?? agents?.Length ?? 0);
            return tools.FanoutOn(names, task, tasks, RouteParticipants(names, targets), cancellationToken);
        }

        Task<AgentWorkflowResult> GroupChat(string topic, int rounds, CancellationToken cancellationToken,
            string[]? agents = null, string[]? targets = null)
        {
            var names = Participants(agents, targets?.Length ?? agents?.Length ?? 0);
            return tools.GroupChatOn(names, topic, rounds, RouteParticipants(names, targets), cancellationToken);
        }

        var targets = TargetRoutes.Length != 0 && roster.Keys.Any(CanChooseTarget);
        var original = taskFirst ? tools.WithDefaultWorker("implementer") : tools.Functions;
        var available = original.Select(f => f.Method.Name switch
        {
            nameof(Spawn) => AIFunctionFactory.Create(Spawn, name: nameof(Spawn), description:
                "Start one task. Optional worker names a persistent child for later tasks in this conversation. " +
                "Reuse its name after Wait to resume its context. Omit worker for a fresh child. Return the task ID to Wait." +
                (taskFirst ? " The default agent is implementer." : " Specify agent for new workers.") +
                (targets ? " For a requested model or executor, set target to its exact ID from ListAgentTargets. Set worker to retain that route and its context for multiple rounds."
                    : " An explicit target is unavailable in this turn; requests that specify one are rejected.")),
            nameof(Wait) => AIFunctionFactory.Create(Wait, name: nameof(Wait), description: "Collect a Spawn or ContinueAgent task by ID. Releases the worker for reuse."),
            nameof(Fanout) => AIFunctionFactory.Create(Fanout, name: nameof(Fanout), description:
                "Run independent tasks in parallel. Give one shared task or arrays of tasks and participants. " +
                "For explicit execution, supply targets as ordered IDs from ListAgentTargets, one per participant."),
            nameof(GroupChat) => AIFunctionFactory.Create(GroupChat, name: nameof(GroupChat), description:
                "Discuss a topic in participant order for 1–6 rounds, at most 64 turns. Succeeding speakers receive earlier replies. " +
                "Specify agents or ordered execution targets from ListAgentTargets. Repeat a target to give it multiple independent seats."),
            _ => AIFunctionFactory.Create(f)
        }).ToList();
        if (targets)
        {
            available.Add(AIFunctionFactory.Create(ListAgentTargets, name: nameof(ListAgentTargets), description:
                "Find available models and registered executors for Spawn, Fanout and GroupChat. Search by provider, model or executor name. " +
                "Returns up to 25 targets per page (optional offset), including the exact execution.id to pass as target."));
        }
        else instructions += " If the user explicitly requires a model or executor you cannot select, report that limit without substituting or doing the task yourself.";
        var dynamicParts = new List<string>();
        var resumable = named.Values.Where(c => Persistent(c.Agent) && c.Route == WorkerRouteKey(c.Agent, c.Execution) &&
            (c.Execution == null || TargetRoutes.Any(route => route.ID == c.Execution.ID && AvailableTarget(route)))).ToList();
        if (resumable.Count != 0)
            dynamicParts.Add("Resume named workers with Spawn(task, worker), then Wait. Available: " +
                string.Join(", ", resumable.Select(c => c.Execution is { } route
                    ? $"{c.Worker} ({route.Provider}/{route.Model ?? route.Executor})" : $"{c.Worker} ({c.Agent})")) + ".");
        if (saved.Count != 0)
        {
            dynamicParts.Add("Use ContinueAgent(sessionId, task) to resume a previous child, then Wait on the returned task ID. " +
                "Available child sessions: " + string.Join(", ", saved.Values.Select(c => $"{c.Agent}={c.ID}")));
            available.Add(AIFunctionFactory.Create(ContinueAgent, name: nameof(ContinueAgent)));
        }
        dynamicNote = dynamicParts.Count == 0 ? null : string.Join(" ", dynamicParts);
        return available.Select(f => (AIFunction)new Operation(f, direct == null, browser)).ToArray();
    }
}
