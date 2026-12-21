using Microsoft.Extensions.AI;
using System.Text.Json;

internal sealed class DesktopPluginTool(Bridge bridge, string workspace, JsonElement schema) : AIFunction
{
    public override string Name => schema.GetProperty("name").GetString()!;
    public override string Description => schema.GetProperty("description").GetString()!;
    public override JsonElement JsonSchema => schema.GetProperty("parameters");

    internal static async Task<AIFunction[]> ListAsync(Bridge bridge, string workspace, bool readOnly, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await foreach (var frame in bridge.RequestAsync("desktopTools", new { action = "list", workspace }, deadline.Token))
            {
                var tools = new List<AIFunction>();
                foreach (var item in frame.GetProperty("result").EnumerateArray())
                {
                    var tool = new DesktopPluginTool(bridge, workspace, item);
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
        var request = new { action = "invoke", workspace, id = schema.GetProperty("id"), name = Name, arguments };
        await foreach (var frame in bridge.RequestAsync("desktopTools", request, deadline.Token))
            return frame.GetProperty("result");
        throw new InvalidOperationException("Missing desktop tool result.");
    }
}
