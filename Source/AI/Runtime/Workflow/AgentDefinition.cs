using System.Text.Json.Serialization;
using Heron.Pregel;

namespace Heron.AI.Workflow;

[JsonConverter(typeof(JsonStringEnumConverter<AgentAccess>))]
public enum AgentAccess { ReadOnly, WorkspaceWrite, FullAccess }

[JsonConverter(typeof(JsonStringEnumConverter<AgentLifetime>))]
public enum AgentLifetime { Persistent, Ephemeral }

/// <summary>Names a host-registered model or external executor. Contains no credentials or commands.</summary>
public sealed record AgentExecution(string? Provider = null, string? External = null, string? ReasoningEffort = null);

public sealed record AgentDefinition(string Name, string Instructions, AgentAccess Access = AgentAccess.ReadOnly,
    string[]? AllowedTools = null, string? Model = null, int? TokenQuota = null, PregelMutexRule[]? MutexRules = null,
    string? DisplayName = null, string? Description = null, string? Avatar = null,
    AgentExecution? Execution = null, AgentLifetime Lifetime = AgentLifetime.Persistent,
    string[]? Skills = null, string[]? Delegates = null)
{
    public bool Writable => Access is AgentAccess.WorkspaceWrite or AgentAccess.FullAccess;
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
