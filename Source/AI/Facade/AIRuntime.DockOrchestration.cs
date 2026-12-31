using System.Text.Json.Nodes;

namespace HeronAI.Facade;

public sealed partial class AIRuntime
{
    public Task<JsonNode> DockFleetOverviewAsync(CancellationToken token = default) =>
        SettingsAsync("sidebar/fleet-overview", token);

    public Task<JsonNode> DockOrchestrationAsync(string sessionID, string? node = null, CancellationToken token = default) =>
        SettingsAsync("sidebar/orchestration/" + Uri.EscapeDataString(sessionID) +
            (node == null ? "" : "?node=" + Uri.EscapeDataString(node)), token);
}
