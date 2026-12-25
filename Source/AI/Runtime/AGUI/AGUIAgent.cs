using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Text.Json;
using System.Text.RegularExpressions;

// Host-configured HTTP agent. Its tools run remotely: tool events are progress,
// never requests to execute code or to reuse a local Web permission.
internal static class AGUIAgent
{
    public static Uri Endpoint(ExternalAgent agent)
    {
        if (string.IsNullOrWhiteSpace(agent.Endpoint) || agent is not { Command: null, Args: null, Env: null, Effort: null } ||
            agent.Credential is { } name && !Regex.IsMatch(name, @"\A[A-Za-z_][A-Za-z0-9_]{0,127}\z"))
            throw new ArgumentException("Invalid AG-UI configuration.");
        return ModelProvider.Server(agent.Endpoint);
    }

    public static async Task<string> RunAsync(ExternalAgent agent, string? resumeID, string text,
        ITurnChannel channel, Action<string> checkpoint, CancellationToken token)
    {
        var threadId = resumeID ?? Guid.NewGuid().ToString("D");
        var runId = Guid.NewGuid().ToString("D");
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint(agent))
        {
            Content = JsonContent.Create(new
            {
                threadId, runId, state = new { }, tools = Array.Empty<object>(), context = Array.Empty<object>(),
                forwardedProps = new { model = agent.Model },
                messages = new[] { new { id = Guid.NewGuid().ToString("D"), role = "user", content = text } }
            })
        };
        request.Headers.Accept.Add(new("text/event-stream"));
        if (agent.Credential is { } name)
        {
            var credential = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(credential) || credential.Any(char.IsControl))
                throw new ExternalAgentException("请在启动宿主前配置 AG-UI 凭据。");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        }
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            { Timeout = Timeout.InfiniteTimeSpan };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode)
            throw new ExternalAgentException($"AG-UI 请求失败（HTTP {(int)response.StatusCode}）。");
        if (resumeID == null) checkpoint(threadId);

        var steps = new Dictionary<string, long>();
        var tools = new Dictionary<string, (string Title, bool Running)>();
        long? total = null;
        var bound = resumeID != null;
        var complete = false;
        bool Receive(JsonElement frame, string? eventType)
        {
            var type = Field(frame, "type") ?? eventType;
            if (Field(frame, "runId") is { } run && run != runId)
                throw new ExternalAgentException("AG-UI 返回的回合不匹配。");
            if (Field(frame, "threadId") is { } thread)
            {
                if (thread.Length is 0 or > 512 || thread.Any(char.IsControl) || bound && thread != threadId)
                    throw new ExternalAgentException("AG-UI 返回的会话不匹配。");
                if (thread != threadId) checkpoint(threadId = thread);
                bound = true;
            }

            switch (type)
            {
                case "RUN_ERROR":
                    // The remote message and details can contain credentials or tool inputs.
                    throw new ExternalAgentException("AG-UI 返回运行错误。");
                case "RUN_FINISHED":
                    total = Usage(frame);
                    return true;
                case "TEXT_MESSAGE_CONTENT" or "TEXT_MESSAGE_CHUNK":
                    if ((Field(frame, "delta") ?? Field(frame, "content")) is { Length: > 0 } chunk)
                        channel.Text(chunk);
                    break;
                case "STEP_STARTED" or "STEP_FINISHED":
                    if (Usage(frame) is { } amount)
                        steps[Field(frame, "stepName") ?? Field(frame, "stepId") ?? "step"] = amount;
                    break;
                case "TOOL_CALL_START" or "TOOL_CALL_ARGS" or "TOOL_CALL_END" or "TOOL_CALL_RESULT":
                    var key = Field(frame, "toolCallId") ?? Field(frame, "id");
                    if (string.IsNullOrWhiteSpace(key)) throw new ExternalAgentException("AG-UI 工具缺少调用标识。");
                    var id = "ag-ui-" + TurnStore.Hash(new { runId, key });
                    var previous = tools.GetValueOrDefault(id);
                    var label = Field(frame, "toolCallName") ?? Field(frame, "name");
                    var title = label != null && Regex.IsMatch(label, @"\A[\w.:-]{1,100}\z")
                        ? "AG-UI · " + label : previous.Title ?? "AG-UI";
                    if (type is "TOOL_CALL_START" or "TOOL_CALL_ARGS")
                    {
                        if (tools.TryAdd(id, (title, true))) channel.Activity(id, title, "running");
                    }
                    else
                    {
                        // A RESULT often follows END without repeating the tool name.
                        tools[id] = (title, false);
                        var failed = frame.TryGetProperty("error", out var error) &&
                            error.ValueKind is not (JsonValueKind.Null or JsonValueKind.False);
                        channel.Activity(id, title, failed ? "failed" : "completed");
                    }
                    break;
                // Ignore reasoning, state and custom events. They are not assistant output.
            }
            return false;
        }

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            if (response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
                complete = Receive(document.RootElement, null);
            }
            else
            {
                await foreach (var item in SseParser.Create(stream).EnumerateAsync(token))
                {
                    if (string.IsNullOrWhiteSpace(item.Data)) continue;
                    if (item.Data.AsSpan().Trim().SequenceEqual("[DONE]")) { complete = true; break; }
                    using var document = JsonDocument.Parse(item.Data);
                    if (Receive(document.RootElement, item.EventType)) { complete = true; break; }
                }
            }
            token.ThrowIfCancellationRequested();
            if (!complete) throw new ExternalAgentException("AG-UI 响应中断，未收到完成信号。");
            if (total != null || steps.Count > 0) channel.Account(new() { TotalTokenCount = total ?? steps.Values.Sum() });
            return threadId;
        }
        finally
        {
            foreach (var (id, tool) in tools)
                if (tool.Running)
                    channel.Activity(id, tool.Title, token.IsCancellationRequested ? "interrupted" : complete ? "completed" : "failed");
        }
    }

    private static string? Field(JsonElement value, string key) =>
        value.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static long? Usage(JsonElement frame)
    {
        if (!frame.TryGetProperty("token_usage", out var usage) && !frame.TryGetProperty("usage", out usage)) return null;
        return Tokens(usage);
    }

    private static long? Tokens(JsonElement usage)
    {
        if (usage.ValueKind == JsonValueKind.Array)
        {
            var counts = usage.EnumerateArray().Select(Tokens).OfType<long>().ToArray();
            return counts.Length == 0 ? null : counts.Sum();
        }
        if (usage.ValueKind != JsonValueKind.Object) return null;
        long? Count(params string[] keys)
        {
            foreach (var key in keys)
                if (usage.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
                    value.TryGetInt64(out var n) && n is >= 0 and <= int.MaxValue) return n;
            return null;
        }
        if (Count("total_tokens", "totalTokens") is { } total) return total;
        var input = Count("prompt_tokens", "input_tokens", "inputTokens");
        var output = Count("completion_tokens", "output_tokens", "outputTokens");
        return input == null && output == null ? null : (input ?? 0) + (output ?? 0);
    }
}
