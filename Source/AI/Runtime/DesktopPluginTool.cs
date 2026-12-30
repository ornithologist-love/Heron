using Microsoft.Extensions.AI;
using System.Text.Json;

internal sealed class DesktopPluginTool(Bridge bridge, string workspace, JsonElement schema, bool remote, Func<WorkspaceImage?> images) : AIFunction
{
    public override string Name => schema.GetProperty("name").GetString()!;
    public override string Description => schema.GetProperty("description").GetString()!;
    public override JsonElement JsonSchema => schema.GetProperty("parameters");

    internal static async Task<AIFunction[]> ListAsync(Bridge bridge, string workspace, bool readOnly, bool remote, Func<WorkspaceImage?> images, HashSet<string> visible, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await foreach (var frame in bridge.RequestAsync("desktopTools", new { action = "list", workspace, remote }, deadline.Token))
            {
                var tools = new List<AIFunction>();
                foreach (var item in frame.GetProperty("result").EnumerateArray())
                {
                    if (remote && (!item.TryGetProperty("allowRemote", out var allowed) || !allowed.GetBoolean())) continue;
                    var tool = new DesktopPluginTool(bridge, workspace, item, remote, images);
                    if (item.TryGetProperty("alwaysVisible", out var direct) && direct.GetBoolean()) visible.Add(tool.Name);
                    if (item.GetProperty("readOnly").GetBoolean()) tools.Add(tool);
                    else if (!readOnly) tools.Add(new ApprovalRequiredAIFunction(tool));
                }
                return tools.ToArray();
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        catch (InvalidOperationException) { }
        return [];
    }

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(31));
        var request = new Dictionary<string, object?>
        {
            ["action"] = "invoke", ["workspace"] = workspace, ["id"] = schema.GetProperty("id"),
            ["name"] = Name, ["arguments"] = arguments
        };
        if (remote) request["remote"] = true;
        await foreach (var frame in bridge.RequestAsync("desktopTools", request, deadline.Token))
        {
            var result = frame.GetProperty("result");
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("screenshot", out var shot) ||
                shot.ValueKind != JsonValueKind.Object || !shot.TryGetProperty("imageBase64", out var png))
                return result;

            // Keep bytes and host temp file paths out of tool transcripts. Never open a plugin-supplied path.
            var output = result.EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value);
            var metadata = shot.EnumerateObject().Where(p => p.Name is not ("imageBase64" or "path"))
                .ToDictionary(p => p.Name, p => (object)p.Value);
            var attached = false;
            var status = "Screenshot unavailable. Retry with a smaller max_edge.";
            if (images() is not { } queue) status = "Image input unavailable for this model or role.";
            else if (png.ValueKind == JsonValueKind.String && png.TryGetBytesFromBase64(out var data))
                status = queue.Attach("screenshot.png", data, out attached);
            metadata["image_status"] = status;
            metadata["image_attached"] = attached;
            output["screenshot"] = metadata;
            return JsonSerializer.SerializeToElement(output);
        }
        throw new InvalidOperationException("Missing desktop tool result.");
    }
}
