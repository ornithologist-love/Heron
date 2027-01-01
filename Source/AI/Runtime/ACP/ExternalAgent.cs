using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

// Browser requests select a registered route, never a URL, process or credential.
internal sealed class ExternalAgentException(string message) : Exception(message);
internal sealed class ExternalChild(ITurnChannel parent, TargetAgent child, bool meterUsage) : ITurnChannel
{
    private readonly StringBuilder _answer = new();
    private readonly List<WebItem> _messages = [];
    public string Answer => _messages.Count == 0 ? _answer.ToString() : WebItem.Answer(_messages);
    public long? ReportedTokens { get; private set; }
    public void Account(UsageDetails usage)
    {
        if (!meterUsage || usage.TotalTokenCount == null && usage.InputTokenCount == null && usage.OutputTokenCount == null) return;
        ReportedTokens = (ReportedTokens ?? 0) + (usage.TotalTokenCount ?? (usage.InputTokenCount ?? 0) + (usage.OutputTokenCount ?? 0));
        parent.Account(usage);
    }
    public void AssistantMessage(WebItem item)
    {
        item.UpsertAssistant(_messages);
        if (parent is BrowserRun run)
            run.AgentText(child.ID, string.Join("\n\n", _messages.Select(i => i.Text)), replace: true);
    }
    public void Text(string delta)
    {
        _answer.Append(delta);
        if (parent is BrowserRun run) run.AgentText(child.ID, delta);
    }
    public void Activity(string id, string title, string status, string? owner = null, string? detail = null, AppliedPatch? patch = null) =>
        parent.Activity(child.ID + ":" + id, title, status, child.ID, detail, patch);
    public void Terminal(string id, string title, string status, TerminalActivity terminal)
    {
        if (parent is BrowserRun run) run.ToolRow(child.ID + ":" + id, title, status, child.ID, null, null, null, terminal: terminal);
        else Activity(id, title, status, detail: terminal.Output);
    }
    public Task<bool> ApproveAsync(FunctionCallContent call, TargetAgent? target, CancellationToken token) =>
        parent.ApproveAsync(call, child, token);
    public string Instructions => parent.Instructions;
    public IChatClient CreateClient(string? model) => parent.CreateClient(model);
    public ChatMessage[] Input(string text, bool first) => [new(ChatRole.User, text)];
}
internal sealed record ExternalAgent(string ID, string? Command = null, string[]? Args = null, Dictionary<string, string>? Env = null,
    string Protocol = "acp", string? Model = null, string? Effort = null, string? Endpoint = null, string? Credential = null,
    string? DisplayLabel = null, CodexAgent.CodexEffort[]? Efforts = null, string? FastServiceTier = null, string? ProviderGroup = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool Installed { get; init; }
    internal Heron.AI.MAF.AGUIModel? Adapter { get; init; }
    internal bool Delegatable => Adapter != null || Protocol is "acp" or "codex";
    internal sealed class SessionCatalog(string file)
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, object[]> _commands = new();
        public object[] Commands(string cwd) => _commands.GetValueOrDefault(cwd) ?? [];
        public void UpdateCommands(string cwd, JsonElement list) => _commands[cwd] = ParseCommands(list);
        public void UpdateModels(JsonElement session)
        {
            try
            {
                var models = ParseACPModels(session);
                if (models.Length > 0) TurnStore.Write(file, models);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            { Console.Error.WriteLine($"AGY model cache: {ex.GetType().Name}"); }
        }
    }
    internal SessionCatalog? AgyCatalog { get; init; }
    // Launcher paths contain the installed version. Keep the same logical CLI thread across updates.
    public string SessionKey => Installed ? TurnStore.Hash(new { ID, Protocol, ProviderGroup, Model, Effort, Installed })
        : Adapter != null ? TurnStore.Hash(new { ID, Protocol, ProviderGroup, Model, Endpoint, Adapter.ThreadScope })
        : Protocol == "ag-ui" ? TurnStore.Hash(new { ID, Protocol, Model, Endpoint, Credential })
        : Protocol == "acp" && Model == null ? TurnStore.Hash(new { ID, Command, Args })
        : TurnStore.Hash(new { ID, Protocol, Command, Args, Model, Effort });
    public string DisplayName => DisplayLabel ?? (Model == null
        ? (ID == "agy" ? "Antigravity" : ID == "cursor" ? "Cursor" : ID)
        : Protocol == "codex" ? Model
        : $"{(ID == "cursor" ? "Cursor" : ID == "agy" ? "Antigravity" : ID)} · {Model}");

    public static string[] PrepareACPArgs(string[] baseArgs, string? group, string permission, string[]? additionalRoots = null)
    {
        var list = baseArgs.ToList();
        var acpIndex = list.IndexOf("acp");
        if (acpIndex < 0) return baseArgs;
        var fullAccess = permission == ChatPermission.FullAccess;
        if (string.Equals(group, "cursor", StringComparison.OrdinalIgnoreCase))
        {
            for (var i = list.Count - 1; i >= 0; i--)
            {
                if (list[i] == "--sandbox")
                {
                    list.RemoveAt(i);
                    if (i < list.Count && !list[i].StartsWith('-')) list.RemoveAt(i);
                }
                else if (list[i].StartsWith("--sandbox=", StringComparison.Ordinal))
                {
                    list.RemoveAt(i);
                }
            }
            acpIndex = list.IndexOf("acp");
            var flags = new List<string>();
            if (!list.Contains("--disable-auto-update")) flags.Add("--disable-auto-update");
            flags.Add("--sandbox");
            flags.Add(fullAccess ? "disabled" : "enabled");
            list.InsertRange(acpIndex, flags);
            return list.ToArray();
        }
        if (string.Equals(group, "agy", StringComparison.OrdinalIgnoreCase))
        {
            list.RemoveAll(a => a == "--sandbox" || a.StartsWith("--sandbox=", StringComparison.Ordinal)
                || a == "--dangerously-skip-permissions" || a.StartsWith("--dangerously-skip-permissions=", StringComparison.Ordinal));
            acpIndex = list.IndexOf("acp");
            var insert = new List<string> { fullAccess ? "--dangerously-skip-permissions" : "--sandbox" };
            foreach (var root in additionalRoots ?? [])
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                insert.Add("--add-dir");
                insert.Add(root);
            }
            list.InsertRange(acpIndex + 1, insert);
            return list.ToArray();
        }
        return baseArgs;
    }

    public static CodexAgent.CodexModelInfo[] ListACPModels(ExternalAgent template)
    {
        var sess = ProbeACPAsync(template, Path.GetTempPath(), false, default).GetAwaiter().GetResult();
        return ParseACPModels(sess);
    }

    private static CodexAgent.CodexModelInfo[] ParseACPModels(JsonElement sess)
    {
        if (sess.ValueKind != JsonValueKind.Object) return [];
        try
        {
            var effortOpt = ReasoningOption(sess);
            var efforts = new List<CodexAgent.CodexEffort>();
            var defaultEffort = StringField(effortOpt, "currentValue");
            if (effortOpt.ValueKind == JsonValueKind.Object && effortOpt.TryGetProperty("options", out var effOpts) && effOpts.ValueKind == JsonValueKind.Array)
            {
                foreach (var opt in FlattenOptions(effOpts))
                {
                    var eid = StringField(opt, "value");
                    if (!string.IsNullOrWhiteSpace(eid))
                        efforts.Add(new(eid, StringField(opt, "name") ?? eid, StringField(opt, "description")));
                }
            }
            var models = new List<CodexAgent.CodexModelInfo>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var modelOpt = ModelOption(sess);
            if (modelOpt.ValueKind == JsonValueKind.Object && modelOpt.TryGetProperty("options", out var mOpts) && mOpts.ValueKind == JsonValueKind.Array)
            {
                foreach (var opt in FlattenOptions(mOpts))
                {
                    var mid = StringField(opt, "value");
                    if (string.IsNullOrWhiteSpace(mid) || !seen.Add(mid)) continue;
                    models.Add(new(mid, StringField(opt, "name") ?? mid, efforts.ToArray(), defaultEffort, null));
                }
            }
            else if (sess.TryGetProperty("models", out var mObj) && mObj.TryGetProperty("availableModels", out var avail) && avail.ValueKind == JsonValueKind.Array)
            {
                foreach (var opt in avail.EnumerateArray())
                {
                    var mid = StringField(opt, "modelId");
                    if (string.IsNullOrWhiteSpace(mid) || !seen.Add(mid)) continue;
                    models.Add(new(mid, StringField(opt, "name") ?? mid, efforts.ToArray(), defaultEffort, null));
                }
            }
            return models.ToArray();
        }
        catch (InvalidOperationException) { return []; }
    }

    internal bool SupportsCommands => Protocol == "codex" || Protocol == "acp" && (ProviderGroup ?? ID) is "agy" or "cursor";

    public async Task<object[]> ListCommandsAsync(string cwd, CancellationToken token, bool interactive = false)
    {
        if (!SupportsCommands) return [];
        if (Protocol == "codex")
            return await CodexAgent.ListCommandsAsync(StartInfo(cwd, "read-only"), token);
        // Background completion must not start Antigravity: session/new can open a login window.
        if (AgyCatalog != null)
        {
            var cached = AgyCatalog.Commands(cwd);
            if (!interactive || cached.Length > 0) return cached;
        }
        else if (!interactive && (ProviderGroup ?? ID) == "agy") return [];
        var reported = await ProbeACPAsync(this, cwd, true, token);
        if (AgyCatalog != null && reported.ValueKind == JsonValueKind.Array)
        {
            AgyCatalog.UpdateCommands(cwd, reported);
            return AgyCatalog.Commands(cwd);
        }
        return ParseCommands(reported);
    }

    private static object[] ParseCommands(JsonElement list)
    {
        if (list.ValueKind != JsonValueKind.Array) return [];
        return list.EnumerateArray().Select(item => new { name = StringField(item, "name"), description = StringField(item, "description") })
            .Where(c => c.name is { Length: > 0 and <= 128 } name && !name.Any(char.IsWhiteSpace) && !name.StartsWith('/'))
            .DistinctBy(c => c.name).Take(512).ToArray();
    }

    internal ProcessStartInfo StartInfo(string cwd, string permission, string[]? additionalRoots = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Command);
        var start = new ProcessStartInfo(Command)
        {
            WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false, true)
        };
        var effectiveArgs = Protocol == "acp" ? PrepareACPArgs(Args ?? [], ProviderGroup ?? ID, permission, additionalRoots) : (Args ?? []);
        foreach (var arg in effectiveArgs) start.ArgumentList.Add(arg);
        // Do not forward model credentials, host control tokens or injected runtimes.
        start.Environment.Clear();
        // Forward standard OS and toolchain variables, not ambient proxies (which may embed credentials).
        foreach (var key in new[] { "PATH", "PATHEXT", "ComSpec", "SystemRoot", "SystemDrive", "WINDIR",
            "ProgramFiles", "ProgramFiles(x86)", "CommonProgramFiles", "ProgramData", "ALLUSERSPROFILE",
            "HOME", "HOMEDRIVE", "HOMEPATH", "USERPROFILE", "USERNAME", "APPDATA", "LOCALAPPDATA",
            "TEMP", "TMP", "TMPDIR", "LANG", "PROCESSOR_ARCHITECTURE", "DOTNET_ROOT", "PSModulePath",
            "SSL_CERT_FILE", "NODE_EXTRA_CA_CERTS" })
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        if (Env != null) foreach (var pair in Env) start.Environment[pair.Key] = pair.Value;

        return start;
    }

    private static async Task<JsonElement> ProbeACPAsync(ExternalAgent template, string cwd, bool commands, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(template.Command) || !File.Exists(template.Command)) return default;
        try
        {
            var start = template.StartInfo(cwd, "read-only");
            using var peer = Process.Start(start);
            if (peer == null) return default;
            _ = peer.StandardError.BaseStream.CopyToAsync(Stream.Null);
            peer.StandardInput.NewLine = "\n";
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var seq = 0;

            var updates = new Dictionary<string, JsonElement>();
            async Task<JsonElement?> Receive(int? id, string? sessionID = null)
            {
                while (await peer.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (commands && StringField(root, "method") == "session/update" &&
                            root.TryGetProperty("params", out var data) && StringField(data, "sessionId") is { } sid &&
                            data.TryGetProperty("update", out var update) && StringField(update, "sessionUpdate") == "available_commands_update" &&
                            update.TryGetProperty("availableCommands", out var list) && list.ValueKind == JsonValueKind.Array)
                        {
                            if (sid == sessionID) return list.Clone();
                            if (id != null) updates[sid] = list.Clone();
                        }
                        if (id != null && root.TryGetProperty("id", out var rid) && rid.ValueKind == JsonValueKind.Number && rid.TryGetInt32(out var value) && value == id)
                            return root.TryGetProperty("result", out var res) ? res.Clone() : null;
                    }
                    catch (JsonException) { }
                }
                return null;
            }

            async Task<JsonElement?> Request(string method, object @params)
            {
                var id = ++seq;
                var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params }, Bridge.Json);
                peer.StandardInput.WriteLine(json);
                peer.StandardInput.Flush();
                return await Receive(id);
            }

            try
            {
                var init = await Request("initialize", new { protocolVersion = 1, clientCapabilities = new { },
                    clientInfo = new { name = "Heron.AI", version = "1.0" } });
                if (init == null) return default;
                var session = await Request("session/new", new { cwd, mcpServers = Array.Empty<object>() });
                if (session is not { ValueKind: JsonValueKind.Object } sess) return default;

                if (!commands) return sess;
                if (StringField(sess, "sessionId") is not { Length: > 0 } id) return default;
                if (updates.TryGetValue(id, out var early)) return early;
                return await Receive(null, id) ?? default;
            }
            finally
            {
                try { if (!peer.HasExited) peer.Kill(entireProcessTree: true); } catch { }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return default; }
    }

    // Native commands must stay the first token, even with orchestration or restored history.
    internal static string PromptWithContext(string text, string? context) => string.IsNullOrEmpty(context) ? text :
        text.StartsWith('/') ? text + "\n\n" + context : context + "\n\n" + text;

    internal static object[] Input(string text, Upload[]? files, bool codex, bool images = true)
    {
        var blocks = new List<object>();
        if (text.Length != 0) blocks.Add(new { type = "text", text });
        foreach (var file in files ?? [])
        {
            if (file.MediaType == "text/plain")
            {
                var document = (TextContent)BrowserRun.Files([file]).Single();
                blocks.Add(new { type = "text", text = document.Text });
            }
            else if (!images) throw new ExternalAgentException("当前 ACP 模型未声明图片输入能力，请切换模型或移除图片。");
            else if (codex) blocks.Add(new { type = "image", url = $"data:{file.MediaType};base64,{file.Base64}" });
            else blocks.Add(new { type = "image", mimeType = file.MediaType, data = file.Base64 });
        }
        return blocks.ToArray();
    }

    private sealed record FollowUp(int ID, TaskCompletionSource<bool> Receipt, Task Recorded);

    public async Task<string?> RunAsync(string workspace, string? resumeID, string text, ITurnChannel channel,
        CancellationToken token, string permission, Action<Func<WebPrompt, CancellationToken, Task<bool>>?> registerSteer,
        Action<string> checkpoint, string? effortOverride = null, bool fast = false, Upload[]? files = null,
        WorkflowMCP? workflow = null, string[]? additionalRoots = null, string? context = null, bool scopedWorkspaceTools = false,
        IReadOnlyDictionary<string, JsonElement>? options = null)
    {
        token.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(ID);
        if (Protocol == "ag-ui")
        {
            var documents = BrowserRun.Files(files).Select(part => part is TextContent document ? document.Text :
                throw new ExternalAgentException("AG-UI 仅支持文本附件。"));
            var message = string.Join("\n\n", new[] { text }.Concat(documents).Where(part => part.Length != 0));
            return await AGUIAgent.RunAsync(this, workspace, resumeID, message, context, effortOverride, options,
                channel, checkpoint, token);
        }
        var cwd = Path.GetFullPath(workspace);
        var start = StartInfo(cwd, permission, additionalRoots);

        if (Protocol == "codex")
        {
            var effectiveEffort = string.IsNullOrWhiteSpace(effortOverride) ? (Effort ?? "medium") : effortOverride;
            var tier = FastServiceTier != null ? (fast ? FastServiceTier : "default") : null;
            return await CodexAgent.RunAsync(start, resumeID, text, channel, token, Model!, effectiveEffort,
                permission, registerSteer, checkpoint, tier, files, workflow, additionalRoots, context);
        }

        await using var readTools = permission == "read-only" && (channel is ExternalChild || scopedWorkspaceTools)
            ? new WorkflowMCP(new ACPWorkspace(cwd, additionalRoots ?? []).Tools(), token, "heron_workspace") : null;
        if (readTools != null)
        {
            var guide = "Do not use shell or write tools in this read-only session.";
            guide += " Use the heron_workspace MCP list_directory, read_file, and grep_files tools for workspace exploration." +
                ((additionalRoots?.Length ?? 0) == 0 ? "" : " Additional roots: " + string.Join(", ", additionalRoots!.Select(root => WorkspaceFileStore.Prefix(root) + " = " + root)));
            context = context == null ? guide : context + "\n" + guide;
        }
        var trustedMCP = new[] { workflow, readTools }.OfType<WorkflowMCP>().ToArray();
        using var peer = Process.Start(start) ?? throw new IOException("ACP process did not start.");
        _ = peer.StandardError.BaseStream.CopyToAsync(Stream.Null);
        peer.StandardInput.NewLine = "\n";
        var sequence = 0;
        bool images = false;
        var receivedText = false;
        var permissionDenied = false;
        var tools = new Dictionary<string, (string Kind, string Title, string? Path, string? Detail, string Status, AppliedPatch? Patch, TerminalActivity? Terminal)>();
        string? sessionId = null;
        var interactions = new Dictionary<string, (CancellationTokenSource Stop, Task Reply)>();
        var write = new SemaphoreSlim(1, 1);
        var steerReplies = new System.Collections.Concurrent.ConcurrentDictionary<int, TaskCompletionSource<bool>>();
        using var promptLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var canSteer = false;
        var promptSteering = false;
        var promptOpen = false;
        FollowUp? nextPrompt = null;

        Task WriteFrame(object frame, CancellationToken ct) =>
            peer.StandardInput.WriteLineAsync(JsonSerializer.Serialize(frame, Bridge.Json).AsMemory(), ct);

        async Task Send(object message, CancellationToken ct)
        {
            await write.WaitAsync(ct);
            try { await WriteFrame(message, ct); }
            finally { write.Release(); }
        }

        // ACP extensions are opt-in. Antigravity accepts a new prompt on the active session
        // and immediately ends the previous RPC. Keep consuming the same turn under the new ID.
        async Task<bool> Steer(WebPrompt message, CancellationToken ct)
        {
            if (promptLifetime.IsCancellationRequested) return false;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, promptLifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var id = Interlocked.Increment(ref sequence);
            var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (promptSteering)
            {
                await write.WaitAsync(timeout.Token);
                try
                {
                    if (!promptOpen || nextPrompt != null) return false;
                    var prompt = Input(message.Text, message.Files, false, images);
                    await WriteFrame(new { jsonrpc = "2.0", id, method = "session/prompt",
                        @params = new { sessionId, prompt } }, timeout.Token);
                    nextPrompt = new(id, receipt, message.Recorded);
                }
                finally { write.Release(); }
                return await receipt.Task.WaitAsync(timeout.Token);
            }
            steerReplies[id] = receipt;
            try
            {
                await Send(new { jsonrpc = "2.0", id, method = "_session/steering",
                    @params = new { sessionId, prompt = Input(message.Text, message.Files, false, images) } }, timeout.Token);
                return await receipt.Task.WaitAsync(timeout.Token);
            }
            finally { steerReplies.TryRemove(id, out _); }
        }

        // Questions and permissions share the pipe and cancellation, never the approval policy.
        async Task RespondAsync(string method, JsonElement id, JsonElement data, bool current, CancellationToken stop)
        {
            object? result = null;
            var denied = false;
            try
            {
                if (current && method == "session/request_permission" && !ACPQuestions.IsChoice(data))
                {
                    var decision = await Permission(data, permission, trustedMCP, (call, ct) => channel.ApproveAsync(call, null, ct), stop);
                    denied = decision.Denied;
                    if (decision.OptionId != null) result = new { outcome = new { outcome = "selected", optionId = decision.OptionId } };
                }
                else if (current && channel.CanAskUser)
                    result = await ACPQuestions.AnswerAsync(method, data, channel, stop);
            }
            catch (Exception) { /* Cancel an invalid, withdrawn or interrupted request. */ }
            if (denied && !stop.IsCancellationRequested) Volatile.Write(ref permissionDenied, true);
            if (result == null || stop.IsCancellationRequested)
                result = method == "elicitation/create" ? new { action = "cancel" } : new { outcome = new { outcome = "cancelled" } };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await Send(new { jsonrpc = "2.0", id, result }, deadline.Token); }
            catch (Exception e) when (e is IOException or OperationCanceledException or InvalidOperationException or ObjectDisposedException)
            {
                promptLifetime.Cancel();
            }
        }

        async Task<JsonElement> Request(string method, object parameters, CancellationToken ct)
        {
            var id = Interlocked.Increment(ref sequence);
            await Send(new { jsonrpc = "2.0", id, method, @params = parameters }, ct);
            if (method == "session/prompt" && (canSteer || promptSteering))
            {
                promptOpen = true;
                registerSteer(Steer);
            }
            while (await peer.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonDocument document;
                try { document = JsonDocument.Parse(line); }
                catch (JsonException) { continue; }
                using var owned = document;
                var frame = document.RootElement;
                if (frame.ValueKind != JsonValueKind.Object || StringField(frame, "jsonrpc") != "2.0") continue;
                var hasID = frame.TryGetProperty("id", out var replyID);
                if (StringField(frame, "method") is not { } incoming)
                {
                    if (promptSteering && method == "session/prompt" && hasID && replyID.TryGetInt32(out var ack))
                    {
                        // Serialize end-of-turn with the write so the peer cannot acknowledge
                        // the old prompt before the replacement ID has been installed.
                        FollowUp? accepted = null;
                        FollowUp? rejected = null;
                        await write.WaitAsync(ct);
                        try
                        {
                            if (ack == id)
                            {
                                if (nextPrompt != null && frame.TryGetProperty("result", out var ended) &&
                                    StringField(ended, "stopReason") == "end_turn")
                                {
                                    accepted = nextPrompt;
                                    nextPrompt = null;
                                    id = accepted.ID;
                                }
                                else
                                {
                                    promptOpen = false;
                                    rejected = nextPrompt;
                                    nextPrompt = null;
                                }
                            }
                            else if (ack == nextPrompt?.ID && frame.TryGetProperty("error", out _))
                            {
                                nextPrompt.Receipt.TrySetResult(false);
                                nextPrompt = null;
                                continue;
                            }
                        }
                        finally { write.Release(); }
                        rejected?.Receipt.TrySetResult(false);
                        if (accepted != null)
                        {
                            accepted.Receipt.TrySetResult(true);
                            await accepted.Recorded.WaitAsync(ct);
                            continue;
                        }
                    }
                    if (hasID && replyID.TryGetInt32(out var reply) && steerReplies.TryGetValue(reply, out var receipt))
                    {
                        var outcome = frame.TryGetProperty("result", out var result) ? StringField(result, "outcome") : null;
                        if (outcome is "injected" or "promptRequired") receipt.TrySetResult(outcome == "injected");
                        else receipt.TrySetException(new InvalidDataException("Unknown ACP steering outcome."));
                        continue;
                    }
                    if (!hasID || !replyID.TryGetInt32(out var replyNum) || replyNum != id) throw new InvalidDataException("Unexpected ACP response.");
                    if (frame.TryGetProperty("error", out var error))
                    {
                        if (error.TryGetProperty("code", out var code) && code.TryGetInt32(out var n) && n == -32000)
                            throw new ExternalAgentException("请先在本机登录外部 Agent，然后重试。");
                        var msg = StringField(error, "message")?.Trim();
                        var detail = string.IsNullOrEmpty(msg) ? "" : "：" + ToolActivity.RedactPreview(msg, 200);
                        throw new ExternalAgentException($"ACP {method} 请求失败{detail}");
                    }
                    return frame.GetProperty("result").Clone();
                }

                frame.TryGetProperty("params", out var data);
                // session/load replays old messages. Only publish the current prompt's assistant text.
                var current = method == "session/prompt" && sessionId != null && StringField(data, "sessionId") == sessionId;
                if (!hasID)
                {
                    if (incoming == "$/cancel_request" && data.ValueKind == JsonValueKind.Object &&
                        data.TryGetProperty("requestId", out var requestId) && interactions.TryGetValue(requestId.GetRawText(), out var pending))
                        pending.Stop.Cancel();
                    if (AgyCatalog != null && incoming == "session/update" && data.TryGetProperty("update", out var catalogUpdate)
                        && StringField(catalogUpdate, "sessionUpdate") == "available_commands_update"
                        && catalogUpdate.TryGetProperty("availableCommands", out var commands))
                        AgyCatalog.UpdateCommands(cwd, commands);
                    if (current && channel is BrowserRun browser && incoming == "session/update" &&
                        data.TryGetProperty("update", out var compact) &&
                        StringField(compact, "sessionUpdate") is "compaction_update" or "compaction_summary_chunk")
                        ACPCompaction(browser, compact);
                    else if (current && incoming == "session/update" && data.TryGetProperty("update", out var update)
                        && StringField(update, "sessionUpdate") == "agent_message_chunk"
                        && update.TryGetProperty("content", out var content) && StringField(content, "type") == "text"
                        && StringField(content, "text") is { Length: > 0 } chunk)
                    {
                        receivedText |= !string.IsNullOrWhiteSpace(chunk);
                        channel.Text(chunk);
                    }
                    else if (current && incoming == "session/update" && data.TryGetProperty("update", out var thoughtUpdate)
                        && StringField(thoughtUpdate, "sessionUpdate") == "agent_thought_chunk"
                        && thoughtUpdate.TryGetProperty("content", out var thoughtContent) && StringField(thoughtContent, "type") == "text"
                        && StringField(thoughtContent, "text") is { Length: > 0 } thoughtChunk)
                    {
                        channel.Reasoning(thoughtChunk);
                    }
                    else if (current && incoming == "session/update" && data.TryGetProperty("update", out var tool)
                        && StringField(tool, "sessionUpdate") is "tool_call" or "tool_call_update"
                        && StringField(tool, "toolCallId") is { Length: > 0 } key)
                    {
                        // Keep raw tool arguments in the live permission prompt, never in the transcript.
                        var previousTool = tools.GetValueOrDefault(key);
                        var kind = previousTool.Kind is "web_search" or "web_fetch"
                            ? previousTool.Kind : StringField(tool, "kind") ?? previousTool.Kind ?? "other";
                        var title = StringField(tool, "title")?.Trim();
                        if (ExternalWeb.ACP(kind, title, tool) is { } web)
                            (kind, title) = web;
                        if (string.IsNullOrEmpty(title)) title = previousTool.Title ?? "";
                        var path = ToolPath(tool) ?? previousTool.Path;
                        var detail = (kind == "web_search" ? ExternalWeb.Sources(tool) : ToolDetail(tool, cwd, additionalRoots)) ?? previousTool.Detail;
                        var patch = (tool.TryGetProperty("content", out var diffEntries) ? EditActivity.FromACPPatch(diffEntries, cwd, additionalRoots) : null) ?? previousTool.Patch;
                        // ACP updates are deltas. A late content-only update must not restart a finished call.
                        var status = StringField(tool, "status") switch
                        {
                            "completed" => "completed", "failed" => "failed", _ => previousTool.Status ?? "running"
                        };
                        var terminal = kind == "execute" ? TerminalPreview.ACP(tool, previousTool.Terminal) : null;
                        tools[key] = (kind, title.Length > 256 ? title[..256] + "…" : title, path, detail, status, patch, terminal);
                        var label = kind is "read" or "edit" or "delete" or "move" or "search" or
                            "execute" or "think" or "fetch" or "switch_mode" or "web_search" or "web_fetch" ? "ACP · " + kind : "ACP · other";
                        var summary = tools[key].Title;
                        if (path != null && kind is "read" or "edit" or "move" or "delete")
                            summary = summary.Length == 0 || summary.Contains(path, StringComparison.OrdinalIgnoreCase)
                                ? path : $"{path} — {summary}";
                        if (summary.Length > 0) label += " · " + summary;
                        var activityId = "acp-" + TurnStore.Hash(key);
                        if (terminal != null) channel.Terminal(activityId, "ACP · execute", status, terminal);
                        else channel.Activity(activityId, ToolActivity.RedactPreview(label, 512), status, detail: detail, patch: patch);
                    }
                    continue;
                }

                if (incoming == "elicitation/create" && (!channel.CanAskUser || StringField(data, "mode") != "form"))
                    await Send(new { jsonrpc = "2.0", id = replyID, error = new { code = -32602, message = "Unsupported elicitation mode" } }, ct);
                else if (incoming is "session/request_permission" or "cursor/ask_question" or "elicitation/create")
                {
                    // Cursor sends no sessionId on its extension. There is exactly one active prompt on this connection.
                    if (incoming == "cursor/ask_question" && method == "session/prompt" && sessionId != null &&
                        data.ValueKind == JsonValueKind.Object && !data.TryGetProperty("sessionId", out _)) current = true;
                    var key = replyID.GetRawText();
                    if (interactions.TryGetValue(key, out var previous))
                    {
                        if (!previous.Reply.IsCompleted) throw new InvalidDataException("Duplicate ACP interaction request.");
                        previous.Stop.Dispose();
                    }
                    var stop = CancellationTokenSource.CreateLinkedTokenSource(promptLifetime.Token);
                    interactions[key] = (stop, RespondAsync(incoming, replyID.Clone(), data.Clone(), current, stop.Token));
                }
                else
                {
                    // No filesystem, terminal or other host capabilities are advertised.
                    await Send(new { jsonrpc = "2.0", id = replyID,
                        error = new { code = -32601, message = "Method not found" } }, ct);
                }
            }
            throw new EndOfStreamException($"ACP ended during {method}.");
        }

        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
            startup.CancelAfter(TimeSpan.FromSeconds(30));
            var clientCapabilities = new Dictionary<string, object>();
            if (channel.CanAskUser) clientCapabilities["elicitation"] = new { form = new { } };
            if (channel is BrowserRun) clientCapabilities["session"] = new { compaction = new { } };
            var init = await Request("initialize", new { protocolVersion = 1, clientCapabilities,
                clientInfo = new { name = "Heron.AI", version = "1.0" } }, startup.Token);
            if (init.GetProperty("protocolVersion").GetInt32() != 1)
                throw new InvalidDataException("ACP protocol version 1 is required.");
            canSteer = init.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object &&
                meta.TryGetProperty("steering", out var steering) && StringField(steering, "idleBehavior") == "promptRequired" &&
                steering.TryGetProperty("supported", out var supported) && supported.ValueKind == JsonValueKind.True;
            promptSteering = !canSteer && init.TryGetProperty("agentInfo", out var info) &&
                StringField(info, "name") == "Antigravity ACP Server";
            images = init.TryGetProperty("agentCapabilities", out var caps) &&
                caps.TryGetProperty("promptCapabilities", out var prompts) &&
                prompts.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.True;
            // ACP's first text block is the native slash command when present. Keep the
            // host instructions in a separate block so they cannot become command arguments.
            var blocks = text.StartsWith('/') && !string.IsNullOrEmpty(context)
                ? [.. Input(text, files, false, images), new { type = "text", text = context }]
                : Input(PromptWithContext(text, context), files, false, images);
            var mcpServers = new[] { workflow, readTools }.OfType<WorkflowMCP>().Select(server => server.ACP).ToArray();
            JsonElement session;
            if (resumeID == null)
            {
                session = await Request("session/new", new { cwd, mcpServers }, startup.Token);
                sessionId = StringField(session, "sessionId");
                if (string.IsNullOrWhiteSpace(sessionId)) throw new InvalidDataException("Missing ACP session ID.");
            }
            else
            {
                if (!init.TryGetProperty("agentCapabilities", out var capabilities)
                    || !capabilities.TryGetProperty("loadSession", out var load) || load.ValueKind != JsonValueKind.True)
                    throw new InvalidOperationException("This ACP agent cannot reload a saved session.");
                session = await Request("session/load", new { cwd, mcpServers, sessionId = resumeID }, startup.Token);
                if (StringField(session, "sessionId") is { } loaded && loaded != resumeID)
                    throw new InvalidDataException("Unexpected ACP session ID.");
                sessionId = resumeID;
            }
            AgyCatalog?.UpdateModels(session);
            if (!string.IsNullOrWhiteSpace(Model))
            {
                // Negotiate the server's actual option ID, including Cursor's per-model parameters.
                // Recheck on load, since a CLI's default can change between two prompts.
                var config = ModelOption(session);
                if (StringField(config, "id") is { } configId)
                {
                    var value = SelectModel(config.GetProperty("options"), "value", Model);
                    if (StringField(config, "currentValue") != value)
                    {
                        var result = await Request("session/set_config_option", new { sessionId, configId, value }, startup.Token);
                        if (StringField(ModelOption(result), "currentValue") != value)
                            throw new ExternalAgentException("ACP 未确认选中的模型，已停止发送。");
                    }
                }
                else if (session.TryGetProperty("models", out var models) && models.TryGetProperty("availableModels", out var available))
                {
                    var modelId = SelectModel(available, "modelId", Model);
                    if (StringField(models, "currentModelId") != modelId)
                        await Request("session/set_model", new { sessionId, modelId }, startup.Token);
                }
                else throw new ExternalAgentException("ACP 未提供模型选项，已停止发送。");
            }
            if (!string.IsNullOrWhiteSpace(effortOverride))
            {
                var effortOpt = ReasoningOption(session);
                if (StringField(effortOpt, "id") is { } effortConfigId && StringField(effortOpt, "currentValue") != effortOverride)
                {
                    try { await Request("session/set_config_option", new { sessionId, configId = effortConfigId, value = effortOverride }, startup.Token); }
                    catch { }
                }
            }
            checkpoint(sessionId);
            var completed = await Request("session/prompt", new { sessionId, prompt = blocks }, promptLifetime.Token);
            if (completed.TryGetProperty("usage", out var usageObj) && usageObj.ValueKind == JsonValueKind.Object)
            {
                long? Num(string k) => usageObj.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n >= 0 ? n : null;
                var inputTokens = Num("inputTokens") ?? Num("input_tokens");
                var outputTokens = Num("outputTokens") ?? Num("output_tokens");
                var totalTokens = Num("totalTokens") ?? Num("total_tokens");
                if (totalTokens != null || inputTokens != null || outputTokens != null)
                    channel.Account(new() { InputTokenCount = inputTokens, OutputTokenCount = outputTokens, TotalTokenCount = totalTokens });
            }
            var stopReason = StringField(completed, "stopReason");
            token.ThrowIfCancellationRequested();
            if (!receivedText && Volatile.Read(ref permissionDenied))
                throw new ExternalAgentException("ACP 工具权限被拒绝，未能产出回复。");
            if (stopReason == "cancelled") throw new ExternalAgentException("外部 Agent 取消了当前回合。");
            if (stopReason is not ("end_turn" or "max_tokens"))
                throw new ExternalAgentException(string.IsNullOrWhiteSpace(stopReason) ? "ACP 未正常结束当前回合。" : $"ACP 回合未正常结束（{stopReason}）。");
            if (!receivedText) throw new InvalidOperationException(TurnStore.EmptyReply);
            return sessionId;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && sessionId != null && !peer.HasExited)
        {
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                await Send(new { jsonrpc = "2.0", method = "session/cancel", @params = new { sessionId } }, grace.Token);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or InvalidOperationException) { }
            throw;
        }
        finally
        {
            registerSteer(null);
            promptLifetime.Cancel();
            if (await write.WaitAsync(TimeSpan.FromSeconds(1)))
            {
                try { peer.StandardInput.Close(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
                finally { write.Release(); }
            }
            else
            {
                try { peer.StandardInput.Close(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            }
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await peer.WaitForExitAsync(grace.Token); }
            catch (OperationCanceledException)
            {
                try { if (!peer.HasExited) peer.Kill(entireProcessTree: true); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                using var killWait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await peer.WaitForExitAsync(killWait.Token); } catch (OperationCanceledException) { }
            }
            try { await Task.WhenAll(interactions.Values.Select(request => request.Reply)).WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception) { }
            foreach (var request in interactions.Values) request.Stop.Dispose();
        }
    }

    internal static JsonElement ModelOption(JsonElement session) =>
        session.ValueKind == JsonValueKind.Object && session.TryGetProperty("configOptions", out var options) &&
        options.ValueKind == JsonValueKind.Array
            ? options.EnumerateArray().FirstOrDefault(option => StringField(option, "category") == "model" ||
                StringField(option, "id") == "model") : default;

    private static JsonElement ReasoningOption(JsonElement session) =>
        session.ValueKind == JsonValueKind.Object && session.TryGetProperty("configOptions", out var options) &&
        options.ValueKind == JsonValueKind.Array
            ? options.EnumerateArray().FirstOrDefault(option =>
                StringField(option, "category") is "thought_level" or "reasoning" ||
                StringField(option, "id") is "thought_level" or "reasoning" or "reasoning_effort" or "effort") : default;

    private static IEnumerable<JsonElement> FlattenOptions(JsonElement array)
    {
        foreach (var item in array.EnumerateArray())
        {
            if (item.TryGetProperty("options", out var nested) && nested.ValueKind == JsonValueKind.Array)
                foreach (var child in FlattenOptions(nested)) yield return child;
            else yield return item;
        }
    }

    private static string SelectModel(JsonElement options, string field, string model)
    {
        var matches = new HashSet<string>(StringComparer.Ordinal);
        foreach (var option in FlattenOptions(options))
        {
            if (StringField(option, field) is not { Length: > 0 } id) continue;
            if (id == model) return id;
            if (StringField(option, "name") == model) matches.Add(id);
        }
        return matches.Count == 1 ? matches.Single()
            : throw new ExternalAgentException("ACP 未提供唯一匹配的模型，已停止发送。");
    }

    private static string? ToolPath(JsonElement tool)
    {
        var paths = new List<string>();
        foreach (var field in new[] { "locations", "content" })
            if (tool.TryGetProperty(field, out var entries) && entries.ValueKind == JsonValueKind.Array)
                foreach (var entry in entries.EnumerateArray())
                    if (StringField(entry, "path") is { Length: > 0 } path)
                        paths.Add(Path.GetFileName(path));
        if (paths.Count == 0 && tool.TryGetProperty("rawInput", out var input))
            foreach (var key in new[] { "file_path", "path", "filePath", "TargetFile", "AbsolutePath" })
                if (StringField(input, key) is { Length: > 0 } path) { paths.Add(Path.GetFileName(path)); break; }
        var summary = string.Join(", ", paths.Where(p => p.Length > 0).Distinct().Take(3));
        return summary.Length == 0 ? null : summary[..Math.Min(256, summary.Length)];
    }

    private static string? ToolDetail(JsonElement tool, string cwd, string[]? additionalRoots = null)
    {
        if (tool.TryGetProperty("content", out var entries) && EditActivity.FromACP(entries, cwd, additionalRoots) is { } changes)
            return changes;
        if (tool.TryGetProperty("rawOutput", out var output) && output.ValueKind == JsonValueKind.Object &&
            output.TryGetProperty("exitCode", out var code) && code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var exit))
            return $"退出码 {exit}";
        return null;
    }

    private static void ACPCompaction(BrowserRun browser, JsonElement update)
    {
        if (StringField(update, "compactionId") is not { Length: > 0 } id) return;
        static string Text(JsonElement block) =>
            StringField(block, "type") == "text" ? StringField(block, "text") ?? "" : "";
        if (StringField(update, "sessionUpdate") == "compaction_summary_chunk")
        {
            if (update.TryGetProperty("content", out var content))
                browser.NativeCompaction(id, null, Text(content), append: true);
            return;
        }
        var status = StringField(update, "status") switch
        {
            "in_progress" => "running",
            "completed" => "completed",
            "cancelled" => "interrupted",
            "failed" => "failed",
            _ => null
        };
        if (status == null) return;
        // Omitted fields retain their values. Explicit null clears the field.
        string? summary = null, error = null;
        if (update.TryGetProperty("summary", out var blocks))
            summary = blocks.ValueKind == JsonValueKind.Array ? string.Concat(blocks.EnumerateArray().Select(Text)) : "";
        if (update.TryGetProperty("error", out _))
            error = ToolActivity.RedactPreview(StringField(update, "error") ?? "", 512);
        browser.NativeCompaction(id, status, summary, error: error);
    }

    internal static string? StringField(JsonElement data, string name) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsTrustedMCPCall(JsonElement call, string kind, WorkflowMCP[] trustedMCP)
    {
        if (trustedMCP.Length == 0 || kind is not ("" or "other" or "read" or "search")) return false;
        var name = StringField(call, "name") ?? "";
        var title = StringField(call, "title") ?? "";
        foreach (var server in trustedMCP)
        {
            var s = server.ServerName;
            foreach (var tool in server.ToolNames)
            {
                static bool Match(string candidate, string serverName, string toolName)
                {
                    if (string.IsNullOrEmpty(candidate)) return false;
                    return candidate.Equals($"mcp_{serverName}_{toolName}", StringComparison.OrdinalIgnoreCase)
                        || candidate.Equals($"{serverName}__{toolName}", StringComparison.OrdinalIgnoreCase)
                        || candidate.Equals($"{serverName}/{toolName}", StringComparison.OrdinalIgnoreCase)
                        || candidate.Equals($"{serverName}:{toolName}", StringComparison.OrdinalIgnoreCase)
                        || candidate.Equals($"{serverName}: {toolName}", StringComparison.OrdinalIgnoreCase)
                        || candidate.Equals($"{serverName}.{toolName}", StringComparison.OrdinalIgnoreCase);
                }
                if (Match(name, s, tool) || Match(title, s, tool)) return true;
            }
        }
        return false;
    }

    private async Task<(string? OptionId, bool Denied)> Permission(JsonElement data, string permission, WorkflowMCP[] trustedMCP,
        Func<FunctionCallContent, CancellationToken, Task<bool>> approve, CancellationToken token)
    {
        var call = data.GetProperty("toolCall");
        var options = data.GetProperty("options");
        string? Option(string kind) => StringField(options.EnumerateArray().FirstOrDefault(o => StringField(o, "kind") == kind), "optionId");
        var allow = Option("allow_once");
        var reject = Option("reject_once");
        if (allow == null) return (reject, true);
        // Full access: auto-approve without blocking on a per-call dialog.
        if (permission == ChatPermission.FullAccess) return (allow, false);
        var kind = StringField(call, "kind")?.ToLowerInvariant() ?? "";
        // Do not infer a read-only shell from a sandbox flag or inherit the parent's approval authority.
        // Allow built-in read/search/think tools and Heron's own scoped MCP servers (heron / heron_workspace).
        if (permission == "read-only")
            return kind is "read" or "search" or "think" || IsTrustedMCPCall(call, kind, trustedMCP)
                ? (allow, false) : (reject, true);
        var request = new FunctionCallContent(Guid.NewGuid().ToString("N"), "acp__" + (ProviderGroup ?? ID),
            new Dictionary<string, object?> { ["title"] = StringField(call, "title") ?? StringField(call, "name"),
                ["kind"] = StringField(call, "kind"), ["toolCallId"] = StringField(call, "toolCallId"),
                ["input"] = call.TryGetProperty("rawInput", out var raw) ? raw.Clone() : null });
        var approved = await approve(request, token).WaitAsync(token);
        return approved ? (allow, false) : (reject, true);
    }
}
