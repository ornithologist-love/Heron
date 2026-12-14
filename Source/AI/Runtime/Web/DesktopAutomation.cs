using System.Text.Json;
using Microsoft.Extensions.AI;

// The desktop is the sole task owner. Only a local foreground turn can request an action.
internal sealed class DesktopAutomation(Bridge bridge, Workspaces workspaces, WebChat chat)
{
    public IEnumerable<AIFunction> Tools()
    {
        yield return new ApprovalRequiredAIFunction(AIFunctionFactory.Create(ListAsync, name: "list_automations",
            description: "List desktop task IDs, titles and run states. No scripts or parameters."));
        if (chat.Permission == "read-only") yield break;
        yield return new ApprovalRequiredAIFunction(AIFunctionFactory.Create(CreateAsync, name: "create_ai_task",
            description: "Save a manual read-only AI task using this session's workspace and model. Does not start it."));
        if (chat.Permission == WebChat.FullAccess)
            yield return new ApprovalRequiredAIFunction(AIFunctionFactory.Create(StartAsync, name: "run_automation",
                description: "Start a saved desktop task with its configured permissions. Supply exact ID and title from list_automations. Returns run ID without waiting."));
    }

    private Task<JsonElement> ListAsync(CancellationToken token) => Ask(new { action = "list" }, token);

    private Task<JsonElement> CreateAsync(string name, string prompt, CancellationToken token)
    {
        if (chat.Permission == "read-only") throw new UnauthorizedAccessException();
        var workspace = workspaces.List().First(w => w.Path == chat.Document.Workspace);
        return Ask(new { action = "create", name, prompt, workspace = workspace.ID, model = chat.Document.Model }, token);
    }

    private Task<JsonElement> StartAsync(string taskId, string name, CancellationToken token)
    {
        if (chat.Permission != WebChat.FullAccess) throw new UnauthorizedAccessException();
        return Ask(new { action = "start", taskId, name }, token);
    }

    private async Task<JsonElement> Ask(object data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await foreach (var frame in bridge.RequestAsync("desktopAutomation", data, deadline.Token))
            return frame.GetProperty("result");
        throw new IOException("自动化宿主没有响应。");
    }
}
