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
    private readonly TurnStore _store;
    private readonly object _accounting = new();
    private readonly int _limit;
    private readonly Dictionary<string, long> _roles;
    private readonly Dictionary<string, long> _children;
    private readonly Dictionary<string, long> _roleHolds = [];
    private readonly int _reserve;
    private readonly int _childLimit;
    private long _held;
    private long _used;
    private string? _failure;

    private RunBudget(CancellationTokenSource lifetime, TurnStore store, int concurrency, int tokens, int reserve, int childLimit)
    {
        _lifetime = lifetime;
        _store = store;
        (_used, _roles, _children) = store.ReadCharges();
        _reserve = Math.Min(tokens, reserve);
        _childLimit = childLimit;
        _slots = new(concurrency, concurrency);
        _limit = tokens;
    }

    public static RunBudget FromEnvironment(CancellationTokenSource lifetime, TurnStore store)
    {
        static int Read(string name, int fallback)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(value)) return fallback;
            return int.TryParse(value, out var count) && count > 0 ? count :
                throw new ArgumentException($"{name} must be a positive integer.");
        }
        var limit = Read("HERON_MAF_MAX_TOKENS", 262144);
        return new(lifetime, store, Read("HERON_MAF_MAX_CONCURRENCY", 4), limit,
            Read("HERON_MAF_ROOT_RESERVE_TOKENS", Math.Clamp(limit / 10, 1, 16384)),
            Read("HERON_MAF_CHILD_MAX_TOKENS", Math.Clamp(limit / 4, 1, 65536)));
    }

    public string? Failure => Volatile.Read(ref _failure);
    public Action<string, string, long, long, bool>? Charged { get; set; }
    public IChatClient Wrap(IChatClient client, AgentRoleDefinition role, string scope, string? child) => new MeteredClient(client, this, role, scope, child);
    public void Dispose() => _slots.Dispose();

    private void Exhausted()
    {
        var message = $"MAF turn token budget exhausted (limit {_limit}).";
        if (Interlocked.CompareExchange(ref _failure, message, null) == null) _ = _lifetime.CancelAsync();
        throw new InvalidOperationException(message);
    }

    // Reserve the estimated prompt and requested output atomically across parallel workers.
    // A reservation is held only during a model call, never while awaiting a tool or child.
    private long Admit(AgentRoleDefinition role, string? child, long prompt, ChatOptions controls)
    {
        lock (_accounting)
        {
            if (_used >= _limit) Exhausted();
            var available = _limit - _used - _held;
            if (child != null)
            {
                if (available - _reserve <= prompt)
                    throw new AgentTaskException("child_budget", "Remaining tokens reserved for the parent.");
                available = Math.Min(available - _reserve, _childLimit - _children.GetValueOrDefault(child));
                if (available <= 0) throw new AgentTaskException("child_budget", "Child token budget exhausted.");
            }
            if (role.TokenQuota is int quota)
                available = Math.Min(available, quota - _roles.GetValueOrDefault(role.Name) - _roleHolds.GetValueOrDefault(role.Name));
            if (available <= 0) throw new AgentTaskException("role_budget", "Role token quota exhausted.");
            var ceiling = child == null ? available : Math.Max(1, available - prompt);
            if (controls.MaxOutputTokens > ceiling || controls.MaxOutputTokens == null &&
                (child != null || role.TokenQuota != null || ceiling < 4096))
                controls.MaxOutputTokens = (int)ceiling;
            var held = Math.Min(available, prompt + (controls.MaxOutputTokens ?? 4096));
            _held += held;
            _roleHolds[role.Name] = _roleHolds.GetValueOrDefault(role.Name) + held;
            return held;
        }
    }

    private void Settle(AgentRoleDefinition role, string scope, string? child, long held, long cost, bool estimated)
    {
        lock (_accounting)
        {
            _held -= held;
            _roleHolds[role.Name] -= held;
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

    private sealed class MeteredClient(IChatClient inner, RunBudget budget, AgentRoleDefinition role, string scope,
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
                var held = budget.Admit(role, child, prompt, controls);
                long reported = 0, outputBytes = 0;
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
                                reported += Math.Max(detail.TotalTokenCount ?? 0,
                                    (detail.InputTokenCount ?? 0) + (detail.OutputTokenCount ?? 0));
                            }
                            else outputBytes += Size(content);
                        }
                        yield return update;
                    }
                }
                finally
                {
                    var cost = reported > 0 ? reported : outputBytes == 0 ? 0 : (inputBytes + outputBytes + 2) / 3;
                    budget.Settle(role, scope, child, held, cost, reported == 0);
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
