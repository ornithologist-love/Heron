using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Text.Json;
using System.Text.RegularExpressions;
using Heron.AI.MAF;
using Microsoft.Extensions.AI;

// Host-configured HTTP agent. Its tools run remotely: tool events are progress,
// never requests to execute code or to reuse a local Web permission.
internal static class AGUIAgent
{
    private static readonly TimeSpan TailTimeout = TimeSpan.FromSeconds(3);
    public static Uri Endpoint(ExternalAgent agent)
    {
        if (string.IsNullOrWhiteSpace(agent.Endpoint) || agent is not { Command: null, Args: null, Env: null, Effort: null } ||
            agent.Credential is { } name && !Regex.IsMatch(name, @"\A[A-Za-z_][A-Za-z0-9_]{0,127}\z"))
            throw new ArgumentException("Invalid AG-UI configuration.");
        return ModelProvider.Server(agent.Endpoint);
    }

    public static async Task<string?> RunAsync(ExternalAgent agent, string workspace, string? resumeID, string text,
        string? context, string? effort, IReadOnlyDictionary<string, JsonElement>? options,
        ITurnChannel channel, Action<string> checkpoint, CancellationToken token, Action<string>? assistant = null,
        Action? endMessage = null)
    {
        var protocol = agent.Adapter?.Protocol;
        var threadId = resumeID ?? (protocol == null ? Guid.NewGuid().ToString("D") : null);
        var runId = Guid.NewGuid().ToString("D");
        var endpoint = Endpoint(agent);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (protocol != null)
        {
            var schema = agent.Adapter!.Options ?? [];
            var values = schema.ToDictionary(o => o.ID, o => options?.TryGetValue(o.ID, out var value) == true &&
                o.Accepts(value) ? value : o.Default);
            var supportedEffort = agent.Adapter.Efforts?.Any(e => e.ID == effort) == true ? effort : null;
            protocol.Prepare(request, new(agent.Model!, runId, resumeID, text, context, workspace, supportedEffort, values));
            if (request.RequestUri != endpoint || request.Method != HttpMethod.Post)
                throw new InvalidOperationException("The AG-UI adapter changed the registered route.");
        }
        else
        {
            request.Content = JsonContent.Create(new
            {
                threadId, runId, state = new { }, tools = Array.Empty<object>(), context = Array.Empty<object>(),
                forwardedProps = new { model = agent.Model },
                messages = new[] { new { id = Guid.NewGuid().ToString("D"), role = "user", content = ExternalAgent.PromptWithContext(text, context) } }
            });
        }
        request.Headers.Accept.Add(new("text/event-stream"));
        if (agent.Credential is { } name)
        {
            var credential = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(credential) || credential.Any(char.IsControl))
                throw new ExternalAgentException("请在启动宿主前配置 AG-UI 凭据。");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        }
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, MaxResponseDrainSize = 0 })
            { Timeout = Timeout.InfiniteTimeSpan };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode)
            throw new ExternalAgentException(protocol?.HTTPError((int)response.StatusCode) ?? $"AG-UI 请求失败（HTTP {(int)response.StatusCode}）。");
        if (protocol == null && resumeID == null) checkpoint(threadId!);

        var steps = new Dictionary<string, UsageDetails>();
        var details = new Dictionary<(string Kind, string ID), UsageDetails>();
        var tools = new Dictionary<string, (string Title, string Status, bool HasResult)>();
        UsageDetails? total = null;
        var bound = resumeID != null;
        var complete = false;
        var succeeded = false;
        string? textId = null;
        bool Receive(JsonElement frame, string? eventType)
        {
            if (protocol != null) frame = protocol.Parse(frame, eventType);
            if (frame.ValueKind == JsonValueKind.Undefined) return false;
            if (frame.ValueKind != JsonValueKind.Object) throw new ExternalAgentException("AG-UI 事件格式无效。");
            var type = NonEmptyField(frame, "type") ?? eventType;
            if (type is "CUSTOM" or "HEARTBEAT") return false;
            if (NonEmptyField(frame, "runId") is { } run && run != runId)
                throw new ExternalAgentException("AG-UI 返回的回合不匹配。");
            if (Field(frame, "threadId") is { Length: > 0 } thread)
            {
                if (string.IsNullOrWhiteSpace(thread) || thread.Length > 512 || thread.Any(char.IsControl) || bound && thread != threadId)
                    throw new ExternalAgentException("AG-UI 返回的会话不匹配。");
                if (thread != threadId) checkpoint(threadId = thread);
                bound = true;
            }

            if (Usage(frame) is { } usage)
            {
                if (type == "RUN_FINISHED") Merge(ref total, usage);
                else if (type is "STEP_STARTED" or "STEP_FINISHED")
                    Track(steps, NonEmptyField(frame, "stepId") ?? NonEmptyField(frame, "stepName") ?? "", usage);
                else if ((NonEmptyField(frame, "toolCallId") ?? (type?.StartsWith("TOOL_CALL_", StringComparison.Ordinal) == true ? NonEmptyField(frame, "id") : null)) is { } call)
                    Track(details, ("tool", call), usage);
                else if (NonEmptyField(frame, "messageId") is { } message)
                    Track(details, ("message", message), usage);
            }

            switch (type)
            {
                case "TEXT_MESSAGE_START" or "TEXT_MESSAGE_END":
                    endMessage?.Invoke();
                    textId = null;
                    break;
                case "RUN_ERROR":
                    // The remote message and details can contain credentials or tool inputs.
                    throw new ExternalAgentException("AG-UI 返回运行错误。");
                case "RUN_FINISHED":
                    return true;
                case "TEXT_MESSAGE_CONTENT" or "TEXT_MESSAGE_CHUNK":
                    if (NonEmptyField(frame, "messageId") is { } idText)
                    {
                        if (textId != null && textId != idText) endMessage?.Invoke();
                        textId = idText;
                    }
                    if ((Field(frame, "delta") ?? Field(frame, "content")) is { Length: > 0 } chunk)
                        (assistant ?? channel.Text)(chunk);
                    break;
                // Like the MAF TextReasoningContent path, publish only visible text on its own channel.
                case "REASONING_MESSAGE_CONTENT" or "REASONING_MESSAGE_CHUNK" or
                    "THINKING_TEXT_MESSAGE_CONTENT" or "THINKING_TEXT_MESSAGE_CHUNK":
                    if ((Field(frame, "delta") ?? Field(frame, "content")) is { Length: > 0 } thought)
                        channel.Reasoning(thought);
                    break;
                case "TOOL_CALL_START" or "TOOL_CALL_ARGS" or "TOOL_CALL_END" or "TOOL_CALL_RESULT":
                    // Some adapters omit text start/end events around remote activity.
                    endMessage?.Invoke();
                    textId = null;
                    var key = NonEmptyField(frame, "toolCallId") ?? NonEmptyField(frame, "id");
                    if (string.IsNullOrWhiteSpace(key)) throw new ExternalAgentException("AG-UI 工具缺少调用标识。");
                    var id = "ag-ui-" + TurnStore.Hash(new { runId, key });
                    var previous = tools.GetValueOrDefault(id);
                    var label = NonEmptyField(frame, "toolCallName") ?? NonEmptyField(frame, "name");
                    var title = label != null && Regex.IsMatch(label, @"\A[\w.:-]{1,100}\z")
                        ? "AG-UI · " + label : previous.Title ?? "AG-UI";
                    if (type == "TOOL_CALL_RESULT")
                    {
                        var failed = frame.TryGetProperty("error", out var error) &&
                            error.ValueKind is not (JsonValueKind.Null or JsonValueKind.False);
                        tools[id] = (title, failed ? "failed" : "completed", true);
                    }
                    else if (type == "TOOL_CALL_END" && !previous.HasResult) tools[id] = (title, "completed", false);
                    else if (previous.Status == null) tools[id] = (title, "running", false);
                    else break;
                    channel.Activity(id, title, tools[id].Status);
                    break;
                // Start/end markers carry no display text. State and encrypted reasoning are not projected.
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
                using var tail = CancellationTokenSource.CreateLinkedTokenSource(token);
                try
                {
                    await foreach (var item in SseParser.Create(stream).EnumerateAsync(tail.Token))
                    {
                        if (string.IsNullOrWhiteSpace(item.Data)) continue;
                        if (!item.Data.AsSpan().Trim().SequenceEqual("[DONE]"))
                        {
                            using var document = JsonDocument.Parse(item.Data);
                            if (!Receive(document.RootElement, item.EventType)) continue;
                        }
                        if (!complete && protocol?.DrainAfterDone == true) tail.CancelAfter(TailTimeout);
                        complete = true;
                        if (protocol?.DrainAfterDone != true) break;
                    }
                }
                catch (OperationCanceledException) when (complete && tail.IsCancellationRequested && !token.IsCancellationRequested)
                { /* A finished run must not keep a queued turn waiting for EOF. */ }
            }
            token.ThrowIfCancellationRequested();
            if (!complete) throw new ExternalAgentException("AG-UI 响应中断，未收到完成信号。");
            if (protocol?.RequiresThreadID == true && threadId == null)
                throw new ExternalAgentException("AG-UI 未返回续接标识；已保留回复和排队输入，不会自动发起新会话。");
            succeeded = true;
            return threadId;
        }
        catch (JsonException) { throw new ExternalAgentException("AG-UI 响应格式无效。"); }
        finally
        {
            foreach (var (id, tool) in tools)
                if (tool.Status == "running")
                    channel.Activity(id, tool.Title, token.IsCancellationRequested ? "interrupted" : succeeded ? "completed" : "failed");
            // Use the most complete scope only: step and run aggregates can already include call/message usage.
            if ((total ?? Sum(steps.Count > 0 ? steps.Values : details.Values)) is { } usage) channel.Account(new UsageContent(usage).Details);
        }
    }

    private static string? Field(JsonElement value, string key) =>
        value.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static string? NonEmptyField(JsonElement value, string key) =>
        Field(value, key) is { Length: > 0 } text ? text : null;

    private static void Track<TKey>(Dictionary<TKey, UsageDetails> rows, TKey key, UsageDetails next) where TKey : notnull
    {
        var previous = rows.GetValueOrDefault(key);
        Merge(ref previous, next);
        rows[key] = previous!;
    }

    private static void Merge(ref UsageDetails? previous, UsageDetails next)
    {
        // Repeated frames are snapshots of the same unit, not additional charges.
        var input = next.InputTokenCount ?? previous?.InputTokenCount;
        var output = next.OutputTokenCount ?? previous?.OutputTokenCount;
        previous = new() { InputTokenCount = input, OutputTokenCount = output,
            TotalTokenCount = Math.Max(next.TotalTokenCount ?? previous?.TotalTokenCount ?? 0, (input ?? 0) + (output ?? 0)) };
    }

    private static UsageDetails? Usage(JsonElement frame)
    {
        return (frame.TryGetProperty("usage", out var usage) ? Tokens(usage) : null) ??
            (frame.TryGetProperty("token_usage", out var compatible) ? Tokens(compatible) : null);
    }

    private static UsageDetails? Sum(IEnumerable<UsageDetails> counts)
    {
        long? input = null, output = null, total = null;
        foreach (var usage in counts)
        {
            if (usage.InputTokenCount is { } i) input = (input ?? 0) + i;
            if (usage.OutputTokenCount is { } o) output = (output ?? 0) + o;
            total = (total ?? 0) + (usage.TotalTokenCount ?? (usage.InputTokenCount ?? 0) + (usage.OutputTokenCount ?? 0));
        }
        return total == null ? null : new() { InputTokenCount = input, OutputTokenCount = output, TotalTokenCount = total };
    }

    private static UsageDetails? Tokens(JsonElement usage)
    {
        if (usage.ValueKind == JsonValueKind.Array) return Sum(usage.EnumerateArray().Select(Tokens).OfType<UsageDetails>());
        if (usage.ValueKind != JsonValueKind.Object) return null;
        long? Count(params string[] keys)
        {
            foreach (var key in keys)
                if (usage.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
                    value.TryGetInt64(out var n) && n is >= 0 and <= int.MaxValue) return n;
            return null;
        }
        var input = Count("prompt_tokens", "input_tokens", "inputTokens");
        var output = Count("completion_tokens", "output_tokens", "outputTokens");
        var total = Count("total_tokens", "totalTokens");
        return input == null && output == null && total == null ? null :
            new() { InputTokenCount = input, OutputTokenCount = output, TotalTokenCount = total };
    }
}
