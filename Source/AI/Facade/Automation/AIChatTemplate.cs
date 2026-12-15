using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Heron.Pregel;
using Heron.Pregel.Automation;
using System.Net.Http;

namespace HeronAI.Facade;

// Use the running Web host so approvals, history and cancellation belong to the same session.
internal sealed class AIChatTemplate(AiProductRuntime runtime, AutomationHost host, Func<string, Task> open)
    : IAutomationTemplate, IAutomationSessionNavigation, IDisposable
{
    private IDisposable? _registration;
    public IDisposable Register()
    {
        _registration = host.RegisterTemplate(this);
        runtime.EventReceived += Receive;
        host.Changed += Changed;
        Changed();
        return this;
    }

    public void Dispose()
    {
        host.Changed -= Changed;
        runtime.EventReceived -= Receive;
        Interlocked.Exchange(ref _registration, null)?.Dispose();
    }

    private void Changed()
    {
        var now = DateTimeOffset.UtcNow;
        var schedules = host.GetTasks(Template)
            .Where(t => t.ScheduleEnabled && Existing(t) && t.ValidateSchedules() == null &&
                t.NextScheduleOccurrence(now) != DateTimeOffset.MaxValue)
            .GroupBy(t => t.Parameter("sessionID"))
            .ToDictionary(g => g.Key, g => g.Select(t => new { id = t.Id, label = t.DisplayName, schedule = t.ScheduleSummary }).ToArray());
        runtime.UpdateSessionSchedules(schedules);
    }

    public Task OpenSessionAsync(string sessionID) => open(sessionID);
    private void Receive(JsonElement message)
    {
        if (message.TryGetProperty("event", out var name) && name.GetString() == "session-archived")
        {
            var session = message.GetProperty("sessionID").GetString();
            foreach (var task in host.GetTasks(Template).Where(t => t.ScheduleEnabled && Existing(t) && t.Parameter("sessionID") == session))
            {
                try { host.Save(task with { ScheduleEnabled = false }); }
                catch (Exception error) { System.Diagnostics.Trace.TraceError("无法暂停会话计划 {0}: {1}", task.Id, error.Message); }
            }
            return;
        }
        if (!message.TryGetProperty("kind", out var kind) || kind.GetString() != "desktopAutomation") return;
        var id = message.GetProperty("id").GetInt32();
        object reply;
        try { reply = new { id, result = Dispatch(host, message.GetProperty("data")), done = true }; }
        catch (Exception) { reply = new { id, error = "操作未完成，请检查任务名称、参数和当前执行状态。", done = true }; }
        try { runtime.Send(JsonSerializer.Serialize(reply)); }
        catch (Exception error) when (error is IOException or InvalidOperationException) { }
    }
    private const string Template = "heron.ai.chat";
    public string Id => Template;

    internal static object Dispatch(AutomationHost host, JsonElement input)
    {
        string Required(string key, int limit = 256) => input.GetProperty(key).GetString() is { } text &&
            !string.IsNullOrWhiteSpace(text) && text.Length <= limit ? text : throw new ArgumentException(key);
        int? Number(string key) => input.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;
        bool Related(AutomationTask t) => t.TemplateId == Template &&
            (!Existing(t) || t.Parameter("sessionID") == Required("sessionID"));
        var action = Required("action");
        switch (action)
        {
            case "schedules":
                return host.Tasks.Where(v => Related(v.Task) && v.Task.Parameter("sessionMode") != "")
                    .Select(v => new { taskID = v.Task.Id, name = v.Task.DisplayName, enabled = v.Task.ScheduleEnabled,
                        schedule = v.Task.ScheduleSummary, next = v.NextRun, last = v.Last?.Status.ToString() }).ToArray();
            case "current":
            case "stopSelf":
            {
                var id = Required("taskID");
                var view = host.Tasks.Single(v => v.Task.TemplateId == Template && v.Task.Id == id &&
                    v.CurrentRuns.Any(r => r.RunId == Required("runID")));
                if (action == "stopSelf" && view.Task.ScheduleEnabled) host.Save(view.Task with { ScheduleEnabled = false });
                return new { taskID = id, name = view.Task.DisplayName, enabled = action != "stopSelf" && view.Task.ScheduleEnabled };
            }
            case "update":
            {
                var previous = host.GetTasks(Template).Single(t => t.Id == Required("taskID") && Related(t));
                var next = previous;
                if (input.TryGetProperty("enabled", out var enabled) && enabled.ValueKind != JsonValueKind.Null)
                    next = next with { ScheduleEnabled = enabled.GetBoolean() };
                if (input.TryGetProperty("prompt", out var prompt) && prompt.ValueKind != JsonValueKind.Null)
                    next = next with { Parameters = new Dictionary<string, string>(previous.Parameters) { ["prompt"] = Required("prompt", 32000) } };
                if (Number("minutes") is { } minutes)
                {
                    if (previous.Schedules.Count != 1 || previous.Trigger.Frequency != "interval") throw new ArgumentException();
                    next = next with { Trigger = previous.Trigger with { IntervalMinutes = minutes, AnchorUtc = DateTimeOffset.UtcNow } };
                }
                host.Save(next);
                return new { taskID = next.Id, enabled = next.ScheduleEnabled };
            }
            case "schedule":
            {
                var mode = Required("mode");
                if (mode is not ("existing" or "new")) throw new ArgumentException();
                var frequency = Required("frequency");
                var day = Number("day") ?? 0;
                if (frequency == "monthly" && day is < 1 or > 31 || frequency == "weekly" && day is < 1 or > 7)
                    throw new ArgumentException("day");
                var trigger = new AutomationTrigger(frequency == "interval" ? "00:00" : Required("time"))
                {
                    Frequency = frequency, AnchorUtc = frequency == "interval" ? DateTimeOffset.UtcNow : null,
                    IntervalMinutes = frequency == "interval" ? Number("minutes") ?? 0 : 30,
                    OnceDate = frequency == "once" ? DateOnly.ParseExact(Required("date"), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : null,
                    WeekDays = day is >= 1 and <= 7 ? 1 << (day % 7) : 0, MonthDay = frequency == "monthly" ? day : 1
                };
                if (trigger.NextOccurrence(DateTimeOffset.UtcNow) == DateTimeOffset.MaxValue) throw new ArgumentException();
                var created = new AutomationTask
                {
                    TemplateId = Template, Name = Required("name", 100).Trim(), Trigger = trigger, ScheduleEnabled = true,
                    Parameters = new Dictionary<string, string>
                    {
                        ["sessionMode"] = mode, ["sessionID"] = mode == "existing" ? Required("sessionID") : "",
                        ["workspace"] = Required("workspace"), ["model"] = Required("model"),
                        ["prompt"] = Required("prompt", 32000), ["permission"] = "read-only"
                    }
                };
                host.Save(created);
                return new { taskID = created.Id, name = created.Name, schedule = created.ScheduleSummary };
            }
            case "list":
                return host.Tasks.Select(v => new { taskId = v.Task.Id, name = v.Task.DisplayName,
                    manual = v.Task.ManualEnabled, active = v.Current != null, last = v.Last?.Status.ToString() }).ToArray();
            case "create":
                var task = new AutomationTask
                {
                    TemplateId = Template, Name = Required("name", 100).Trim(),
                    Parameters = new Dictionary<string, string>
                    {
                        ["workspace"] = Required("workspace"), ["model"] = Required("model"),
                        ["prompt"] = Required("prompt", 32_000)
                    }
                };
                host.Save(task);
                return new { taskId = task.Id, name = task.Name };
            case "start":
                var selected = host.Tasks.Single(v => v.Task.Id == Required("taskId") &&
                    v.Task.DisplayName == Required("name") && v.Task.ManualEnabled);
                var run = host.StartRun(selected.Task.Id, "manual") ?? throw new InvalidOperationException();
                return new { taskId = selected.Task.Id, runId = run };
            default: throw new InvalidOperationException();
        }
    }

    public string Title => "AI 会话";
    public string Description => "在指定工作区新建会话，或在已有会话中继续执行提示词。";
    public string Icon => "Chat";
    private static bool Existing(AutomationTask task) => task.Parameter("sessionMode") == "existing";
    public IReadOnlyList<AutomationField> Fields { get; } =
    [
        new("sessionMode", "会话模式", DisplayFieldKind.Choice, "new")
            { With = [new("new", "新建会话"), new("existing", "续接会话")] },
        new("sessionID", "目标会话", DisplayFieldKind.Choice) { If = Existing },
        new("workspace", "工作区", DisplayFieldKind.Choice, "default") { If = t => !Existing(t) },
        new("model", "模型", DisplayFieldKind.Choice) { If = t => !Existing(t) },
        new("orchestrate", "运行模式", DisplayFieldKind.Choice, "false")
            { If = t => !Existing(t), With = [new("false", "单体模式"), new("true", "编排模式")] },
        new("permission", "执行权限", DisplayFieldKind.Choice, "read-only")
            { With = [new("read-only", "仅可查看"), new("workspace-write", "工作区内修改")] },
        new("prompt", "提示词", DisplayFieldKind.Multiline)
    ];
    public IReadOnlyList<AutomationStep> PlanSteps(AutomationTask task) => [];
    public string? Validate(AutomationTask task)
    {
        if (task.AllowParallel) return "AI 会话任务不允许并行触发。";
        if (task.Parameter("sessionMode", "new") is not ("existing" or "new")) return "请选择会话模式。";
        if (task.Parameter("prompt").Length > 32000) return "提示词最多 32000 个字符。";
        return Fields.FirstOrDefault(f => f.If?.Invoke(task) != false &&
            string.IsNullOrWhiteSpace(task.Parameter(f.Key, f.DefaultValue))) is { } field ? $"请填写{field.Label}。" : null;
    }

    private async Task<HttpClient> ConnectAsync(CancellationToken token)
    {
        var uri = await runtime.StartAsync(token);
        if (uri.Host != "127.0.0.1" || !uri.Query.StartsWith("?auth=", StringComparison.Ordinal))
            throw new InvalidOperationException("AI 宿主未返回有效的本地会话地址。");
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
        {
            BaseAddress = new Uri(uri, "/api/"), Timeout = TimeSpan.FromSeconds(30)
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", uri.Query[6..]);
        return http;
    }

    public async Task<IReadOnlyList<AutomationChoice>?> ListFieldChoicesAsync(AutomationTask task, string fieldKey, CancellationToken token)
    {
        if (fieldKey is not ("workspace" or "model" or "sessionID")) return null;
        using var http = await ConnectAsync(token);
        var data = await http.GetFromJsonAsync<JsonElement>("bootstrap", token);
        return Choices(data, fieldKey);
    }

    private static AutomationChoice[] Choices(JsonElement data, string key)
    {
        static string? Text(JsonElement row, string field) => row.TryGetProperty(field, out var v) ? v.GetString() : null;
        if (key == "sessionID")
        {
            var models = Choices(data, "model").Select(m => m.Value).ToHashSet();
            return data.GetProperty("chats").EnumerateArray()
                .Where(c => models.Contains(Text(c, "model")!) && Text(c, "parentSessionId") == null &&
                    !c.GetProperty("archived").GetBoolean() && Guid.TryParse(Text(c, "id"), out _))
                .Select(c => new AutomationChoice(Text(c, "id")!, $"{Text(c, "title")} · {Text(c, "workspace")}")).ToArray();
        }
        if (key == "workspace")
            return data.GetProperty("workspaces").EnumerateArray()
                .Select(w => new AutomationChoice(Text(w, "id")!, Text(w, "name")!)).ToArray();
        // External processes have their own permission policies and cannot promise read-only execution.
        return data.GetProperty("models").EnumerateArray()
            .Where(m => Text(m, "externalProtocol") == null && !data.GetProperty("gatewayOnly").GetBoolean())
            .Select(m => new AutomationChoice(Text(m, "id")!, (Text(m, "providerName") ?? Text(m, "provider"))
                + " / " + (Text(m, "modelName") ?? Text(m, "model")))).ToArray();
    }

    public async Task<AutomationRunResult> RunAsync(AutomationRunContext context, CancellationToken token)
    {
        var task = context.Task;
        if (Validate(task) is { } problem) return AutomationRunResult.Failed(problem);
        using var http = await ConnectAsync(token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        string id;
        Guid turn;
        try
        {
            (id, turn) = await runtime.SubmitScheduledTurnAsync(new
            {
                taskID = task.Id, runID = context.RunId, sessionID = Existing(task) ? task.Parameter("sessionID") : null,
                workspace = task.Parameter("workspace", "default"), model = task.Parameter("model"),
                text = task.Parameter("prompt"), permission = task.Parameter("permission", "read-only"),
                orchestrate = task.Parameter("orchestrate") == "true"
            }, timeout.Token);
        }
        catch (KeyNotFoundException) when (Existing(task))
        {
            var saved = host.GetTasks(Template).FirstOrDefault(t => t.Id == task.Id);
            if (saved != null && saved.ScheduleEnabled && Existing(saved) && saved.Parameter("sessionID") == task.Parameter("sessionID"))
                host.Save(saved with { ScheduleEnabled = false });
            return AutomationRunResult.Failed("会话已归档或删除，请重新选择。");
        }
        var path = $"chats/{id}/turns";
        var settled = false;
        try
        {
            runtime.NotifySessionsChanged();
            context.LinkSession?.Invoke(id, turn);
            context.Log($"AI 会话 {id}");
            using var stream = await http.GetStreamAsync($"chats/{id}/events", timeout.Token);
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(timeout.Token) is { } line)
            {
                if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
                using var snapshot = JsonDocument.Parse(line.AsMemory(6));
                foreach (var round in snapshot.RootElement.GetProperty("rounds").EnumerateArray())
                {
                    if (round.GetProperty("id").GetGuid() != turn) continue;
                    var status = round.GetProperty("status").GetString();
                    if (status == "running") continue;
                    settled = true;
                    return status switch
                    {
                        "completed" => AutomationRunResult.Succeeded($"AI 会话 {id} 已完成"),
                        "cancelled" or "interrupted" => AutomationRunResult.Cancelled(),
                        _ => AutomationRunResult.Failed($"AI 会话 {id} 执行失败，请查看会话。")
                    };
                }
            }
            return AutomationRunResult.Failed("AI 会话连接中断。");
        }
        finally
        {
            runtime.NotifySessionsChanged();
            if (!settled)
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { using var response = await http.PostAsync($"{path}/{turn}/cancel", null, stop.Token); }
                catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
                { context.Log("未能确认 AI 回合停止，请检查会话。"); }
            }
        }
    }
}
