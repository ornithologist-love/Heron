namespace Heron.Pregel;

// The serialized condition descriptions are part of the graph fingerprint.
public enum PregelRoutePhase
{
    BeforeNode,
    AfterNode,
}

public sealed record PregelRouteDestination(string Kind, NodeId? NodeId = null, string? SkipReason = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Key = null);
public sealed record PregelRouteDefinition(PregelRoutePhase Phase, IReadOnlyList<PregelRouteDestination> Destinations);

public sealed partial class PregelGraphBuilder
{
    private readonly Dictionary<NodeId, PregelNodeCondition> _nodeConditions = [];
    private readonly Dictionary<NodeId, Func<PregelNodeContext, bool>> _returnConditions = [];

    internal void ConfigureReturnIf(NodeRef<PregelUnit> node, Func<PregelNodeContext, bool> predicate)
    {
        EnsureOwned(node.Runtime);
        ArgumentNullException.ThrowIfNull(predicate);
        if (!_returnConditions.TryAdd(node.Id, predicate))
            throw new InvalidOperationException($"Node '{node.Id}' already has a ReturnIf condition.");
    }

    private IReadOnlyList<PregelRouteDefinition> DescribeConditions(NodeId node)
    {
        var condition = _nodeConditions.GetValueOrDefault(node);
        var hasReturnIf = _returnConditions.ContainsKey(node);
        if (condition is null && !hasReturnIf) return [];

        var routes = new List<PregelRouteDefinition>(2);
        if (condition is not null)
            routes.Add(new(PregelRoutePhase.BeforeNode, Array.AsReadOnly<PregelRouteDestination>(
                [new("continue"), new("skip", SkipReason: condition.SkipReason)])));
        if (hasReturnIf)
            routes.Add(new(PregelRoutePhase.AfterNode, Array.AsReadOnly<PregelRouteDestination>(
                [new("continue"), new("end")])));
        return routes.AsReadOnly();
    }
}
