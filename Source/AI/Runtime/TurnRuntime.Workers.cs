using System.Collections.Concurrent;
using System.Text.Json;
using Heron.AI.Workflow;
using Microsoft.Extensions.AI;

internal sealed partial class TurnRuntime
{
    private sealed record SpawnBinding(string? Worker, ChildSession? Previous, string? Checkpoint);
    private readonly ConcurrentDictionary<string, SpawnBinding> _bindings = new(StringComparer.Ordinal);
    private SpawnBinding? ActiveSpawn => CurrentCall is { Name: "Spawn" or "ContinueAgent" } call
        ? _bindings.GetValueOrDefault(call.CallId) : null;

    // A worker name is local to its parent. Never use a model-supplied string as a file name or CLI thread ID.
    private string WorkerRouteKey(string role) => TurnStore.Hash(new
    {
        role, _catalog.Roles[role].Execution, workspace = direct?.Workspace ?? web?.Workspace,
        roots = direct?.AdditionalRoots,
        route = WorkerRoute(role) ?? _catalog.Routes.GetValueOrDefault(role)?.ID ?? (browser as BrowserRun)?.Agent?.SessionKey ??
            TurnStore.Hash(new { direct?.Provider.ID, direct?.Provider.Endpoint, direct?.Provider.API, model = _catalog.Roles[role].Model ?? model })
    });

    private void SaveChild(string id, string role, JsonElement session)
    {
        var binding = ActiveSpawn;
        var previous = binding?.Previous;
        var worker = binding?.Worker;
        store.SaveChild(new(id, role, store.ID, worker == null ? SessionRoute(role) : WorkerRouteKey(role),
            worker, previous?.Thread ?? previous?.ID ?? id, worker == null ? 0 : (previous?.Revision ?? 0) + 1), session);
    }

    private AIFunction[] BindWorkers(AgentWorkflowTools tools, IReadOnlyDictionary<string, AgentHandler> roster,
        bool taskFirst, ref string instructions)
    {
        bool Persistent(string name) => roster.ContainsKey(name) &&
            _catalog.Roles.TryGetValue(name, out var definition) && definition.Lifetime == AgentLifetime.Persistent;
        var children = store.Previous.Children ?? [];
        var named = children.Where(c => c.Worker != null).ToDictionary(c => c.Worker!, StringComparer.Ordinal);
        var saved = children.Where(c => c.Worker == null && Persistent(c.Agent) && c.Route == SessionRoute(c.Agent))
            .ToDictionary(c => c.ID, StringComparer.Ordinal);
        var busy = new HashSet<string>(StringComparer.Ordinal);

        string Start(string agent, string task, string? worker, ChildSession? previous, CancellationToken token)
        {
            var id = CurrentCall!.CallId;
            var checkpoint = worker == null ? null : TurnStore.Hash(new { turn = store.ID, worker, call = id });
            if (!_bindings.TryAdd(id, new(worker, previous, checkpoint)))
                throw new InvalidOperationException("Duplicate spawn call.");
            try { return tools.Spawn(agent, task, token); }
            catch { _bindings.TryRemove(id, out _); throw; }
        }

        string Spawn(string task, CancellationToken cancellationToken, string? agent = null, string? worker = null, string? target = null)
        {
            var fallback = taskFirst ? "implementer" : null;
            if (target != null)
            {
                if (worker != null) throw new ArgumentException("A per-task execution target requires a fresh child; omit worker.");
                var name = agent ?? fallback;
                if (name == null || !roster.ContainsKey(name) || !CanChooseTarget(name))
                    throw new ArgumentException("Choose an approved built-in role for a per-task execution target.");
                return tools.SpawnOn(name, task, DescribeTarget(RequireTarget(target)), cancellationToken);
            }
            if (worker == null) return tools.Spawn(agent ?? fallback ?? throw new ArgumentException("Choose an agent."), task, cancellationToken);
            if (worker.Length is < 1 or > 48 || worker.Any(c => !char.IsLetterOrDigit(c) && c is not ('-' or '_')))
                throw new ArgumentException("A worker name accepts 1–48 letters, digits, hyphens or underscores.");
            lock (busy)
            {
                var last = named.GetValueOrDefault(worker);
                agent ??= last?.Agent ?? fallback;
                if (agent == null || !Persistent(agent))
                    throw new ArgumentException("Choose an available persistent agent to name a worker.");
                if (last != null && (last.Agent != agent || last.Route != WorkerRouteKey(agent)))
                    throw new ArgumentException("Worker role, workspace or executor changed. Pick a new name.");
                if (!busy.Add(worker)) throw new InvalidOperationException("Worker already in use. Wait for its task first.");
                try { return Start(agent, task, worker, last, cancellationToken); }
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

        var targets = TargetRoutes.Length != 0 && roster.Keys.Any(CanChooseTarget);
        var original = taskFirst ? tools.WithDefaultWorker("implementer") : tools.Functions;
        var available = original.Select(f => f.Method.Name switch
        {
            nameof(Spawn) => AIFunctionFactory.Create(Spawn, name: nameof(Spawn), description:
                "Start one task. Optional worker names a persistent child for later tasks in this conversation. " +
                "Reuse its name after Wait to resume its context. Omit worker for a fresh child. Return the task ID to Wait." +
                (taskFirst ? " The default agent is implementer." : " Specify agent for new workers.") +
                (targets ? " For an explicitly requested execution target, set target to its exact ID from ListAgentTargets and omit worker. The role still determines capabilities."
                    : " An explicit target is unavailable in this turn; requests that specify one are rejected.")),
            nameof(Wait) => AIFunctionFactory.Create(Wait, name: nameof(Wait), description: "Collect a Spawn or ContinueAgent task by ID. Releases the worker for reuse."),
            _ => AIFunctionFactory.Create(f)
        }).ToList();
        if (targets)
        {
            available.Add(AIFunctionFactory.Create(ListAgentTargets, name: nameof(ListAgentTargets), description:
                "Find available models and registered executors for a one-off Spawn. Search by provider, model or executor name. " +
                "Returns up to 25 targets per page (optional offset), including the exact execution.id to pass as target."));
            instructions += " When the user asks to delegate to a specific model or executor, look it up with ListAgentTargets. " +
                "If it uniquely matches, call Spawn with that exact target ID and then Wait. " +
                "If ambiguous ask which target they mean; if unavailable or the dispatch fails, report it without doing the task yourself or substituting a different target. " +
                "Use the execution receipt from Wait to tell the user what ran.";
        }
        else instructions += " If the user explicitly requires a model or executor you cannot select, report that limit without substituting or doing the task yourself.";
        var resumable = named.Values.Where(c => Persistent(c.Agent) && c.Route == WorkerRouteKey(c.Agent)).ToList();
        if (resumable.Count != 0)
            instructions += " Resume named workers with Spawn(task, worker), then Wait. Available: " +
                string.Join(", ", resumable.Select(c => $"{c.Worker} ({c.Agent})")) + ".";
        if (saved.Count != 0)
        {
            instructions += " Use ContinueAgent(sessionId, task) to resume a previous child, then Wait on the returned task ID. " +
                "Available child sessions: " + string.Join(", ", saved.Values.Select(c => $"{c.Agent}={c.ID}"));
            available.Add(AIFunctionFactory.Create(ContinueAgent, name: nameof(ContinueAgent)));
        }
        return available.Select(f => (AIFunction)new Operation(f, direct == null, browser)).ToArray();
    }
}
