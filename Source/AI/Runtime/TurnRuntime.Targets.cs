using System.Text.RegularExpressions;
using Heron.AI.Workflow;

internal sealed partial class TurnRuntime
{
    // The host snapshots registered routes only for local, interactive turns. Never accept endpoints or commands from a tool call.
    private ChannelModel[] TargetRoutes => browser is BrowserRun { LocalAgents: true } local &&
        direct is { Interactive: true, Scheduled: false, NoTools: false, Restricted: false }
        ? local.AgentRoutes : [];

    private static bool AvailableTarget(ChannelModel route) => !route.Gateway && (route.Agent switch
    {
        { Protocol: "codex" or "acp", Command: { } command } => File.Exists(command),
        { Adapter: not null } => true,
        not null => false,
        _ => route.Identity?.Available ?? (route.Login?.SignedIn == true || route.Provider.Endpoint.IsLoopback ||
            !string.IsNullOrWhiteSpace(route.Provider.Key()))
    });

    private static AgentExecutionReceipt DescribeTarget(ChannelModel route) => new(route.ID, route.Provider.ID,
        route.Agent == null ? route.Provider.Model : route.Agent.Model, route.Agent?.ID, route.Agent?.Protocol);

    // Custom and plugin roles keep their own execution policy, including the requirement to inherit the model.
    private bool CanChooseTarget(string name) => _catalog.IsBuiltIn(name);

    private ChannelModel RequireTarget(string id) => TargetRoutes.FirstOrDefault(route => route.ID == id && AvailableTarget(route))
        ?? throw new AgentTaskException("agent_unavailable", "The requested execution target is unavailable for this turn. No substitute was started.");

    private static string TargetSearchKey(string text) => Regex.Replace(text.ToLowerInvariant(), @"[^\p{L}\p{N}]", "");

    private object ListAgentTargets(string? query = null, int offset = 0)
    {
        if (offset < 0 || query is { Length: > 256 }) throw new ArgumentException("Invalid target search.");
        var terms = (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(TargetSearchKey).Where(term => term.Length != 0).ToArray();
        var matches = TargetRoutes.Where(route =>
        {
            var key = TargetSearchKey(string.Join(" ", route.Provider.ID, route.ProviderName, route.Provider.Model,
                route.ModelName, route.Agent?.ID, route.Agent?.Model, route.Agent?.Protocol));
            return terms.All(term => key.Contains(term, StringComparison.Ordinal));
        }).Where(AvailableTarget).ToArray();
        return new
        {
            total = matches.Length,
            targets = matches.Skip(offset).Take(25).Select(route => new
            {
                execution = DescribeTarget(route),
                providerName = route.ProviderName ?? route.Provider.ID,
                modelName = route.ModelName ?? route.Provider.Model
            }).ToArray()
        };
    }
}
