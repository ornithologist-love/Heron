using Heron.AI.Workflow;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

// One budget for a complete user turn, including spawned agents and resumed model replies.
internal sealed class RunBudget : IDisposable
{
    private readonly CancellationTokenSource _lifetime;
    private readonly SemaphoreSlim _slots;
    private readonly SemaphoreSlim _externalSlots;
    private readonly TurnStore _store;
    private readonly object _accounting = new();
    private readonly int? _limit;
    private TaskCompletionSource? _settled;
    private readonly Dictionary<string, long> _roles;
    private readonly Dictionary<string, long> _children;
    private readonly Dictionary<string, long> _roleHolds = [];
    private readonly int _reserve;
    private readonly int? _childLimit;
    private long _held;
    private long _used;
    private string? _failure;

    private RunBudget(CancellationTokenSource lifetime, TurnStore store, int concurrency, int? tokens, int reserve, int? childLimit)
    {
        _lifetime = lifetime;
        _store = store;
        (_used, _roles, _children) = store.ReadCharges();
        _reserve = tokens is int limit ? Math.Min(limit, reserve) : 0;
        _childLimit = childLimit;
        _slots = new(concurrency, concurrency);
        _externalSlots = new(concurrency, concurrency);
        _limit = tokens;
    }

    public static RunBudget FromEnvironment(CancellationTokenSource lifetime, TurnStore store, int orchestrationWindow = 0, int parallelism = 4)
    {
        static int Read(string name, int fallback)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(value)) return fallback;
            return int.TryParse(value, out var count) && count > 0 ? count :
                throw new ArgumentException($"{name} must be a positive integer.");
        }
        // A model window bounds one request. A cumulative cap requires explicit policy.
        int? limit = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HERON_MAF_MAX_TOKENS"))
            ? null : Read("HERON_MAF_MAX_TOKENS", 0);
        int? childLimit = limit == null && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HERON_MAF_CHILD_MAX_TOKENS"))
            ? null : Read("HERON_MAF_CHILD_MAX_TOKENS", Math.Clamp((limit ?? 0) / 4, 1, orchestrationWindow > 0 ? 250000 : 65536));
        return new(lifetime, store, Read("HERON_MAF_MAX_CONCURRENCY", parallelism), limit,
            Read("HERON_MAF_ROOT_RESERVE_TOKENS", Math.Clamp((limit ?? 0) / 10, 1, 16384)), childLimit);
    }

    public string? Failure => Volatile.Read(ref _failure);
    public Action<string, string, long, long, bool>? Charged { get; set; }
    public IChatClient Wrap(IChatClient client, AgentDefinition role, string scope, string? child) => new MeteredClient(client, this, role, scope, child);
    public void Dispose()
    {
        _slots.Dispose();
        _externalSlots.Dispose();
    }

    // External CLIs manage their own process lifetime; do not hold MAF inference slots
    // across external tool/approval waits, or parallel external spawns will starve the root manager.
    public async Task<string> ExternalAsync(AgentDefinition role, string scope, string child, string task,
        Func<CancellationToken, Task<string>> execute, CancellationToken token, Func<long?>? reported = null)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        await _externalSlots.WaitAsync(linked.Token);
        try
        {
            long cost = (Encoding.UTF8.GetByteCount(task) + 2L) / 3;
            var held = await AdmitAsync(role, child, cost, new() { MaxOutputTokens = 4096 }, linked.Token);
            var failed = false;
            try
            {
                var answer = await execute(linked.Token);
                cost += (Encoding.UTF8.GetByteCount(answer) + 2L) / 3;
                return answer;
            }
            catch { failed = true; throw; }
            finally
            {
                var measured = reported?.Invoke();
                if (failed) SettleQuiet(role, scope, child, held, measured ?? cost, measured == null);
                else Settle(role, scope, child, held, measured ?? cost, measured == null);
            }
        }
        finally { _externalSlots.Release(); }
    }

    private void Exhausted()
    {
        var message = $"MAF turn token budget exhausted (limit {_limit}).";
        if (Interlocked.CompareExchange(ref _failure, message, null) == null) _ = _lifetime.CancelAsync();
        throw new InvalidOperationException(message);
    }

    // Reserve the estimated prompt and requested output atomically across parallel workers.
    // A reservation is held only during a model call, never while awaiting a tool or child.
    // A sibling's in-flight reservation is not spent tokens. Wait for settlement before
    // refusing a request that cannot fit beside it. No permit is held across tool calls.
    private async ValueTask<long> AdmitAsync(AgentDefinition role, string? child, long prompt, ChatOptions controls, CancellationToken token)
    {
        while (true)
        {
            Task wait;
            lock (_accounting)
            {
                var roleHeld = _roleHolds.GetValueOrDefault(role.Name);
                var waitForRole = role.TokenQuota is int quota && roleHeld > 0 &&
                    quota - _roles.GetValueOrDefault(role.Name) - roleHeld <= prompt;
                var waitForTurn = _held > 0 && _limit - _used - _held <= prompt + (child == null ? 0 : _reserve);
                if (!waitForRole && !waitForTurn)
                    return AdmitLocked(role, child, prompt, controls);
                wait = (_settled ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            await wait.WaitAsync(token);
        }
    }

    private long AdmitLocked(AgentDefinition role, string? child, long prompt, ChatOptions controls)
    {
        if (_used >= _limit) Exhausted();
        var available = (_limit - _used - _held) ?? long.MaxValue;
        if (child != null && _childLimit is int childLimit)
        {
            if (available - _reserve <= prompt)
                throw new AgentTaskException("child_budget", "Remaining tokens reserved for the parent.");
            available = Math.Min(available - _reserve, childLimit - _children.GetValueOrDefault(child));
            if (available <= 0) throw new AgentTaskException("child_budget", "Child token budget exhausted.");
        }
        if (role.TokenQuota is int quota)
            available = Math.Min(available, quota - _roles.GetValueOrDefault(role.Name) - _roleHolds.GetValueOrDefault(role.Name));
        if (available <= 0) throw new AgentTaskException("role_budget", "Role token quota exhausted.");
        if (available == long.MaxValue) return 0;
        var ceiling = child == null ? available : Math.Max(1, available - prompt);
        if (controls.MaxOutputTokens > ceiling || controls.MaxOutputTokens == null &&
            (child != null || role.TokenQuota != null || ceiling < 4096))
            controls.MaxOutputTokens = (int)ceiling;
        var held = Math.Min(available, prompt + (controls.MaxOutputTokens ?? 4096));
        _held += held;
        _roleHolds[role.Name] = _roleHolds.GetValueOrDefault(role.Name) + held;
        return held;
    }

    private void SettleQuiet(AgentDefinition role, string scope, string? child, long held, long cost, bool estimated)
    {
        try { Settle(role, scope, child, held, cost, estimated); }
        catch (Exception error) when (error is AgentTaskException or InvalidOperationException) { }
    }

    private void Settle(AgentDefinition role, string scope, string? child, long held, long cost, bool estimated)
    {
        lock (_accounting)
        {
            _held -= held;
            _settled?.TrySetResult();
            _settled = null;
            if (held != 0) _roleHolds[role.Name] -= held;
            if (cost == 0) return;
            _used += cost;
            var roleUsed = _roles[role.Name] = _roles.GetValueOrDefault(role.Name) + cost;
            if (child != null) _children[child] = _children.GetValueOrDefault(child) + cost;
            _store.RecordTokens(_used, _roles, _children);
            Charged?.Invoke(scope, role.Name, cost, _used, estimated);
            if (_used > _limit) Exhausted();
            if (child != null && _children[child] > _childLimit)
                throw new AgentTaskException("child_budget", "Child token budget exhausted.");
            if (roleUsed > role.TokenQuota) throw new AgentTaskException("role_budget", "Role token quota exhausted.");
        }
    }

    private sealed class MeteredClient(IChatClient inner, RunBudget budget, AgentDefinition role, string scope,
        string? child) : DelegatingChatClient(inner)
    {
        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // Never hold a permit across tool invocation. The tool may itself await another model.
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget._lifetime.Token);
            await budget._slots.WaitAsync(linked.Token);
            try
            {
                var request = messages.ToArray();
                var controls = options?.Clone() ?? new ChatOptions();
                var inputBytes = request.SelectMany(m => m.Contents).Sum(Size);
                // The hosted adapter sends opaque history indices and meters its own prompt.
                var prompt = InnerClient.GetService<ModelClient>() != null ? 0 : (inputBytes + 2) / 3;
                var held = await budget.AdmitAsync(role, child, prompt, controls, linked.Token);
                long reported = 0, cached = 0, outputBytes = 0;
                var finished = false;
                try
                {
                    await using var stream = InnerClient.GetStreamingResponseAsync(request, controls, linked.Token)
                        .GetAsyncEnumerator(linked.Token);
                    while (true)
                    {
                        try { if (!await stream.MoveNextAsync()) break; }
                        catch (Exception error) when (child != null && error is IOException or JsonException)
                        {
                            // An interrupted provider stream is local. Journal I/O remains fatal.
                            throw new AgentTaskException("model_stream", "Child model response could not be read.");
                        }
                        linked.Token.ThrowIfCancellationRequested();
                        var update = stream.Current;
                        foreach (var content in update.Contents)
                        {
                            if (content is UsageContent usage)
                            {
                                var detail = usage.Details;
                                // Explicit limits and raw usage events retain gross accounting.
                                if (budget._limit == null && (child == null || budget._childLimit == null) && role.TokenQuota == null)
                                    cached += Math.Clamp(detail.CachedInputTokenCount ?? 0, 0, Math.Max(0, detail.InputTokenCount ?? 0));
                                reported += Math.Max(detail.TotalTokenCount ?? 0,
                                    (detail.InputTokenCount ?? 0) + (detail.OutputTokenCount ?? 0));
                            }
                            else outputBytes += Size(content);
                        }
                        yield return update;
                    }
                    finished = true;
                }
                finally
                {
                    var cost = reported > 0 ? reported - cached : outputBytes == 0 ? 0 : (inputBytes + outputBytes + 2) / 3;
                    if (finished) budget.Settle(role, scope, child, held, cost, reported == 0);
                    else budget.SettleQuiet(role, scope, child, held, cost, reported == 0);
                }
            }
            finally { budget._slots.Release(); }
        }

        private static long Size(AIContent content) => content switch
        {
            TextContent text => Encoding.UTF8.GetByteCount(text.Text),
            TextReasoningContent reasoning => Encoding.UTF8.GetByteCount(reasoning.Text),
            FunctionCallContent call => call.Name.Length + JsonSerializer.SerializeToUtf8Bytes(call.Arguments).Length,
            FunctionResultContent result => JsonSerializer.SerializeToUtf8Bytes(result.Result).Length,
            _ => 0
        };
    }
}
