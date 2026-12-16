using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

// One connection per enabled server for the lifetime of a foreground turn.
// Only the model-facing names and approvals belong to Heron. RPC and schema binding stay in the SDK.
internal sealed class MCPHost : AIContextProvider, IAsyncDisposable
{
    private sealed class Connection(MCPServer server)
    {
        public readonly MCPServer Server = server;
        public McpClient? Client;
        public string? Issue;
        public IAsyncDisposable? Subscription;
        public int Generation;
        private readonly SemaphoreSlim _refresh = new(1, 1);
        public volatile int Published = -1;
        public volatile AITool[] Tools = [];

        public async Task ConnectAsync(CancellationToken token)
        {
            try
            {
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
                startup.CancelAfter(TimeSpan.FromSeconds(30));
                Client = await McpClient.CreateAsync(Server.TransportFor(false), cancellationToken: startup.Token);
                Subscription = Client.RegisterNotificationHandler(NotificationMethods.ToolListChangedNotification, (_, _) =>
                {
                    Interlocked.Increment(ref Generation);
                    return ValueTask.CompletedTask;
                });
                await RefreshAsync(startup.Token);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                await CloseAsync();
                Issue = MCPServer.ConnectionIssue(error);
                var hint = Server.AuthType == "oauth" || Server.OAuth != null ? $" Try --mcp-login {Server.ServerName}." : "";
                var message = $"MCP {Server.ServerName} unavailable ({error.GetType().Name}).{hint}";
                if (Issue != null) message = $"MCP {Server.ServerName}：{Issue}";
                if (Server.FailOnStartupError) throw new InvalidOperationException(message, error);
                Console.Error.WriteLine(message);
            }
        }

        public async Task RefreshAsync(CancellationToken token)
        {
            await _refresh.WaitAsync(token);
            try { await ListAsync(token); }
            finally { _refresh.Release(); }
        }

        private async Task ListAsync(CancellationToken token)
        {
            var revision = Volatile.Read(ref Generation);
            if (Client == null || Published == revision) return;
            var listed = await Client.ListToolsAsync(cancellationToken: token);
            var prefix = Server.ServerName == "" ? "mcp_" : $"mcp__{Server.ServerName}__";
            if (listed.Select(tool => tool.Name).Distinct(StringComparer.Ordinal).Count() != listed.Count)
                throw new InvalidOperationException("Duplicate tool name.");
            Tools = listed.Select(tool => (AITool)new ApprovalRequiredAIFunction(
                new ScopedTool(tool.WithName(prefix + tool.Name), this, revision))).ToArray();
            Published = revision;
        }

        public async ValueTask CloseAsync()
        {
            if (Subscription != null) await Subscription.DisposeAsync();
            if (Client != null) await Client.DisposeAsync();
            Subscription = null;
            Client = null;
            Tools = [];
        }
    }

    private sealed class ScopedTool(AIFunction tool, Connection connection, int revision) : DelegatingAIFunction(tool)
    {
        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            if (revision != Volatile.Read(ref connection.Generation))
                throw new InvalidOperationException("MCP tool list changed. Request approval again.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(connection.Server.ToolCallTimeoutMs);
            return await base.InvokeCoreAsync(arguments, timeout.Token);
        }
    }

    private Connection[] _connections = [];
    private bool _borrowed;
    private AITool[] _published = [];

    // The root owns transports until all Pregel workers drain. Each Harness has its own
    // dispatcher, search results and snapshot, even when siblings refresh the same catalog.
    public MCPHost ForAgent() => new() { _connections = _connections, _borrowed = true };
    public string? Issue(string name) => _connections.FirstOrDefault(c => c.Server.ServerName == name)?.Issue;
    public string[] Available => _connections.Where(c => c.Client != null && c.Tools.Length != 0)
        .Select(c => c.Server.ServerName).ToArray();
    public IEnumerable<AITool> Catalog => _connections.SelectMany(c => c.Tools);
    private FunctionInvokingChatClient? _dispatcher;
    private AITool[] _otherTools = [];

    private AIFunction[] _discovered = [];
    private readonly HashSet<string> _searches = [];

    private HashSet<string>? _visible;
    public AIFunction[] DesktopTools { get; set; } = [];
    private IEnumerable<AITool> Searchable => DesktopTools.Concat(Catalog);
    private AITool[] PublishedTools()
    {
        if (_visible == null) return _connections.SelectMany(c => c.Tools).ToArray();
        lock (_visible) return Searchable.Where(t => _visible.Contains(t.Name)).ToArray();
    }

    public AIFunction EnableSearch()
    {
        _visible = new(StringComparer.Ordinal);
        string Search(string query)
        {
            var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (terms.Length == 0) return "Enter tool keywords.";
            var matches = Searchable
                .Where(t => terms.All(word => (t.Name + " " + t.Description).Contains(word, StringComparison.OrdinalIgnoreCase)))
                .Take(6).ToArray();
            lock (_visible) _visible.UnionWith(matches.Select(t => t.Name));
            return System.Text.Json.JsonSerializer.Serialize(matches.Select(t => new { t.Name, t.Description }), Bridge.Json);
        }
        return AIFunctionFactory.Create(Search, name: "search_mcp_tools",
            description: "Discover connector tools by keyword." +
                (DesktopTools.Length > 0 ? " For desktop tasks use automation or schedule." : "") +
                " Matches become callable next step. This does not search the public web.");
    }

    public void Bind(AIAgent agent, bool discovery)
    {
        if (_connections.Length == 0 && DesktopTools.Length == 0 && !discovery) return;
        _dispatcher = agent.GetService<FunctionInvokingChatClient>()
            ?? throw new InvalidOperationException("MAF tool dispatcher unavailable.");
        _otherTools = [.. _dispatcher.AdditionalTools ?? []];
    }

    public async Task ConnectAsync(MCPServer[] servers, CancellationToken token)
    {
        _connections = servers.Select(server => new Connection(server)).ToArray();
        await Task.WhenAll(_connections.Select(c => c.ConnectAsync(token)));
    }

    protected override ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken cancellationToken) =>
        new(new AIContext { Tools = _published = PublishedTools() });

    // Notifications only mark generations dirty. Refresh between model calls, never in the SDK's receive loop.
    public async Task RefreshAsync(ChatOptions? options, ChatMessage[] history, Bridge? bridge, TurnStore store, string scope,
        CancellationToken token)
    {
        if (options?.Tools == null || _dispatcher == null) return;
        var old = _discovered.Cast<AITool>().ToHashSet();
        var refresh = false;
        foreach (var call in history.SelectMany(m => m.Contents).OfType<FunctionCallContent>())
            if (call.Name == "search_mcp_tools") refresh |= _searches.Add(call.CallId);
        if (bridge != null && refresh)
        {
            await foreach (var reply in bridge.RequestAsync("tools", new { }, token))
            {
                var occupied = _connections.SelectMany(c => c.Tools).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
                _discovered = reply.GetProperty("tools").EnumerateArray().Select(schema => new HostTool(bridge, schema))
                    .Where(tool => !occupied.Contains(tool.Name)).Select(tool => store.Bind(scope, tool)).ToArray();
            }
        }
        var stale = _connections.Where(c => c.Client != null && c.Published != Volatile.Read(ref c.Generation)).ToArray();
        old.UnionWith(_published);
        await Task.WhenAll(stale.Select(c => c.RefreshAsync(token)));
        // The Harness clones ChatOptions for the provider. Keep the SDK dispatcher's lookup
        // in sync too, so newly listed functions go through the same approval gate this step.
        var published = _published = PublishedTools();
        _dispatcher.AdditionalTools = [.. _otherTools, .. published, .. _discovered];
        options.Tools = [.. options.Tools.Where(tool => !old.Contains(tool)), .. published, .. _discovered];
    }

    public async ValueTask DisposeAsync()
    {
        if (!_borrowed) await Task.WhenAll(_connections.Select(c => c.CloseAsync().AsTask()));
    }
}
