using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.AI;

// ACP v1 over UTF-8 stdio. The receive loop stays free during a prompt so it can
// process cancellation and permission replies, including for concurrent sessions.
internal sealed class ACPHost(WebSettings settings, string? provider, string? model, bool fixedWorkspace)
{
    private sealed class Session(ManagedAgent agent)
    {
        public ManagedAgent Agent = agent;
        public CancellationTokenSource? Active;
        public Task Completion = Task.CompletedTask;
        public void Cancel()
        {
            lock (this) Active?.Cancel();
        }
        public bool Busy { get { lock (this) return Active != null; } }
    }
    private readonly Dictionary<string, Session> _sessions = [];
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pending = new();
    private bool _initialized;
    private static void Result(JsonElement id, object result) => Bridge.Send(new { jsonrpc = "2.0", id, result });
    private static void Error(JsonElement id, int code, string message) =>
        Bridge.Send(new { jsonrpc = "2.0", id = id.ValueKind == JsonValueKind.Undefined ? (object?)null : id, error = new { code, message } });
    private static void Update(string sessionId, object update) =>
        Bridge.Send(new { jsonrpc = "2.0", method = "session/update", @params = new { sessionId, update } });
    private static string Field(JsonElement args, string key) => args.GetProperty(key).GetString() ??
        throw new ArgumentException("Missing property.");

    public static async Task RunAsync(string[] args)
    {
        string? provider = null, model = null;
        var options = new List<string>();
        if (args.Length % 2 != 0) throw new ArgumentException("Incomplete ACP startup options.");
        for (var i = 0; i < args.Length; i += 2)
        {
            if (args[i] == "--provider") provider = args[i + 1];
            else if (args[i] == "--model") model = args[i + 1];
            else { options.Add(args[i]); options.Add(args[i + 1]); }
        }
        var settings = WebSettings.Parse(options.ToArray());
        var peer = new ACPHost(settings, provider, model, options.Contains("--workspace") || options.Contains("--config"));
        await peer.ListenAsync();
    }

    private async Task ListenAsync()
    {
        try
        {
            while (await Console.In.ReadLineAsync() is { } line)
            {
                JsonElement id = default;
                try
                {
                    var frame = JsonSerializer.Deserialize<JsonElement>(line);
                    if (frame.ValueKind != JsonValueKind.Object || Field(frame, "jsonrpc") != "2.0")
                    { Error(id, -32600, "Invalid Request"); continue; }
                    frame.TryGetProperty("id", out id);
                    if (!frame.TryGetProperty("method", out var method))
                    {
                        if (id.ValueKind == JsonValueKind.String && _pending.TryRemove(id.GetString()!, out var reply))
                        {
                            var approved = frame.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.Object &&
                                r.TryGetProperty("outcome", out var o) && o.ValueKind == JsonValueKind.Object &&
                                o.TryGetProperty("outcome", out var status) && status.ValueKind == JsonValueKind.String && status.ValueEquals("selected") &&
                                o.TryGetProperty("optionId", out var option) && option.ValueKind == JsonValueKind.String && option.ValueEquals("allow_once");
                            reply.TrySetResult(approved);
                        }
                        continue;
                    }
                    frame.TryGetProperty("params", out var parameters);
                    var name = method.GetString();
                    if (id.ValueKind == JsonValueKind.Undefined)
                    {
                        if (name == "session/cancel" && _sessions.TryGetValue(Field(parameters, "sessionId"), out var session))
                            session.Cancel();
                        continue;
                    }
                    if (!_initialized && name != "initialize") { Error(id, -32600, "Initialize first"); continue; }
                    await DispatchAsync(id, name, parameters);
                }
                catch (JsonException) { Error(id, -32700, "Parse error"); }
                catch (Exception) { if (id.ValueKind != JsonValueKind.Undefined) Error(id, -32602, "Invalid parameters or unavailable session"); }
            }
        }
        finally
        {
            foreach (var session in _sessions.Values) session.Cancel();
            await Task.WhenAll(_sessions.Values.Select(s => s.Completion));
        }
    }

    private async Task DispatchAsync(JsonElement id, string? name, JsonElement args)
    {
        if (name == "initialize")
        {
            if (_initialized || args.GetProperty("protocolVersion").GetInt32() < 1) throw new ArgumentException();
            _initialized = true;
            Result(id, new { protocolVersion = 1, agentInfo = new { name = "Heron.AI", version = "1.0" },
                agentCapabilities = new { loadSession = true, promptCapabilities = new { image = true },
                    sessionCapabilities = new { list = new { }, resume = new { }, close = new { } } },
                authMethods = Array.Empty<object>() });
            return;
        }
        if (name == "session/list")
        {
            var folder = Path.Combine(settings.State, "managed");
            var cwd = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("cwd", out var filter) ? filter.GetString() : null;
            var rows = Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.json")
                .Select(path => TurnStore.Read<ManagedSession>(path)!).Where(s => s is { Kind: "acp" } && (!fixedWorkspace || Same(s.Workspace, settings.Workspace))
                    && (cwd == null || Same(cwd, s.Workspace))).OrderByDescending(s => s.Updated)
                .Select(s => new { sessionId = s.ID, cwd = s.Workspace, title = s.Model,
                    updatedAt = DateTimeOffset.FromUnixTimeMilliseconds(s.Updated).ToString("O") }).ToArray() : [];
            Result(id, new { sessions = rows });
            return;
        }
        if (name is "session/new" or "session/load" or "session/resume")
        {
            var cwd = Field(args, "cwd");
            if (!Path.IsPathFullyQualified(cwd) || !Directory.Exists(cwd) || fixedWorkspace && !Same(settings.Workspace, cwd))
                throw new ArgumentException();
            // Client-supplied stdio servers cannot start outside the host's configured allowlist.
            if (args.TryGetProperty("mcpServers", out var servers) && servers.GetArrayLength() > 0)
            { Error(id, -32602, "Configure trusted servers with --mcp-config."); return; }
            var resume = name != "session/new";
            var key = resume ? Field(args, "sessionId") : Guid.NewGuid().ToString("D");
            if (_sessions.ContainsKey(key)) throw new InvalidOperationException();
            var previous = resume ? TurnStore.Read<ManagedSession>(ManagedAgent.SessionFile(settings.State, key)) : null;
            if (resume && previous?.Kind != "acp") throw new InvalidOperationException();
            var engine = await MakeAsync(Path.GetFullPath(cwd), previous?.Model ?? model);
            var doc = engine.Open(key, resume);
            _sessions.Add(key, new(engine));
            if (name == "session/load")
                foreach (var item in doc.Messages) Update(key, new
                {
                    sessionUpdate = item.Role == "assistant" ? "agent_message_chunk" : "user_message_chunk",
                    content = new { type = "text", text = item.Text }
                });
            Result(id, new { sessionId = key, configOptions = Options(engine), models = new
            {
                currentModelId = engine.Model, availableModels = engine.Models.Select(m => new { modelId = m.Value, name = m.Label })
            } });
            return;
        }
        if (name is not ("session/set_model" or "session/set_config_option" or "session/close" or "session/prompt" or "session/cancel"))
        { Error(id, -32601, "Method not found"); return; }
        var sessionId = Field(args, "sessionId");
        var current = _sessions[sessionId];
        if (name is "session/close" or "session/cancel")
        {
            current.Cancel();
            if (name == "session/close") { await current.Completion; _sessions.Remove(sessionId); }
            Result(id, new { }); return;
        }
        if (current.Busy) { Error(id, -32000, "Session busy"); return; }
        if (name != "session/prompt")
        {
            if (name == "session/set_config_option" && Field(args, "configId") != "model") throw new ArgumentException();
            var target = Field(args, name == "session/set_model" ? "modelId" : "value");
            if (!current.Agent.Models.Any(m => m.Value == target)) throw new ArgumentException();
            if (current.Agent.Model != target)
            {
                var previous = current.Agent.Open(sessionId, true);
                if (previous.Messages.Count > 0) throw new InvalidOperationException();
                var next = await MakeAsync(current.Agent.Workspace, target);
                TurnStore.Write(ManagedAgent.SessionFile(settings.State, sessionId), previous with { Model = next.Model, Scope = next.Scope });
                current.Agent = next;
            }
            Result(id, new { configOptions = Options(current.Agent) }); return;
        }
        var text = new List<string>();
        var files = new List<Upload>();
        foreach (var input in args.GetProperty("prompt").EnumerateArray())
        {
            switch (Field(input, "type"))
            {
                case "text": text.Add(Field(input, "text")); break;
                case "image": files.Add(new("image", Field(input, "mimeType"), Field(input, "data"))); break;
                default: throw new ArgumentException();
            }
        }
        if (files.Count == 0 && !text.Any(t => !string.IsNullOrWhiteSpace(t))) throw new ArgumentException();
        BrowserRun.Files(files.ToArray());
        var active = new CancellationTokenSource();
        lock (current) current.Active = active;
        current.Completion = Task.Run(() => PromptAsync(id, current, sessionId, string.Join("\n", text), files.ToArray(), active.Token));
    }

    private static bool Same(string a, string b) => Path.GetRelativePath(a, b) == ".";
    private Task<ManagedAgent> MakeAsync(string cwd, string? selection) => ManagedAgent.FromSettingsAsync(
        settings with { Workspace = cwd }, provider, selection, "ask", null, null, false, false, null, CancellationToken.None, kind: "acp");
    private static object[] Options(ManagedAgent agent) => [new { id = "model", name = "Model", category = "model",
        type = "select", currentValue = agent.Model, options = agent.Models.Select(m => new { value = m.Value, name = m.Label }) }];

    private async Task PromptAsync(JsonElement id, Session session, string sessionId, string text, Upload[] files, CancellationToken token)
    {
        void Progress(string key, string title, string status, string? parent, string? detail)
        {
            var state = status switch { "running" => "in_progress", "completed" => "completed", _ => "failed" };
            Update(sessionId, new { sessionUpdate = status == "running" ? "tool_call" : "tool_call_update",
                toolCallId = key, title, status = state, kind = "other", _meta = new { parent, detail } });
        }
        async Task<bool> Approve(FunctionCallContent call, CancellationToken ct)
        {
            var challenge = Guid.NewGuid().ToString("N");
            var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_pending.TryAdd(challenge, pending)) throw new InvalidOperationException();
            try
            {
                Progress(call.CallId, call.Name, "running", null, null);
                Bridge.Send(new { jsonrpc = "2.0", id = challenge, method = "session/request_permission",
                    @params = new { sessionId, toolCall = new { toolCallId = call.CallId, title = call.Name, rawInput = call.Arguments },
                        options = new[] { new { optionId = "allow_once", name = "允许一次", kind = "allow_once" },
                            new { optionId = "reject_once", name = "拒绝", kind = "reject_once" } } } });
                return await pending.Task.WaitAsync(ct);
            }
            finally { _pending.TryRemove(challenge, out _); }
        }
        string? reason;
        try
        {
            await session.Agent.RunAsync(sessionId, true, Guid.NewGuid().ToString("D"), text, Approve, token,
                value => Update(sessionId, new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = value } }),
                Progress, files);
            reason = "end_turn";
        }
        catch (Exception) when (token.IsCancellationRequested) { reason = "cancelled"; }
        catch (Exception) { reason = null; }
        // Publish readiness before an ACP client can issue its next turn.
        lock (session)
        {
            session.Active!.Dispose();
            session.Active = null;
            if (reason == null) Error(id, -32603, "Agent turn failed");
            else Result(id, new { stopReason = reason });
        }
    }
}
