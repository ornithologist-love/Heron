using System.Text.Json;

namespace Heron.AI.MAF;

// Implemented only by the trusted, packaged Web product adapter.
public sealed record AGUIModel(string Provider, string ProviderName, string Route, string Model,
    string ModelName, Uri Endpoint, IAGUIProtocol Protocol, int? Window = null, decimal? Credits = null,
    bool Recommended = false, AGUIEffort[]? Efforts = null, AGUISessionOption[]? Options = null,
    string? Description = null, string? ThreadScope = null, string? AccessBadge = null, int? PickerOrder = null);

public sealed record AGUIEffort(string ID, string Name, string? Description = null);
public sealed record AGUIOptionValue(string ID, string Label);
public sealed record AGUISessionOption(string ID, string Label, string Kind, JsonElement Default, AGUIOptionValue[]? Values = null)
{
    internal bool Accepts(JsonElement value) => Kind switch
    {
        "toggle" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "enum" => value.ValueKind == JsonValueKind.String && Values?.Any(v => v.ID == value.GetString()) == true,
        _ => false
    };
}

public sealed record AGUIInput(string Model, string RunID, string? ThreadID, string Message, string? Background,
    string Workspace, string? Effort, IReadOnlyDictionary<string, JsonElement> Options);

public interface IAGUIProtocol
{
    // Only a packaged adapter can opt in. Remote activity frames never invoke host tools.
    bool LocalHarness => false;
    // Mutate the POST's content and authentication, never its destination.
    void Prepare(HttpRequestMessage request, AGUIInput input);
    // Normalize to canonical AG-UI fields. Return default for an event to ignore.
    JsonElement Parse(JsonElement frame, string? eventType);
    bool DrainAfterDone => false;
    bool RequiresThreadID => false;
    string HTTPError(int status) => $"AG-UI 请求失败（HTTP {status}）。";
}

// Messages must be safe to show in chat and return to the parent agent.
public sealed class AGUIProviderException(string message) : Exception(message);
