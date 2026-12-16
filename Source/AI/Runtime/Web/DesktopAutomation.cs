using System.Text.Json;
using Microsoft.Extensions.AI;

// The desktop is the sole task owner. An unattended turn may only inspect or stop its own schedule.
internal sealed class DesktopAutomation(Bridge bridge, Workspaces workspaces, WebChat chat, ScheduledTurn? origin)
{
    public IEnumerable<AIFunction> Tools()
    {
        if (origin != null)
        {
            yield return AIFunctionFactory.Create((CancellationToken token) =>
                Ask(new { action = "current", origin.TaskID, origin.RunID }, token), name: "list_schedules",
                description: "Read only the schedule that started this turn.");
            yield return AIFunctionFactory.Create((CancellationToken token) =>
                Ask(new { action = "stopSelf", origin.TaskID, origin.RunID }, token), name: "cancel_schedule",
                description: "Disable future triggers of this task when the requested stop condition is met. This turn continues.");
            yield break;
        }
        yield return AIFunctionFactory.Create((CancellationToken token) =>
            Ask(new { action = "schedules", sessionID = chat.Document.ID }, token), name: "list_schedules",
            description: "List AI schedules for this session and independent AI jobs.");
        yield return new ApprovalRequiredAIFunction(AIFunctionFactory.Create(ScheduleAsync, name: "create_schedule",
            description: "Schedule a read-only AI prompt. mode: existing or new. frequency: interval (minutes), once (local yyyy-MM-dd and HH:mm), daily, weekly (ISO weekday 1..7), monthly (day 1..31)."));
        yield return new ApprovalRequiredAIFunction(AIFunctionFactory.Create(UpdateAsync, name: "update_schedule",
            description: "Update a schedule's prompt, enabled state or interval in minutes."));
        yield return new ApprovalRequiredAIFunction(AIFunctionFactory.Create((string taskID, CancellationToken token) =>
            ChangeAsync(taskID, false, null, null, token), name: "cancel_schedule",
            description: "Disable this AI schedule without removing its history."));
        var list = AIFunctionFactory.Create(ListAsync, name: "list_automations",
            description: "List desktop automation task IDs, titles and run states. No scripts or parameters. This does not discover tools or search the web.");
        yield return chat.Permission == WebChat.FullAccess ? list : new ApprovalRequiredAIFunction(list);
        if (chat.Permission == "read-only") yield break;
        yield return new ApprovalRequiredAIFunction(AIFunctionFactory.Create(CreateAsync, name: "create_ai_task",
            description: "Save a manual read-only AI task using this session's workspace and model. Does not start it."));
        if (chat.Permission == WebChat.FullAccess)
            yield return new ApprovalRequiredAIFunction(AIFunctionFactory.Create(StartAsync, name: "run_automation",
                description: "Start a saved desktop task with its configured permissions. Supply exact ID and title from list_automations. Returns run ID without waiting."));
    }

    private Task<JsonElement> ScheduleAsync(string name, string prompt, string mode, string frequency,
        int? minutes = null, string? date = null, string? time = null, int? day = null, CancellationToken token = default)
    {
        var workspace = workspaces.List().First(w => w.Path == chat.Document.Workspace);
        return Ask(new { action = "schedule", name, prompt, mode, frequency, minutes, date, time, day,
            workspace = workspace.ID, model = chat.Document.Model, sessionID = chat.Document.ID }, token);
    }

    private Task<JsonElement> UpdateAsync(string taskID, bool? enabled = null, string? prompt = null, int? minutes = null,
        CancellationToken token = default) => ChangeAsync(taskID, enabled, prompt, minutes, token);

    private Task<JsonElement> ChangeAsync(string taskID, bool? enabled, string? prompt, int? minutes, CancellationToken token) =>
        Ask(new { action = "update", sessionID = chat.Document.ID, taskID, enabled, prompt, minutes }, token);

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
