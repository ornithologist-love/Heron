using System.Text.Json;

namespace Heron.ClientFramework.Abstractions;

/// <summary>The local host supplies the workspace separately from model-controlled arguments.</summary>
public sealed record ClientAgentTool(string Name, string Description, JsonElement Parameters,
    Func<string, JsonElement, CancellationToken, Task<JsonElement>> InvokeAsync, bool ReadOnly = false)
{
    public bool AllowRemote { get; init; }
    public bool AlwaysVisible { get; init; }
}

public interface IClientToolRegistration
{
    IDisposable RegisterTool(ClientAgentTool tool);
}

public static class ClientToolExtensions
{
    public static IDisposable RegisterTool(this IClientPluginContext context, ClientAgentTool tool) =>
        ((IClientToolRegistration)context).RegisterTool(tool);
}

/// <summary>Granted to the AI adapter only. Descriptors contain no plugin objects.</summary>
public interface IClientToolCatalog
{
    Task<JsonElement> DispatchAsync(JsonElement request, CancellationToken token);
}
