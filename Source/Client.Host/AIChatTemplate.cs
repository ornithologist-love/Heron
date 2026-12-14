using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Heron.Pregel;
using Heron.Pregel.Automation;
using HeronAI.Facade;

namespace Heron.ClientHost;

// Use the running Web host so approvals, history and cancellation belong to the same session.
internal sealed class AIChatTemplate(AiProductRuntime runtime) : IAutomationTemplate
{
    private const string Template = "heron.ai.chat";
    public string Id => Template;

    internal static object Dispatch(AutomationHost host, JsonElement input)
    {
        string Required(string key, int limit = 256) => input.GetProperty(key).GetString() is { } text &&
            !string.IsNullOrWhiteSpace(text) && text.Length <= limit ? text : throw new ArgumentException(key);
        switch (Required("action"))
        {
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
    public string Description => "在指定工作区创建只读会话，使用选定的模型执行提示词。";
    public string Icon => "Chat";
    public IReadOnlyList<AutomationField> Fields { get; } =
    [
        new("workspace", "工作区", DisplayFieldKind.Choice, "default"),
        new("model", "模型", DisplayFieldKind.Choice),
        new("prompt", "提示词", DisplayFieldKind.Multiline)
    ];
    public IReadOnlyList<AutomationStep> PlanSteps(AutomationTask task) => [];
    public string? Validate(AutomationTask task) =>
        Fields.FirstOrDefault(f => string.IsNullOrWhiteSpace(task.Parameter(f.Key))) is { } field
            ? $"请填写{field.Label}。" : null;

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
        if (fieldKey is not ("workspace" or "model")) return null;
        using var http = await ConnectAsync(token);
        var data = await http.GetFromJsonAsync<JsonElement>("bootstrap", token);
        return Choices(data, fieldKey);
    }

    private static AutomationChoice[] Choices(JsonElement data, string key)
    {
        static string? Text(JsonElement row, string field) => row.TryGetProperty(field, out var v) ? v.GetString() : null;
        if (key == "workspace")
            return data.GetProperty("workspaces").EnumerateArray()
                .Select(w => new AutomationChoice(Text(w, "id")!, Text(w, "name")!)).ToArray();
        // External processes have their own permission policies and cannot promise read-only execution.
        return data.GetProperty("models").EnumerateArray()
            .Where(m => Text(m, "externalProtocol") == null && !m.GetProperty("gateway").GetBoolean())
            .Select(m => new AutomationChoice(Text(m, "id")!, (Text(m, "providerName") ?? Text(m, "provider"))
                + " / " + (Text(m, "modelName") ?? Text(m, "model")))).ToArray();
    }

    public async Task<AutomationRunResult> RunAsync(AutomationRunContext context, CancellationToken token)
    {
        var task = context.Task;
        if (Validate(task) is { } problem) return AutomationRunResult.Failed(problem);
        using var http = await ConnectAsync(token);
        var data = await http.GetFromJsonAsync<JsonElement>("bootstrap", token);
        var workspace = task.Parameter("workspace");
        var model = task.Parameter("model");
        if (!Choices(data, "model").Any(c => c.Value == model) || !Choices(data, "workspace").Any(c => c.Value == workspace))
            return AutomationRunResult.Failed("工作区或模型已不可用，请重新选择。");
        using var chat = await http.PostAsJsonAsync("chats", new { model, workspace, readOnly = true }, token);
        chat.EnsureSuccessStatusCode();
        var id = (await chat.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("id").GetGuid();
        var turn = Guid.NewGuid();
        context.Log($"AI 会话 {id}");
        var path = $"chats/{id}/turns";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        var settled = false;
        try
        {
            using var sent = await http.PostAsJsonAsync(path, new { id = turn, text = task.Parameter("prompt"),
                permission = "read-only" }, timeout.Token);
            sent.EnsureSuccessStatusCode();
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
