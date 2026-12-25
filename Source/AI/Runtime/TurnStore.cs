using Heron.AI.Workflow;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.AI;

internal sealed record ChildSession(string ID, string Agent, string Turn, string? Route = null,
    string? Worker = null, string? Thread = null, int Revision = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    AgentExecutionReceipt? Execution = null);
internal sealed record Conversation(string Owner, string Answer, JsonElement? Session, ChildSession[]? Children = null,
    string? Model = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? HandoffThread = null);

// One writer per conversation. Pregel commits the node before the session pointer moves.
// A crash between those two writes is repaired by resubmitting the same turn ID.
internal sealed class TurnStore : IDisposable
{
    public const string EmptyReply = "The model returned neither text nor a tool call.";
    public const string IncompleteReply = "The model stream ended without a completion receipt.";
    public const string ProgressOnly = "The model returned only progress without a tool call or answer.";
    public const string TruncatedReply = "The model reached the output token limit.";
    private sealed record Input(string Fingerprint, string? Parent);
    private sealed record Result(string Name, string Arguments, bool Done, string? Text, bool Terminate);
    private readonly FileStream _lease;
    private readonly string _head;
    private readonly string _turn;
    private readonly HashSet<string> _seen = [];
    private readonly string? _parent;
    public string ID { get; }
    public Conversation Previous { get; }
    public string PreviousModel { get; }
    public string ManualCheckpoint => Path.Combine(_turn, "manual");
    private string? _failure;
    public string? Failure => Volatile.Read(ref _failure);
    public void Fail(string reason) => Interlocked.CompareExchange(ref _failure, reason, null);

    public void MarkInteractive()
    {
        lock (_seen) Write(Path.Combine(_turn, "interactive"), true);
    }

    public void EnsureReplayable()
    {
        if (File.Exists(Path.Combine(_turn, "interactive")))
            throw new InvalidOperationException("An interrupted turn received live input or approval. Check effects and start a new turn.");
    }

    public TurnStore(string state, string provider, string model, string sessionID, string turnID, object input)
    {
        var session = Hash(new { provider, model, sessionID });
        ID = Hash(new { session, turnID });
        var directory = Directory.CreateDirectory(Path.Combine(state, "sessions", session)).FullName;
        _head = Path.Combine(directory, "head");
        _turn = Directory.CreateDirectory(Path.Combine(directory, ID)).FullName;
        _lease = new FileStream(Path.Combine(directory, "lease"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        try
        {
            var current = Read<string>(_head);
            var path = Path.Combine(_turn, "input");
            var start = Read<Input>(path);
            var fingerprint = Hash(input);
            if (start == null) Write(path, start = new(fingerprint, current));
            if (start.Fingerprint != fingerprint)
                throw new InvalidOperationException("Turn ID already bound to a different prompt or tool configuration.");
            _parent = start.Parent;
            if (current != _parent && current != ID && !File.Exists(Path.Combine(_turn, "committed")))
                throw new InvalidOperationException("Cannot resume an unfinished turn after the session has advanced.");
            Previous = _parent == null ? new("manager", "", null) :
                Read<Conversation>(Path.Combine(directory, _parent, "answer")) ?? throw new InvalidDataException("Missing previous turn.");
            // Older checkpoints only recorded the session's original model in its storage key.
            PreviousModel = Previous.Model ?? model;
        }
        catch { Dispose(); throw; }
    }

    public void Dispose() => _lease.Dispose();
    // A child checkpoint is immutable. Only the committed conversation publishes handles.
    public void SaveChild(ChildSession child, JsonElement session)
    {
        Write(Path.Combine(_turn, "session-" + child.ID), session);
        Write(Path.Combine(_turn, "child-" + child.ID), child);
    }

    public ChildSession SavedChild(string id) => Read<ChildSession>(Path.Combine(_turn, "child-" + id))
        ?? throw new InvalidDataException("Missing child checkpoint.");

    public JsonElement LoadChild(ChildSession child) =>
        JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(
            Path.Combine(Path.GetDirectoryName(_head)!, child.Turn, "session-" + child.ID)), Bridge.Json);

    public void Stage(Conversation result)
    {
        var children = Directory.EnumerateFiles(_turn, "child-*")
            .Where(path => !path.EndsWith(".tmp", StringComparison.Ordinal))
            .Select(path => Read<ChildSession>(path)!).OrderByDescending(child => child.Revision)
            .ThenBy(child => child.ID, StringComparer.Ordinal).Concat(Previous.Children ?? [])
            .DistinctBy(child => (child.Worker, child.Worker == null ? child.ID : null))
            .OrderByDescending(child => child.Worker != null).Take(16).ToArray();
        Write(Path.Combine(_turn, "answer"), result with { Children = children });
    }
    public Conversation Commit()
    {
        var result = Read<Conversation>(Path.Combine(_turn, "answer")) ?? throw new InvalidDataException("Missing turn outcome.");
        if (Read<string>(_head) == _parent) Write(_head, ID);
        Write(Path.Combine(_turn, "committed"), ID);
        return result;
    }

    private sealed record Charge(long Tokens, Dictionary<string, long>? Roles, Dictionary<string, long>? Children);
    public (long, Dictionary<string, long>, Dictionary<string, long>) ReadCharges()
    {
        var charge = Read<Charge>(Path.Combine(_turn, "usage"));
        return (charge?.Tokens ?? 0, charge?.Roles ?? [], charge?.Children ?? []);
    }
    public void RecordTokens(long tokens, Dictionary<string, long> roles, Dictionary<string, long> children) =>
        Write(Path.Combine(_turn, "usage"), new Charge(tokens, roles, children));

    private string ModelPath(string scope, int step) => Path.Combine(_turn, $"model-{Hash(scope)}-{step}");
    internal static string Hash(object value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Bridge.Json)))[..32];
    internal static T? Read<T>(string path) where T : class =>
        File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), Bridge.Json)
            ?? throw new InvalidDataException("Invalid turn record.") : null;
    internal static void Write<T>(string path, T value)
    {
        var pending = path + ".tmp";
        using (var file = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, value, Bridge.Json);
            file.Flush(flushToDisk: true);
        }
        File.Move(pending, path, overwrite: true);
    }

    // Host tools can have external effects. Never automatically repeat an interrupted dispatch.
    public AIFunction Bind(string scope, AIFunction tool) => new HostCall(tool, this, scope);
    private sealed class HostCall(AIFunction tool, TurnStore store, string scope) : DelegatingAIFunction(tool)
    {
        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            var context = FunctionInvokingChatClient.CurrentContext!;
            var key = Hash(new { scope, context.CallContent.CallId });
            var path = Path.Combine(store._turn, "host-" + key);
            lock (store._seen)
                if (!store._seen.Add(key)) throw new InvalidOperationException("Duplicate host tool call ID.");
            var signature = Hash(arguments);
            var record = Read<Result>(path);
            if (record != null)
            {
                if (record.Name != Name || record.Arguments != signature || !record.Done)
                {
                    context.Terminate = true;
                    store.Fail("Host tool outcome is uncertain or mismatched. Check the effect before retrying in a new turn.");
                    throw new InvalidOperationException(store.Failure);
                }
                context.Terminate = record.Terminate;
                return record.Text;
            }
            Write(path, record = new(Name, signature, false, null, false));
            var text = (string?)await base.InvokeCoreAsync(arguments, cancellationToken);
            Write(path, record with { Text = text, Done = true, Terminate = context.Terminate });
            return text;
        }
    }

    // Replaying the same model decisions restores MAF's function call IDs. Workflow tools
    // run against Pregel checkpoints again so the pending Spawn table and Handoff are rebuilt.
    internal sealed class JournalClient(IChatClient inner, TurnStore store, string scope, RunBudget budget, AgentDefinition role, string agentId, string? childBudget, MCPHost mcp,
        Bridge? host, bool reportUsage, ITurnChannel? browser, ContextCompactor? compactor, ProviderWeb.TurnLimit webLimit)
        : DelegatingChatClient(budget.Wrap(inner, role, agentId, childBudget))
    {
        private sealed record Completion(string Input, JsonElement[] Updates, JsonElement? Reply, string? Policy = null);

        private static bool MissingPreviousResponse(System.ClientModel.ClientResultException error)
        {
            if (error.Status is not (400 or 404) || error.GetRawResponse() is not { } response) return false;
            try
            {
                using var body = JsonDocument.Parse(response.Content.ToMemory());
                return body.RootElement.TryGetProperty("error", out var detail) &&
                    detail.TryGetProperty("code", out var code) && code.ValueEquals("previous_response_not_found");
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return false; }
        }

        private int _step;
        public BrowserRun? StructuredOutput { get; set; }
        public Action<string>? OnSummary { get; set; }
        public Action<FunctionCallContent>? OnCall { get; set; }
        public Action<ChatMessage[]>? OnStep { get; set; }
        public AgentWorkflowTools? Workflow { get; set; }
        internal WorkspaceImage? Images { get; set; }
        public Func<CancellationToken, Task>? AdmitSteering { get; set; }
        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var history = messages.ToArray();
            OnStep?.Invoke(history);
            await mcp.RefreshAsync(options, history, host, store, scope, cancellationToken);
            if (role.AllowedTools != null && options?.Tools != null)
                options.Tools = options.Tools.Where(t => role.Allows(t.Name)).ToList();
            if (options?.Tools is { } tools && (mcp.Exposure != null || webLimit.Exhausted))
            {
                options = options.Clone();
                if (mcp.Exposure is { } exposure) tools = exposure.Select(tools, mcp.Searchable, role);
                options.Tools = webLimit.Exhausted ? tools.Where(t => !ProviderWeb.IsWebTool(t)).ToList() : tools;
            }
            void CheckCalls(ChatResponseUpdate update, bool replay)
            {
                foreach (var call in update.Contents.OfType<FunctionCallContent>())
                {
                    if (!role.Allows(call.Name))
                        throw new UnauthorizedAccessException($"Tool not granted to {role.Name}.");
                    if (!replay)
                    {
                        browser?.ToolCall(agentId, role.Name, call);
                        OnCall?.Invoke(call);
                    }
                }
            }
            var input = Hash(history.Select(m => new { role = m.Role.Value, m.Text,
                results = m.Contents.OfType<FunctionResultContent>().Select(r => new { r.CallId, r.Result }) }));
            var step = _step++;
            using var output = StructuredOutput == null ? null : new AssistantMessages(StructuredOutput, $"api/{step}/");
            var path = store.ModelPath(scope, step);
            var model = inner.GetService<ModelClient>();
            void Account(UsageDetails usage)
            {
                if (reportUsage) WebTurn.Account(usage);
                browser?.Account(usage);
                if (agentId == "main" && browser is BrowserRun live && usage.InputTokenCount is > 0)
                    live.ReportPressure(usage.InputTokenCount.Value);
            }
            var overflowPath = path + "-overflow";
            var full = compactor?.FullHistory(history, options) ?? history;
            void UseLocalHistory(ChatMessage[] messages)
            {
                history = messages;
                if (options?.ConversationId == null) return;
                options = options.Clone();
                options.ConversationId = null;
            }
            if (compactor != null)
            {
                var reduced = await compactor.PrepareAsync(full, InnerClient, options, path, Account, cancellationToken);
                if (File.Exists(overflowPath + "-summary-0"))
                    reduced = await compactor.PrepareAsync(reduced, InnerClient, options, overflowPath, Account, cancellationToken, overflow: true);
                if (options?.ConversationId == null || !ReferenceEquals(reduced, full)) UseLocalHistory(reduced);
            }
            // Some providers end an error stream without throwing. Do not commit
            // metadata-only frames, but allow tool-only steps (including handoff).
            var hasReply = false;
            static bool IsReply(ChatResponseUpdate frame) => frame.Contents.Any(content =>
                content is FunctionCallContent or ToolApprovalRequestContent ||
                content is TextContent text && !string.IsNullOrWhiteSpace(text.Text));
            void RequireReply()
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!hasReply) throw new InvalidOperationException(EmptyReply);
            }

            var images = Images?.Take();
            if (Read<Completion>(path) is { } cached)
            {
                if (cached.Policy != null && cached.Policy != Hash(role)) throw new InvalidDataException("Agent role changed during recovery.");
                if (input != cached.Input) throw new InvalidDataException("Model history changed during recovery.");
                if (model != null && cached.Reply is { } reply) model.Previous.Add(reply);
                foreach (var update in cached.Updates)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var frame = update.Deserialize<ChatResponseUpdate>(Bridge.Json)!;
                    output?.Observe(frame);
                    CheckCalls(frame, true);
                    hasReply |= IsReply(frame);
                    yield return frame;
                }
                RequireReply();
                output?.Finish(api: true);
                yield break;
            }

            // A provider may count more tokens than MAF estimates. Retry once, only before
            // the first streamed frame, and never replay a partially emitted tool call.
            async IAsyncEnumerable<ChatResponseUpdate> Request()
            {
                var previous = ChatStreamPolicy.Summary.Value;
                ChatStreamPolicy.Summary.Value = OnSummary;
                try
                {
                    var request = images == null ? history : [.. history, images];
                    await foreach (var frame in InnerClient.GetStreamingResponseAsync(request, options, cancellationToken))
                        yield return frame;
                }
                finally { ChatStreamPolicy.Summary.Value = previous; }
            }
            async IAsyncEnumerable<ChatResponseUpdate> Stream()
            {
                await using var stream = Request()
                    .GetAsyncEnumerator(cancellationToken);
                bool hasNext;
                var retry = false;
                try { hasNext = await stream.MoveNextAsync(); }
                catch (System.ClientModel.ClientResultException error) when (options?.ConversationId != null &&
                    full.Length > history.Length && MissingPreviousResponse(error))
                {
                    // The service rejected the cursor before accepting any work. Retry the same
                    // input on this route once. An ambiguous transport failure never qualifies.
                    UseLocalHistory(full);
                    hasNext = false;
                    retry = true;
                }
                catch (System.ClientModel.ClientResultException error) when (compactor != null &&
                    error.Status is 400 or 413 or 422 &&
                    (error.Message.Contains("context_length_exceeded", StringComparison.OrdinalIgnoreCase) ||
                     error.Message.Contains("maximum context length", StringComparison.OrdinalIgnoreCase)) &&
                    !File.Exists(overflowPath + "-summary-0"))
                {
                    var previous = options?.ConversationId == null ? history : full;
                    var reduced = await compactor.PrepareAsync(previous, InnerClient, options, overflowPath, Account, cancellationToken, overflow: true);
                    if (ReferenceEquals(reduced, previous)) throw;
                    UseLocalHistory(reduced);
                    hasNext = false;
                    retry = true;
                }
                if (hasNext)
                {
                    do { yield return stream.Current; } while (await stream.MoveNextAsync());
                }
                if (retry)
                    await foreach (var frame in Request())
                        yield return frame;
            }
            // A text imitation of a tool call carries no authority. Ask for a native
            // call instead. Never retry after releasing a reply or a real tool call.
            async IAsyncEnumerable<ChatResponseUpdate> ValidatedStream()
            {
                const string marker = "<tool_call>";
                for (var attempt = 0; ; attempt++)
                {
                    var pending = new List<ChatResponseUpdate>();
                    var prefix = new System.Text.StringBuilder();
                    var tagged = false;
                    var released = false;
                    var stream = output == null ? Stream() : AssistantMessages.ResolveResponseText(Stream(), previews: true);
                    await foreach (var frame in DeepSeekPadding.Filter(stream))
                    {
                        if (released) { yield return frame; continue; }
                        pending.Add(frame);
                        if (!IsReply(frame) && prefix.Length == 0) continue;
                        var native = frame.Contents.Any(c => c is FunctionCallContent or ToolApprovalRequestContent);
                        if (!native && options?.Tools?.Count > 0)
                        {
                            prefix.Append(frame.Text);
                            if (tagged) continue;
                            var start = prefix.ToString().TrimStart();
                            tagged = start.StartsWith(marker, StringComparison.Ordinal);
                            if (tagged || marker.StartsWith(start, StringComparison.Ordinal)) continue;
                        }
                        released = true;
                        foreach (var item in pending) yield return item;
                        pending.Clear();
                    }
                    if (released) yield break;
                    cancellationToken.ThrowIfCancellationRequested();
                    var text = prefix.ToString().Trim();
                    if (text.Length > 0 && !(text.StartsWith(marker, StringComparison.Ordinal) &&
                        text.EndsWith("</tool_call>", StringComparison.Ordinal)))
                    {
                        foreach (var item in pending) yield return item;
                        yield break;
                    }
                    foreach (var item in pending)
                        foreach (var usage in item.Contents.OfType<UsageContent>()) Account(usage.Details);
                    if (attempt != 0 || model != null)
                        throw new InvalidOperationException(text.Length == 0 ? EmptyReply : "模型将工具调用作为文本返回，未执行该调用。");
                    history = [.. history, new ChatMessage(ChatRole.User, text.Length == 0
                        ? "The last response was empty. Return a concise answer or a native tool call."
                        : "Use the provided native function calling interface, never XML tool tags. If the tool is unavailable, answer with the available evidence.")];
                }
            }
            // If the manager tries to finish while tasks are outstanding, the only operation
            // the host can schedule here is the normal Wait on each of its own live handles.
            // Route those calls through the Harness so approvals, tool history and replay agree.
            async IAsyncEnumerable<ChatResponseUpdate> JoinBeforeFinal()
            {
                var ids = model == null && options?.Tools?.Any(t => t.Name == "Wait") == true
                    ? Workflow?.PendingTaskIds() : null;
                List<ChatResponseUpdate>? held = ids is { Length: > 0 } ? [] : null;
                await foreach (var frame in ValidatedStream())
                {
                    if (held != null)
                    {
                        if (!frame.Contents.Any(c => c is FunctionCallContent or ToolApprovalRequestContent))
                        {
                            held.Add(frame);
                            continue;
                        }
                        foreach (var item in held) yield return item;
                        held = null;
                    }
                    yield return frame;
                }
                if (held == null) yield break;
                if (held.LastOrDefault(f => f.FinishReason != null)?.FinishReason != ChatFinishReason.Stop)
                {
                    foreach (var item in held) yield return item;
                    yield break;
                }
                cancellationToken.ThrowIfCancellationRequested();
                var waits = new ChatResponseUpdate { Role = ChatRole.Assistant, FinishReason = ChatFinishReason.ToolCalls };
                foreach (var usage in held.SelectMany(f => f.Contents).OfType<UsageContent>()) waits.Contents.Add(usage);
                foreach (var taskId in ids!)
                    waits.Contents.Add(new FunctionCallContent("join_" + Hash(new { store.ID, scope, step, taskId })[..24],
                        "Wait", new Dictionary<string, object?> { ["taskId"] = taskId }));
                yield return waits;
            }

            var updates = new List<JsonElement>();
            ChatFinishReason? finish = null;
            await foreach (var update in JoinBeforeFinal())
            {
                if (update.FinishReason != null) finish = update.FinishReason;
                foreach (var usage in update.Contents.OfType<UsageContent>()) Account(usage.Details);
                // The Harness writes its local conversation ID and author into the yielded
                // object. Persist the provider frame before that mutation.
                output?.Observe(update);
                if (output != null && AssistantMessages.PreviewOnly(update)) continue;
                CheckCalls(update, false);
                hasReply |= IsReply(update);
                updates.Add(JsonSerializer.SerializeToElement(update, Bridge.Json));
                yield return update;
            }
            // SDK streams can end at EOF after yielding valid text. Committing
            // that prefix would also acknowledge any steering in this request.
            if (finish == ChatFinishReason.Length) throw new InvalidOperationException(TruncatedReply);
            if (finish == null && model == null) throw new InvalidOperationException(IncompleteReply);
            if (output?.OnlyProgress == true) throw new InvalidOperationException(ProgressOnly);
            RequireReply();
            output?.Finish(api: true);
            Write(path, new Completion(input, updates.ToArray(), model?.Reply, Hash(role)));
            if (agentId == "main" && browser is BrowserRun live) live.ConfirmInputs(history);
            if (AdmitSteering != null) await AdmitSteering(cancellationToken);
        }
    }
}
