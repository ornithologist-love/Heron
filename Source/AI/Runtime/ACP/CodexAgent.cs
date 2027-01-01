using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.AI;

// One native app-server connection per Web turn. Only the thread id crosses turns.
// The stdio protocol has both client and server requests, with independent id spaces.
internal static partial class CodexAgent
{
    private static string? Value(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;


    public sealed record CodexEffort(string Id, string Name, string? Description);
    public sealed record CodexModelInfo(string Id, string DisplayName, CodexEffort[] Efforts, string? DefaultEffort, string? FastServiceTier);

    public static CodexModelInfo[] ListModels(string exe)
    {
        try
        {
            var start = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new System.Text.UTF8Encoding(false),
                StandardOutputEncoding = new System.Text.UTF8Encoding(false, true)
            };
            start.ArgumentList.Add("app-server");
            start.ArgumentList.Add("--stdio");
            using var peer = Process.Start(start);
            if (peer == null) return [];
            _ = peer.StandardError.BaseStream.CopyToAsync(Stream.Null);
            peer.StandardInput.NewLine = "\n";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var rpc = new Connection(peer);
            var pump = rpc.ReadAsync(timeout.Token);
            try
            {
                InitializeAsync(rpc, timeout.Token).GetAwaiter().GetResult();
                var results = new List<CodexModelInfo>();
                string? cursor = null;
                for (var page = 0; page < 5; page++)
                {
                    var reply = rpc.RequestAsync("model/list", new { cursor, limit = 100 }, timeout.Token).GetAwaiter().GetResult();
                    if (reply.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in data.EnumerateArray())
                        {
                            var id = Value(item, "model") ?? Value(item, "id");
                            if (string.IsNullOrWhiteSpace(id)) continue;
                            var name = Value(item, "displayName") ?? id;
                            var defaultEffort = Value(item, "defaultReasoningEffort");
                            var efforts = new List<CodexEffort>();
                            if (item.TryGetProperty("supportedReasoningEfforts", out var effArr) && effArr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var eff in effArr.EnumerateArray())
                                {
                                    var eid = Value(eff, "reasoningEffort") ?? Value(eff, "id");
                                    if (!string.IsNullOrWhiteSpace(eid))
                                        efforts.Add(new(eid, eid, Value(eff, "description")));
                                }
                            }
                            string? fastTier = null;
                            if (item.TryGetProperty("serviceTiers", out var stArr) && stArr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var tier in stArr.EnumerateArray())
                                {
                                    var tid = Value(tier, "id");
                                    if (tid != null && (tid.Equals("fast", StringComparison.OrdinalIgnoreCase) || tid.Equals("priority", StringComparison.OrdinalIgnoreCase)))
                                    { fastTier = tid; break; }
                                }
                            }
                            if (fastTier == null && item.TryGetProperty("additionalSpeedTiers", out var astArr) && astArr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var tier in astArr.EnumerateArray())
                                {
                                    var tid = tier.ValueKind == JsonValueKind.String ? tier.GetString() : null;
                                    if (tid != null && (tid.Equals("fast", StringComparison.OrdinalIgnoreCase) || tid.Equals("priority", StringComparison.OrdinalIgnoreCase)))
                                    { fastTier = tid; break; }
                                }
                            }
                            results.Add(new(id, name, efforts.ToArray(), defaultEffort, fastTier));
                        }
                    }
                    cursor = Value(reply, "nextCursor");
                    if (string.IsNullOrWhiteSpace(cursor)) break;
                }
                return results.ToArray();
            }
            finally
            {
                try { if (!peer.HasExited) peer.Kill(entireProcessTree: true); } catch { }
            }
        }
        catch { return []; }
    }

    private static async Task InitializeAsync(Connection rpc, CancellationToken token)
    {
        await rpc.RequestAsync("initialize", new
        {
            clientInfo = new { name = "heron_ai", title = "Heron.AI", version = "1.0.0" },
            capabilities = new { experimentalApi = true }
        }, token);
        await rpc.SendAsync(new { method = "initialized" }, token);
    }

    private sealed record Skill(string Name, string Description, string Path);

    private static async Task<Skill[]> SkillsAsync(Connection rpc, string cwd, CancellationToken token)
    {
        var reply = await rpc.RequestAsync("skills/list", new { cwds = new[] { cwd } }, token);
        var skills = new Dictionary<string, Skill>(StringComparer.Ordinal);
        foreach (var row in reply.GetProperty("data").EnumerateArray())
        foreach (var entry in row.GetProperty("skills").EnumerateArray())
        {
            if (!entry.TryGetProperty("enabled", out var enabled) || enabled.ValueKind != JsonValueKind.True ||
                Value(entry, "name") is not { Length: > 0 and <= 128 } name || name.Any(char.IsWhiteSpace) || name.StartsWith('/') ||
                Value(entry, "path") is not { Length: > 0 } path) continue;
            skills.TryAdd(name, new(name, Value(entry, "description") ?? name, path));
        }
        return skills.Values.ToArray();
    }

    public static Task<object[]> ListCommandsAsync(ProcessStartInfo start, CancellationToken token) =>
        QueryAsync<object[]>(start, async (rpc, ct) =>
        {
            var skills = await SkillsAsync(rpc, start.WorkingDirectory, ct);
            return skills.Select(s => new { s.Name, s.Description }).ToArray();
        }, token);

    private static async Task<T> QueryAsync<T>(ProcessStartInfo start, Func<Connection, CancellationToken, Task<T>> query,
        CancellationToken token, int seconds = 12)
    {
        using var peer = Process.Start(start) ?? throw new IOException("Codex did not start.");
        _ = peer.StandardError.BaseStream.CopyToAsync(Stream.Null);
        peer.StandardInput.NewLine = "\n";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        var rpc = new Connection(peer);
        var pump = rpc.ReadAsync(timeout.Token);
        try
        {
            await InitializeAsync(rpc, timeout.Token);
            return await query(rpc, timeout.Token);
        }
        finally
        {
            timeout.Cancel();
            try { if (!peer.HasExited) peer.Kill(entireProcessTree: true); } catch { }
            try { await pump; } catch (OperationCanceledException) { }
        }
    }

    private static async Task<object[]> TurnInputAsync(Connection rpc, string cwd, string text, Upload[]? files,
        CancellationToken token, string? context = null)
    {
        if (!string.IsNullOrEmpty(context) && text.StartsWith(QuestionReplyStart, StringComparison.Ordinal))
            return [.. ExternalAgent.Input(context, null, true), .. ExternalAgent.Input(text, files, true)];
        var combined = ExternalAgent.PromptWithContext(text, context);
        if (text.StartsWith('/') && text.Split((char[]?)null, 2)[0][1..] is { Length: > 0 } name && !name.Contains('/'))
        {
            // Resolve against the sending process. Never accept a skill path from the browser.
            var skill = (await SkillsAsync(rpc, cwd, token)).FirstOrDefault(s => s.Name == name);
            if (skill != null)
                return [.. ExternalAgent.Input("$" + combined[1..], files, true), new { type = "skill", name, path = skill.Path }];
        }
        return ExternalAgent.Input(combined, files, true);
    }

    public static async Task<string> RunAsync(ProcessStartInfo start, string? resumeID, string text, ITurnChannel channel,
        CancellationToken token, string model,
        string effort, string permission, Action<Func<WebPrompt, CancellationToken, Task<bool>>?>? registerSteer = null,
        Action<string>? checkpoint = null, string? serviceTier = null,
        Upload[]? files = null, WorkflowMCP? workflow = null, string[]? additionalRoots = null, string? context = null)
    {
        token.ThrowIfCancellationRequested();
        if (permission is not ("read-only" or "workspace-write" or "danger-full-access")) throw new UnauthorizedAccessException();
        var cwd = start.WorkingDirectory;
        var writable = permission != "read-only";
        object approvalPolicy = permission != "workspace-write" && workflow != null
            ? new { granular = new { sandbox_approval = false, rules = false, mcp_elicitations = true, request_permissions = false, skill_approval = false } }
            : permission == "workspace-write" ? "on-request" : "never";
        object sandboxPolicy = permission switch
        {
            "danger-full-access" => new { type = "dangerFullAccess" },
            "workspace-write" => new { type = "workspaceWrite", writableRoots = new[] { cwd }.Concat(additionalRoots ?? []).ToArray(), networkAccess = false },
            _ => new { type = "readOnly", networkAccess = false }
        };

        using var peer = Process.Start(start) ?? throw new IOException("Codex did not start.");
        _ = peer.StandardError.BaseStream.CopyToAsync(Stream.Null);
        peer.StandardInput.NewLine = "\n";
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var rpc = new Connection(peer);
        var pump = rpc.ReadAsync(lifetime.Token);
        string? threadId = null, turnId = null;
        var activities = new Dictionary<string, string>();
        var terminals = new Dictionary<string, TerminalActivity>();
        var commandOutput = new Dictionary<string, System.Text.StringBuilder>();
        var requests = new Dictionary<string, (string Thread, CancellationTokenSource Stop, Task Reply)>();
        var offered = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
            startup.CancelAfter(TimeSpan.FromSeconds(60));
            await InitializeAsync(rpc, startup.Token);
            var options = new Dictionary<string, object>
            {
                ["cwd"] = cwd, ["model"] = model, ["sandbox"] = permission,
                ["approvalPolicy"] = approvalPolicy, ["approvalsReviewer"] = "user"
            };
            var config = new Dictionary<string, object>();
            if (workflow != null) config["mcp_servers"] = workflow.CodexServers;
            if (channel.CanAskUser) config["features.default_mode_request_user_input"] = true;
            if (config.Count > 0) options["config"] = config;
            if (resumeID != null)
            {
                options["threadId"] = resumeID;
                options["excludeTurns"] = true;
            }
            var opened = await rpc.RequestAsync(resumeID == null ? "thread/start" : "thread/resume", options, startup.Token);
            threadId = Value(opened.GetProperty("thread"), "id");
            if (string.IsNullOrWhiteSpace(threadId) || resumeID != null && threadId != resumeID)
                throw new InvalidDataException("Unexpected Codex thread.");
            // A missing start receipt must never cause the prompt to be sent to a second thread.
            checkpoint?.Invoke(threadId);
            var input = await TurnInputAsync(rpc, cwd, text, files, startup.Token, context);
            var started = await rpc.RequestAsync("turn/start", serviceTier != null
                ? (object)new { threadId, model, effort, serviceTier, input, sandboxPolicy, approvalPolicy, approvalsReviewer = "user" }
                : new { threadId, model, effort, input, sandboxPolicy, approvalPolicy, approvalsReviewer = "user" }, startup.Token);
            turnId = Value(started.GetProperty("turn"), "id");
            if (string.IsNullOrWhiteSpace(turnId)) throw new InvalidDataException("Missing Codex turn.");

            // A completion notification can precede the response to a concurrent steer.
            // Keep reading the pipe until that exact request has a receipt.
            var steering = new SemaphoreSlim(1, 1);
            var finished = false;
            async Task<bool> Steer(WebPrompt message, CancellationToken ct)
            {
                await steering.WaitAsync(ct);
                try
                {
                    if (finished || lifetime.IsCancellationRequested) return false;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    var receipt = await rpc.RequestAsync("turn/steer",
                        new { threadId, expectedTurnId = turnId, input = await TurnInputAsync(rpc, cwd, message.Text, message.Files, timeout.Token) }, timeout.Token);
                    if (receipt.ValueKind == JsonValueKind.Undefined) return false;
                    if (Value(receipt, "turnId") != turnId) throw new InvalidDataException("Unconfirmed Codex steering.");
                    return true;
                }
                finally { steering.Release(); }
            }
            registerSteer?.Invoke(Steer);

            // Only descendants announced by this peer can request approval in the foreground chat.
            var turns = new Dictionary<string, (string? Turn, TargetAgent? Child)> { [threadId] = (turnId, null) };
            using var messages = new AssistantMessages(channel);
            await foreach (var frame in rpc.Events.Reader.ReadAllAsync(lifetime.Token))
            {
                token.ThrowIfCancellationRequested();
                var method = Value(frame, "method");
                frame.TryGetProperty("params", out var data);
                var owner = Value(data, "threadId");
                var active = owner == null ? default : turns.GetValueOrDefault(owner);
                var current = active.Turn != null && active.Turn == Value(data, "turnId");
                if (frame.TryGetProperty("id", out var id))
                {
                    if (method == "mcpServer/elicitation/request")
                    {
                        // Only the private orchestration bridge depends on a workflow.
                        var server = Value(data, "serverName");
                        if (!current || owner != threadId || string.IsNullOrWhiteSpace(server) ||
                            (server == "heron" && workflow == null) ||
                            (data.TryGetProperty("mode", out _) && Value(data, "mode") != "form") ||
                            string.IsNullOrWhiteSpace(Value(data, "message")) || !IsApprovalForm(data))
                        {
                            await rpc.SendAsync(new { id, result = new { action = "decline" } }, token);
                            continue;
                        }
                    }
                    else if (!current || method is not ("item/tool/requestUserInput" or "item/commandExecution/requestApproval" or
                        "item/fileChange/requestApproval" or "item/permissions/requestApproval"))
                    {
                        await rpc.SendAsync(new { id, error = new { code = -32601, message = "Unsupported server request" } }, token);
                        continue;
                    }
                    var key = id.GetRawText();
                    if (requests.ContainsKey(key)) throw new InvalidDataException("Duplicate Codex request.");
                    var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    var reply = method switch
                    {
                        "item/tool/requestUserInput" => RequestInputAsync(rpc, id, data, channel, stop.Token),
                        "mcpServer/elicitation/request" => ApproveMCPAsync(rpc, id, data, channel, stop.Token),
                        _ => ApproveAsync(rpc, id, method, data, writable, active.Child, channel.ApproveAsync, stop.Token)
                    };
                    requests.Add(key, (owner!, stop, reply));
                    continue;
                }
                if (method == "thread/started")
                {
                    var child = data.GetProperty("thread");
                    if (Value(child, "parentThreadId") is { } parent && turns.TryGetValue(parent, out var source)
                        && source.Turn != null && Value(child, "id") is { Length: > 0 } childId)
                    {
                        var label = Value(child, "agentRole");
                        if (label is not { Length: > 0 and <= 32 } || label.Any(c => !char.IsLetterOrDigit(c) && c != '_' && c != '-'))
                            label = "子 Agent";
                        var key = TurnStore.Hash(childId);
                        turns.TryAdd(childId, (null, new TargetAgent("codex-" + key, $"Codex {label} · {key[..8]}")));
                    }
                    continue;
                }
                if (owner == null || !turns.ContainsKey(owner)) continue;
                if (method == "serverRequest/resolved" && data.TryGetProperty("requestId", out var resolved)
                    && requests.TryGetValue(resolved.GetRawText(), out var challenge) && challenge.Thread == owner)
                    challenge.Stop.Cancel();
                if (current && method == "item/commandExecution/outputDelta" &&
                    Value(data, "itemId") is { } commandId && Value(data, "delta") is { Length: > 0 } outputDelta)
                {
                    var key = $"codex/{active.Child?.ID ?? "main"}/{commandId}";
                    if (terminals.ContainsKey(key))
                    {
                        if (!commandOutput.TryGetValue(key, out var buffer)) commandOutput[key] = buffer = new();
                        // Keep a bounded raw prefix in memory until settlement so redaction sees split fields together.
                        buffer.Append(outputDelta.AsSpan(0, Math.Min(outputDelta.Length, 16385 - buffer.Length)));
                    }
                }
                if (current && (method is "item/started" or "item/completed") &&
                    data.TryGetProperty("item", out var tool) && Value(tool, "id") is { } keyID &&
                    ToolTitle(tool) is { } title)
                {
                    var key = $"codex/{active.Child?.ID ?? "main"}/{keyID}";
                    var failed = Value(tool, "status") is "failed" or "declined" or "interrupted" ||
                        tool.TryGetProperty("exitCode", out var code) && code.ValueKind == JsonValueKind.Number &&
                        code.TryGetInt64(out var codeVal) && codeVal != 0;
                    if (method == "item/started") activities[key] = title;
                    else if (activities.Remove(key, out var previous) && title == "Codex · web_search")
                        title = previous;
                    string? detail = Value(tool, "type") == "webSearch" ? ExternalWeb.Sources(tool) : null;
                    if (tool.TryGetProperty("exitCode", out var exit) && exit.ValueKind == JsonValueKind.Number && exit.TryGetInt64(out var number))
                        detail = $"退出码 {unchecked((int)number)}";
                    AppliedPatch? patch = null;
                    if (Value(tool, "type") == "fileChange" && tool.TryGetProperty("changes", out var changes))
                    {
                        detail = EditActivity.FromCodex(changes, cwd, additionalRoots);
                        patch = EditActivity.FromCodexPatch(changes, cwd, additionalRoots);
                    }
                    var status = method == "item/started" ? "running" : Value(tool, "status") == "interrupted" ? "interrupted" : failed ? "failed" : "completed";
                    commandOutput.Remove(key, out var buffered);
                    if (Value(tool, "type") == "commandExecution" && TerminalPreview.Codex(tool, terminals.GetValueOrDefault(key), buffered?.ToString()) is { } terminal)
                    {
                        if (status == "running") terminals[key] = terminal;
                        else terminals.Remove(key);
                        channel.Terminal(key, title, status, terminal);
                    }
                    else channel.Activity(key, title, status, detail: detail, patch: patch);
                }
                if (owner != threadId)
                {
                    if (method == "turn/started") turns[owner] = (Value(data.GetProperty("turn"), "id"), active.Child);
                    if (method == "turn/completed" && Value(data.GetProperty("turn"), "id") == active.Turn)
                    {
                        turns[owner] = (null, active.Child);
                        foreach (var item in requests.Values.Where(a => a.Thread == owner)) item.Stop.Cancel();
                    }
                    continue;
                }
                if (method == "thread/tokenUsage/updated" && data.TryGetProperty("tokenUsage", out var tu) &&
                    tu.TryGetProperty("last", out var lastUsage) && lastUsage.ValueKind == JsonValueKind.Object)
                {
                    long? Num(string k) => lastUsage.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n >= 0 ? n : null;
                    var totalTokens = Num("totalTokens") ?? Num("total_tokens");
                    var inputTokens = Num("inputTokens") ?? Num("input_tokens");
                    var outputTokens = Num("outputTokens") ?? Num("output_tokens");
                    if (totalTokens != null || inputTokens != null || outputTokens != null)
                        channel.Account(new() { InputTokenCount = inputTokens, OutputTokenCount = outputTokens, TotalTokenCount = totalTokens });
                }
                if (method == "turn/completed")
                {
                    var turn = data.GetProperty("turn");
                    if (Value(turn, "id") != turnId) continue;
                    if (Value(turn, "status") != "completed")
                    {
                        var errMsg = turn.TryGetProperty("error", out var turnErr) ? Value(turnErr, "message")?.Trim() : null;
                        throw new ExternalAgentException(string.IsNullOrEmpty(errMsg)
                            ? "Codex 本轮执行失败，请检查登录状态和模型。"
                            : "Codex 本轮执行失败：" + ToolActivity.RedactPreview(errMsg, 200));
                    }
                    if (messages.OnlyProgress && offered.Count == 0) throw new ExternalAgentException("Codex 只返回了进度，未收到最终答复。");
                    messages.Finish();
                    await steering.WaitAsync(token);
                    finished = true;
                    steering.Release();
                    return threadId;
                }
                if (!current) continue;
                if (method is "item/started" or "item/completed" && channel is BrowserRun browser &&
                    data.TryGetProperty("item", out var compact) && Value(compact, "type") == "contextCompaction" &&
                    Value(compact, "id") is { Length: > 0 } compactID)
                {
                    browser.NativeCompaction(compactID, method == "item/started" ? "running" : "completed");
                    continue;
                }
                if (method is "item/reasoning/summaryTextDelta" or "item/reasoning/textDelta" && Value(data, "delta") is { Length: > 0 } thought)
                    channel.Reasoning(thought);
                if (method == "item/agentMessage/delta" && Value(data, "itemId") is { Length: > 0 } itemId && Value(data, "delta") is { Length: > 0 } chunk)
                    messages.Update(itemId, null, chunk, false);
                if (method is "item/started" or "item/completed" && data.TryGetProperty("item", out var messageItem) &&
                    Value(messageItem, "type") == "agentMessage" && Value(messageItem, "id") is { Length: > 0 } messageId)
                {
                    messages.Update(messageId, Value(messageItem, "phase"), method == "item/completed" ? Value(messageItem, "text") : null, method == "item/completed");
                    if (method == "item/completed" && channel is BrowserRun { CanAskUser: true } run && Value(messageItem, "delivery") == "async" &&
                        ReadQuestions(messageItem, asynchronous: true) is { Length: > 0 } questions &&
                        QuestionRequest.Supported(questions) && offered.Add(messageId))
                        run.OfferQuestion(messageId, questions);
                }
            }
            throw new EndOfStreamException("Codex ended without a turn receipt.");
        }
        finally
        {
            registerSteer?.Invoke(null);
            lifetime.Cancel();
            if (token.IsCancellationRequested && threadId != null && turnId != null && !peer.HasExited)
            {
                using var interrupt = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { await rpc.SendAsync(new { id = -1, method = "turn/interrupt", @params = new { threadId, turnId } }, interrupt.Token); }
                catch (Exception e) when (e is IOException or OperationCanceledException or InvalidOperationException) { }
            }
            try { peer.StandardInput.Close(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await peer.WaitForExitAsync(grace.Token); }
            catch (OperationCanceledException)
            {
                try { if (!peer.HasExited) peer.Kill(entireProcessTree: true); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                using var killWait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await peer.WaitForExitAsync(killWait.Token); } catch (OperationCanceledException) { }
            }
            try { await pump; } catch (Exception) { }
            foreach (var (key, title) in activities)
            {
                if (terminals.TryGetValue(key, out var terminal))
                    channel.Terminal(key, title, "interrupted", TerminalPreview.Codex(default, terminal, commandOutput.GetValueOrDefault(key)?.ToString())!);
                else channel.Activity(key, title, "interrupted");
            }
            foreach (var item in requests.Values)
            {
                try { await item.Reply; }
                catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
                finally { item.Stop.Dispose(); }
            }
        }
    }

    private static async Task ApproveMCPAsync(Connection rpc, JsonElement id, JsonElement data, ITurnChannel channel,
        CancellationToken token)
    {
        var server = Value(data, "serverName")!;
        var message = Value(data, "message")!;
        var call = new FunctionCallContent(Guid.NewGuid().ToString("N"), server == "heron" ? "codex__heron" : "codex__mcp",
            new Dictionary<string, object?> { ["title"] = server == "heron" ? message : $"[{server}] {message}" });
        var approved = false;
        try { approved = await channel.ApproveAsync(call, null, token).WaitAsync(token); }
        catch (Exception) when (!token.IsCancellationRequested) { }
        await rpc.SendAsync(new { id, result = new { action = approved ? "accept" : "decline", content = approved ? new { } : null } }, token);
    }

    private static bool IsApprovalForm(JsonElement data) => data.TryGetProperty("requestedSchema", out var schema) &&
        schema.ValueKind == JsonValueKind.Object && Value(schema, "type") == "object" &&
        (!schema.TryGetProperty("required", out var required) || required.ValueKind == JsonValueKind.Array && required.GetArrayLength() == 0) &&
        (!schema.TryGetProperty("properties", out var fields) || fields.ValueKind == JsonValueKind.Object && !fields.EnumerateObject().Any());

    // Keep display metadata only. Never persist shell arguments, patches or raw tool results.
    private static string? ToolTitle(JsonElement item)
    {
        if (Value(item, "type") == "webSearch") return ExternalWeb.CodexTitle(item);
        var label = Value(item, "type") switch
        {
            "commandExecution" => "命令",
            "fileChange" => "文件修改",
            "mcpToolCall" => "MCP",
            "dynamicToolCall" => "工具",
            "collabAgentToolCall" => "子 Agent",
            _ => null
        };
        if (label == null) return null;
        var summary = Value(item, "tool");
        if (label == "命令" && item.TryGetProperty("commandActions", out var actions) && actions.ValueKind == JsonValueKind.Array &&
            actions.GetArrayLength() == 1)
        {
            var action = actions[0];
            switch (Value(action, "type"))
            {
                case "read": label = "读取"; summary = Value(action, "name"); break;
                case "search": label = "文件搜索"; summary = Value(action, "query") ?? Value(action, "path"); break;
                case "listFiles": label = "列目录"; summary = Value(action, "path"); break;
            }
        }
        if (label == "文件修改" && item.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array)
            summary = string.Join(", ", changes.EnumerateArray().Take(3).Select(c => Path.GetFileName(Value(c, "path"))));
        return string.IsNullOrWhiteSpace(summary) ? "Codex · " + label : $"Codex · {label} · {summary}";
    }

    private static async Task ApproveAsync(Connection rpc, JsonElement id, string method, JsonElement data, bool writable,
        TargetAgent? child, Func<FunctionCallContent, TargetAgent?, CancellationToken, Task<bool>> approve, CancellationToken token)
    {
        // Never accept a session-wide grant, policy amendment or a request against a read-only chat.
        var details = data.EnumerateObject().Where(p => p.Name is "command" or "reason" or
            "cwd" or "grantRoot" or "networkApprovalContext" or "permissions" or "kind")
            .ToDictionary(p => p.Name, p => (object?)p.Value);
        var name = method.Split('/')[1];
        if (name == "permissions") details["scope"] = "turn";
        var granted = false;
        if (writable)
        {
            var call = new FunctionCallContent(Guid.NewGuid().ToString("N"), "codex__" + name, details);
            try { granted = await approve(call, child, token).WaitAsync(token); }
            catch (Exception) when (!token.IsCancellationRequested) { granted = false; }
        }
        object result = name == "permissions"
            ? new { permissions = granted ? details.GetValueOrDefault("permissions") : new { }, scope = "turn" }
            : new { decision = granted ? "accept" : "decline" };
        await rpc.SendAsync(new { id, result }, token);
    }

    private sealed class Connection(Process peer)
    {
        private readonly SemaphoreSlim _write = new(1, 1);
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
        private int _next;
        internal Channel<JsonElement> Events { get; } = Channel.CreateUnbounded<JsonElement>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

        internal async Task SendAsync(object frame, CancellationToken token)
        {
            await _write.WaitAsync(token);
            try { await peer.StandardInput.WriteLineAsync(JsonSerializer.Serialize(frame, Bridge.Json).AsMemory(), token); }
            finally { _write.Release(); }
        }

        internal async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken token)
        {
            var id = Interlocked.Increment(ref _next);
            var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = reply;
            try
            {
                await SendAsync(new { id, method, @params = parameters }, token);
                var frame = await reply.Task.WaitAsync(token);
                if (frame.TryGetProperty("error", out var error))
                {
                    // Only a definite rejection permits a follow-up. Never replay on timeout or an unknown receipt.
                    if (method == "turn/steer" && string.Equals(Value(error, "message")?.TrimEnd('.', '!'),
                        "no active turn to steer", StringComparison.OrdinalIgnoreCase)) return default;
                    throw new ExternalAgentException(method switch
                    {
                        "thread/resume" => "Codex 原线程续接失败，历史记录已保留。",
                        "turn/steer" => "Codex 未确认本次插话，请检查会话记录。",
                        _ => "Codex 无法启动回合，请检查 CLI 版本、登录状态和所选模型。"
                    });
                }
                return frame.GetProperty("result");
            }
            finally { _pending.TryRemove(id, out _); }
        }

        internal async Task ReadAsync(CancellationToken token)
        {
            Exception? failure = null;
            try
            {
                while (await peer.StandardOutput.ReadLineAsync(token) is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    JsonElement frame;
                    try { frame = JsonSerializer.Deserialize<JsonElement>(line); }
                    catch (JsonException) { continue; }
                    if (frame.ValueKind != JsonValueKind.Object) continue;
                    if (frame.TryGetProperty("method", out _)) Events.Writer.TryWrite(frame);
                    else if (frame.TryGetProperty("id", out var rid) && rid.TryGetInt32(out var id) && _pending.TryGetValue(id, out var request))
                        request.TrySetResult(frame);
                }
            }
            catch (Exception e) { failure = e; }
            finally
            {
                Events.Writer.TryComplete(failure);
                foreach (var request in _pending.Values) request.TrySetException(new EndOfStreamException("Codex process ended."));
            }
        }
    }
}
