using System.Text.Json.Serialization;
using Heron.Pregel;

namespace Heron.AI.Workflow;

[JsonConverter(typeof(JsonStringEnumConverter<AgentAccess>))]
public enum AgentAccess { ReadOnly, WorkspaceWrite }

public sealed record AgentRoleDefinition(string Name, string Instructions, AgentAccess Access = AgentAccess.ReadOnly,
    string[]? AllowedTools = null, string? Model = null, int? TokenQuota = null, PregelMutexRule[]? MutexRules = null)
{
    public bool Writable => Access == AgentAccess.WorkspaceWrite;
    public bool Allows(string tool) => AllowedTools == null || AllowedTools.Contains(tool, StringComparer.Ordinal);
}

/// <summary>Trusted in-process modules register versioned graphs before opening a turn.</summary>
public static class AgentGraphRegistry
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, AgentGraphDefinition> Registered = new();
    public static void Register(AgentGraphDefinition graph)
    {
        if (!Registered.TryAdd(graph.Name, graph)) throw new InvalidOperationException("Duplicate graph agent.");
    }
    public static AgentGraphDefinition[] Snapshot() => Registered.Values.OrderBy(g => g.Name, StringComparer.Ordinal).ToArray();
}

public sealed record AgentGraphInput(PregelRunId RootRunId, string Task, AgentMessage[] History);

/// <summary>Bind a trusted graph factory to the active turn. Only the assignment is supplied by the model.</summary>
public sealed record AgentGraphDefinition(string Name, string GraphId, string Description,
    Func<PregelGraphBuilder, AgentGraphInput, PregelVariable<string>> Build)
{
    public static AgentGraphDefinition FromGraph<TInput, TOutput>(string name, string graphId, string description,
        PregelGraph<TInput, TOutput> graph, Func<AgentGraphInput, TInput> bind, Func<TOutput, string> project) =>
        new(name, graphId, description, (builder, input) => graph.BindChild(builder, bind(input), "", project));

    public AgentHandler Bind(PregelNodeContext parent) => async (turn, token) =>
    {
        var input = new AgentGraphInput(parent.RunId, turn.Task, turn.History.ToArray());
        return await turn.Context.RunChildAsync<AgentGraphInput, string>("delegate", GraphId,
            _ => ValueTask.FromResult(input), (graph, saved) =>
            {
                if (saved.RootRunId != input.RootRunId || saved.Task != input.Task || !saved.History.SequenceEqual(input.History))
                    throw new PregelException("agent_graph_mismatch", "Delegated graph input changed on replay.");
                return Build(graph, saved);
            }, token).ConfigureAwait(false);
    };
}
