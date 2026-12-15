using System.Text.Json;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Http;

internal sealed record ChatDocument(string ID, string Model, string Workspace, bool ReadOnly, string Scope,
    List<WebItem> Seed, List<WebRound> Rounds)
{
    public WebPrompt[] Queue { get; set; } = [];
    public WebPrompt[] NextStep { get; set; } = [];
    public string[] Withdrawn { get; set; } = [];
    public string Title { get; set; } = "新会话";
    // The transcript keeps its turn boundaries. Only the first model request replays the inherited text.
    public int? ForkRounds { get; init; }
    public IEnumerable<WebItem> InitialMessages() => Seed.Concat(Rounds.Take(ForkRounds ?? 0)
        .SelectMany(r => r.Items).Where(i => i.Role is "user" or "assistant" && i.Parent is null or "main"));
    public string? CreatedByTaskID { get; init; }
    public string? ParentSessionId { get; init; }
    public string? ExternalSession { get; set; }
    public string? Effort { get; set; }
    public bool Fast { get; set; }
    // Existing conversations may have delegated work or a persisted handoff owner.
    public bool Orchestrate { get; init; } = true;
    // The original conversation key stays stable when an idle session changes permissions or models.
    public bool? InitialReadOnly { get; init; }
    public string? InitialModel { get; init; }
    public string? InitialModelID { get; init; }
    public bool Archived { get; set; }
    public bool Deleted { get; set; }
    public long Updated { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

internal sealed class WebChat(ChatDocument document, WebSettings settings, bool preview = false)
{
    public ChatDocument Document => document;
    public bool Deleted => document.Deleted;
    public bool Active { get { lock (Sync) return _active != null; } }
    public object Sync { get; } = new();
    public const string FullAccess = "danger-full-access";
    private bool _fullAccess;
    internal WebTerminals Terminals { get; } = new();
    private void RevokeFullAccess()
    {
        _fullAccess = false;
        Terminals.CloseAll();
    }
    public string Permission => _fullAccess ? FullAccess : document.ReadOnly ? "read-only" : "workspace-write";
    private BrowserRun? _active;
    private TaskCompletionSource _change = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string FileName => Path.Combine(settings.WebState, "chats", document.ID + ".json");

    public object Summary()
    {
        lock (Sync) return new { document.ID, document.Title, document.Model, document.Workspace,
            queued = document.Queue.Select(p => new { p.ID, p.Text, files = p.Files?.Select(f => f.Reference()).ToArray() }).ToArray(),
            steering = _active?.Steering,
            document.CreatedByTaskID, document.ParentSessionId, subagentCatalog = DockingSessions.Catalog(document),
            Permission, readOnly = !_fullAccess && document.ReadOnly,
            effort = document.Effort, fast = document.Fast,
            orchestrate = settings.AllowAgentOrchestration && document.Orchestrate,
            document.Updated, document.Archived, active = _active?.ID,
            blank = document.Seed.Count == 0 && document.Rounds.Count == 0 };
    }

    public object Edit(EditChat edit)
    {
        lock (Sync)
        {
            if (Deleted) throw new KeyNotFoundException();
            var title = edit.Title?.Trim();
            if (title is { Length: 0 or > 160 } || title?.Any(char.IsControl) == true)
                throw new ArgumentException("请输入 1 到 160 个字符的会话名称。");
            if (edit.Archived == true && _active != null) throw new InvalidOperationException("请先停止当前回合。");
            var previous = document;
            document = previous with { Title = title ?? previous.Title, Archived = edit.Archived ?? previous.Archived };
            try { Save(); }
            catch { document = previous; throw; }
            if (document.Archived) RevokeFullAccess();
            if (document.Archived && !previous.Archived && settings.Desktop != null)
                Bridge.Send(new { @event = "session-archived", sessionID = document.ID });
            Changed();
            return Summary();
        }
    }

    public void DeleteArchived()
    {
        lock (Sync)
        {
            if (Deleted) return;
            if (!document.Archived || _active != null) throw new InvalidOperationException("请先归档会话。");
            // Retain the ID so an original DSH transcript stays hidden after restart.
            var removed = document with { Deleted = true, Title = "", Seed = [], Rounds = [], ExternalSession = null, Queue = [], NextStep = [], Withdrawn = [] };
            if (!preview || document.Rounds.Count > 0) TurnStore.Write(FileName, removed);
            document = removed;
            Changed();
        }
    }

    public void Configure(string model, bool readOnly, string scope, bool fullAccess, string? effort = null, bool? fast = null, bool clearEffort = false, string? initialModel = null, string? initialModelId = null, bool? orchestrate = null)
    {
        if (Deleted) throw new KeyNotFoundException();
        var previous = document;
        document = previous with { Model = model, ReadOnly = readOnly, Scope = scope,
            Effort = clearEffort ? null : effort ?? previous.Effort,
            Fast = fast ?? previous.Fast,
            Orchestrate = orchestrate ?? previous.Orchestrate,
            InitialReadOnly = previous.Rounds.Count == 0 ? null : previous.InitialReadOnly ?? previous.ReadOnly,
            InitialModel = previous.Rounds.Count == 0 ? null : previous.InitialModel ?? initialModel,
            InitialModelID = previous.Rounds.Count == 0 ? null : previous.InitialModelID ?? initialModelId };
        try { Save(); }
        catch { document = previous; throw; }
        if (fullAccess) _fullAccess = true;
        else RevokeFullAccess();
        Changed();
    }

    public void Save()
    {
        document.Updated = Math.Max(document.Updated + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (!preview || document.Rounds.Count > 0) TurnStore.Write(FileName, document);
    }

    // A killed host may have committed the graph but not yet published the final Web snapshot.
    // Never redispatch an interrupted tool or restore a pending approval on startup.
    public void Recover(string? model)
    {
        if (document.Rounds.LastOrDefault() is not { Status: "running" } round) return;
        RetainUnclaimed();
        var session = TurnStore.Hash(new { provider = document.Scope, model = document.InitialModel ?? model, sessionID = document.ID });
        var id = TurnStore.Hash(new { session, turnID = round.ID });
        var directory = Path.Combine(settings.State, "sessions", session, id);
        if ((File.Exists(Path.Combine(directory, "committed")) ||
            TurnStore.Read<string>(Path.Combine(settings.State, "sessions", session, "head")) == id) &&
            TurnStore.Read<Conversation>(Path.Combine(directory, "answer")) is { } answer)
        {
            round.Items.RemoveAll(i => i.Role == "assistant");
            round.Items.Add(new("assistant", answer.Answer));
            round.Status = "completed";
            round.Owner = answer.Owner;
        }
        else round.Status = "interrupted";
        for (int i = 0; i < round.Items.Count; i++)
            if (round.Items[i].Status is "waiting" or "running")
                round.Items[i] = round.Items[i] with { Status = "interrupted" };
        Save();
    }

    private readonly Queue<object> _opens = new();
    public string OpenInSidebar(string path)
    {
        lock (Sync)
        {
            if (Deleted || document.Archived || !DockingSessions.CanOpen(settings))
                throw new InvalidOperationException("侧边栏打开工具已关闭。");
            var target = WorkspaceFiles.Resolve(document.Workspace, path);
            var kind = Directory.Exists(target) ? "folder" : "file";
            if (_opens.Count >= 32) throw new InvalidOperationException("打开请求过多。");
            _opens.Enqueue(new { sessionId = document.ID, kind, target });
            Changed();
            return "Requested " + kind + " in the current workspace.";
        }
    }

    public void Changed()
    {
        var signal = _change;
        _change = new(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.TrySetResult();
    }
    // Only unclaimed foreground input survives cancellation. A child's instructions
    // never migrate to its parent or to a different child.
    private void RetainUnclaimed()
    {
        if (document.NextStep.Length == 0) return;
        document.Queue = [..document.NextStep, ..document.Queue];
        document.NextStep = [];
    }

    public void Finish(Action resume)
    {
        RetainUnclaimed();
        var advance = document.Rounds[^1].Status == "completed" && !_active!.Lifetime.IsCancellationRequested;
        _active = null;
        try
        {
            Save();
            if (!advance || document.Queue.Length == 0) return;
            try { resume(); }
            catch (Exception) when (_active == null)
            {
                // The workspace or provider may have been revoked. Keep the queue editable.
                document.Rounds[^1].Items.Add(new("error", "无法启动下一轮，已保留排队消息。请检查工作区、模型和权限后继续。"));
                Save();
            }
        }
        finally { WebHost.Activity(false); Changed(); }
    }

    public bool Received(string id) => document.Withdrawn.Contains(id) ||
        document.Rounds.Any(r => r.ID == id || r.Items.Any(m => m.Role == "user" && m.ID == id));

    private void SaveQueue(WebPrompt[] next, string? removed = null)
    {
        if (next.Length > 64 || next.Sum(p => (long)p.Text.Length) > 500_000 ||
            next.Sum(p => p.Files?.Length ?? 0) > 8 ||
            next.Sum(p => p.Files?.Sum(f => (long)f.Base64.Length) ?? 0) > 12 * 1024 * 1024)
            throw new InvalidOperationException("排队消息超过本轮上限，请先移除一些内容。");
        var before = document.Queue;
        var previous = document.Withdrawn;
        document.Queue = next;
        if (removed != null) document.Withdrawn = [..previous, removed];
        try { Save(); }
        catch { document.Queue = before; document.Withdrawn = previous; throw; }
        Changed();
    }

    public async Task<string?> UpdateQueueAsync(string id, QueueEdit edit, HttpRequest request)
    {
        BrowserRun? run;
        WebPrompt item;
        lock (Sync)
        {
            HostFeatures.Local(settings, request);
            var index = Array.FindIndex(document.Queue, p => p.ID == id);
            if (index < 0 || _active?.Promoting == id) return "session/queue-item-not-found";
            if (Deleted || document.Archived) throw new InvalidOperationException("请先恢复已归档的会话。");
            item = document.Queue[index];
            switch (edit.Kind)
            {
                case "remove":
                    SaveQueue(document.Queue.Where(p => p.ID != id).ToArray(), id);
                    return null;
                case "edit":
                    if (string.IsNullOrWhiteSpace(edit.Text) || item.Files is { Length: > 0 })
                        throw new ArgumentException("仅支持编辑非空纯文本。");
                    var next = document.Queue.ToArray();
                    next[index] = item with { Text = edit.Text };
                    SaveQueue(next);
                    return null;
                case "steer":
                    run = _active;
                    if (run == null) return "session/steer-unavailable";
                    break;
                default: throw new ArgumentException("无效的队列操作。");
            }
        }
        return await run.SteerAsync("main", item, promote: true) ? null : "session/steer-unavailable";
    }

    public BrowserRun Current(string id, HttpRequest request)
    {
        lock (Sync)
        {
            if (_fullAccess || _active?.External == true) HostFeatures.Local(settings, request);
            return _active != null && _active.ID == id ? _active :
                throw new InvalidOperationException("该回合已结束。");
        }
    }
    public Task Stop()
    {
        lock (Sync)
        {
            RevokeFullAccess();
            _active?.Lifetime.Cancel();
            return _active?.Completion ?? Task.CompletedTask;
        }
    }

    // Only a completed local turn may wake a batch without a new HTTP request.
    public void Start(WebPrompt? incoming, WebModels models, HttpRequest? request, Workspaces workspaces, string? fallbackTurn)
    {
        if (incoming is { } input)
        {
            if (!Guid.TryParseExact(input.ID, "D", out _) || input.Text == null || input.Text.Length > 500_000 ||
                string.IsNullOrWhiteSpace(input.Text) && !(input.Files?.Length > 0))
                throw new ArgumentException("请输入消息或选择附件。");
            BrowserRun.Files(input.Files);
        }
        var original = document;
        var item = models.Get(original.Model);
        if (item.Agent != null && request?.Headers.ContainsKey("x-heron-workspace") == true) throw new UnauthorizedAccessException();
        if (item.Agent != null && incoming?.Files?.Length > 0) throw new ArgumentException("外部 Agent 仅支持文本。");
        var provider = item.Provider;
        var window = provider.Window ?? 131072;
        var output = Math.Min(provider.Output ?? 8192, window / 2);
        if (!settings.IsWorkspace(document.Workspace)) throw new InvalidOperationException("工作区不可用。");
        var servers = settings.Servers(document.Workspace);
        if (settings.Scope(item, original.Workspace, original.InitialReadOnly ?? original.ReadOnly, servers, original.InitialModelID) != document.Scope)
            throw new InvalidOperationException("模型网关或工具配置已变更，请新建会话。");
        lock (Sync)
        {
            if (Deleted) throw new KeyNotFoundException();
            if (!ReferenceEquals(original, document)) throw new InvalidOperationException("会话设置已更新，请重新发送。");
            if (incoming != null && (Received(incoming.ID) || document.Queue.Any(p => p.ID == incoming.ID) ||
                _active?.Steering.Any(m => m.ID == incoming.ID) == true)) return;
            if (document.Archived) throw new InvalidOperationException("当前会话已归档。");
            if (fallbackTurn != null)
            {
                if (document.Rounds.LastOrDefault() is not { Status: "running" or "completed" } last ||
                    last.ID != fallbackTurn || incoming?.Permission != Permission)
                    throw new InvalidOperationException("会话已切换回合或权限，请核对后重新发送。");
                if (!last.SupportsSteering)
                    throw new InvalidOperationException("当前外部 Agent 未声明插话能力，请使用排队发送。");
            }
            // Deferred execution may never retain a request, bearer token or remote model grant.
            if (document.Queue.Length != 0 || _active != null || _fullAccess)
            {
                if (request != null) HostFeatures.Local(settings, request);
                else if (settings.GatewayOnly) throw new UnauthorizedAccessException();
            }
            if (_fullAccess && (item.Agent is { Protocol: not ("codex" or "acp") } || item.Gateway)) throw new UnauthorizedAccessException();
            if (incoming != null && incoming.Schedule == null && (_fullAccess || incoming.Permission != null) && incoming.Permission != Permission)
                throw new InvalidOperationException("会话权限已更新，请核对后重新发送。");
            if (_active != null)
            {
                if (incoming?.Mode != "queue" || _active.Lifetime.IsCancellationRequested)
                    throw new InvalidOperationException("当前会话正在运行或正在停止。");
                SaveQueue([..document.Queue, incoming with { Permission = Permission }]);
                return;
            }
            var previous = document.Queue;
            if (previous.Any(p => p.Permission != Permission && Permission != "read-only"))
                throw new InvalidOperationException("队列中的消息使用不同权限，请恢复原权限或移除后再发送。");
            WebPrompt[] batch = incoming == null ? previous : [..previous, incoming];
            var prompt = batch.Length == 1 ? batch[0] : batch[0] with
            {
                Text = string.Join("\n", batch.Select(p => p.Text)),
                Files = batch.SelectMany(p => p.Files ?? []).ToArray()
            };
            if (prompt.Text.Length > 500_000) throw new ArgumentException("本轮消息过长。");
            if (batch.Length > 1) BrowserRun.Files(prompt.Files);
            var fullAccess = prompt.Schedule == null && _fullAccess;
            var readOnly = prompt.Schedule != null ? document.ReadOnly || prompt.Permission != "workspace-write" : document.ReadOnly && !fullAccess;
            var setup = new Headless(provider, settings.State, document.ID, prompt.ID, true, !fullAccess,
                readOnly, document.Workspace, settings.SkillsDir, servers, window, output)
                { Scheduled = prompt.Schedule != null, UnattendedChildren = prompt.Schedule != null, PluginRoles = settings.Plugins.RoleFiles, ExtraSkills = settings.SkillRoots, FullAccess = fullAccess, ReasoningEffort = document.Effort, ExplicitOffEffort = item.ExplicitOffEffort };
            var connection = request == null ? item.Local() : models.Connect(item, request, document.ID, prompt.ID);
            var rows = batch.Select(p => p.Item()).ToList();
            if (document.Rounds.Count == 0 && document.Title == "新会话")
                document.Title = string.Concat(rows[0].Text.EnumerateRunes().Take(42));
            var round = new WebRound(prompt.ID, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), rows)
                { Schedule = prompt.Schedule, SupportsSteering = item.Agent == null && prompt.Schedule == null };
            document.Rounds.Add(round);
            document.Queue = [];
            try { Save(); }
            catch { document.Queue = previous; document.Rounds.Remove(round); connection.Dispose(); throw; }
            var local = !item.Gateway && request?.Headers.ContainsKey("x-heron-workspace") != true &&
                request?.Headers.ContainsKey("x-dsh-model-remote") != true &&
                request?.Headers.ContainsKey("x-dsh-model-grant") != true;
            var run = _active = new(this, round, prompt, connection, prompt.Schedule == null && local && DockingSessions.CanOpen(settings),
                batch, status => workspaces.Finish(this, models, round, status))
            {
                Desktop = local && request != null && item.Agent == null && settings.Desktop is { } desktop
                    ? new DesktopAutomation(desktop, workspaces, this, prompt.Schedule) : null
            };
            WebHost.Activity(true);
            var orchestrate = settings.AllowAgentOrchestration && document.Orchestrate;
            run.Completion = Task.Run(() => run.ExecuteAsync(setup, orchestrate));
            Changed();
        }
    }

    // A new subscriber gets the full history, then only the current turn. Slow readers
    // coalesce updates instead of growing a per-client queue. Reconnect never starts a new run.
    public async Task StreamAsync(HttpContext context)
    {
        var token = context.RequestAborted;
        context.Response.ContentType = "text/event-stream";
        await PublishAsync(async data =>
        {
            await context.Response.WriteAsync("data: " + data + "\n\n", token);
            await context.Response.Body.FlushAsync(token);
        }, token);
    }

    public async Task FollowAsync(WebSocket socket, CancellationToken aborted)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        var token = lifetime.Token;
        // A reader is needed to observe a tab closing even while its chat is idle.
        var closed = socket.ReceiveAsync(new ArraySegment<byte>(new byte[1]), token);
        var sending = PublishAsync(data => socket.SendAsync(new ArraySegment<byte>(System.Text.Encoding.UTF8.GetBytes(data)),
            WebSocketMessageType.Text, true, token), token);
        await Task.WhenAny(closed, sending);
        lifetime.Cancel();
        try { await Task.WhenAll(closed, sending); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (WebSocketException) when (socket.State != WebSocketState.Open) { }
        if (socket.State == WebSocketState.CloseReceived)
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, aborted);
    }

    private async Task PublishAsync(Func<string, Task> send, CancellationToken token)
    {
        var first = true;
        var count = 0;
        while (!token.IsCancellationRequested)
        {
            Task next;
            string data;
            lock (Sync)
            {
                if (Deleted) return;
                next = _change.Task;
                // Include the previous tail when a turn closed and another started within one flush.
                var from = Math.Max(0, count - 1);
                data = JsonSerializer.Serialize(new
                {
                    chat = Summary(), from, rounds = document.Rounds.Skip(from), opens = _opens.ToArray(),
                    seed = first ? document.Seed : null, pending = _active?.Pending, targets = _active?.Targets
                }, Bridge.Json);
                _opens.Clear();
                first = false;
                count = document.Rounds.Count;
            }
            await send(data);
            await next.WaitAsync(token);
            await Task.Delay(35, token);
        }
    }
}
