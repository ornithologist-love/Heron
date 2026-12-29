using System.Text.Json.Nodes;

namespace HeronAI.Facade;

public sealed partial class AIProductRuntime
{
    public Task<JsonNode> DockOrchestrationAsync(string sessionID, string? node = null, CancellationToken token = default) =>
        SettingsAsync("sidebar/orchestration/" + Uri.EscapeDataString(sessionID) +
            (node == null ? "" : "?node=" + Uri.EscapeDataString(node)), token);
}
